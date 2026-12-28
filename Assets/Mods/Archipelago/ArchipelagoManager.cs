using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Archipelago.MultiClient.Net;
using Archipelago.MultiClient.Net.Enums;
using Archipelago.MultiClient.Net.Helpers;
using Archipelago.MultiClient.Net.MessageLog.Messages;
using Archipelago.MultiClient.Net.MessageLog.Parts;
using Archipelago.MultiClient.Net.Models;
using Archipelago.MultiClient.Net.Packets;
using UnityEngine;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Received item data, copied off the network thread for safe main-thread consumption.
    /// </summary>
    public readonly struct ApItem
    {
        public readonly long   ItemId;
        public readonly string ItemName;
        public readonly long   LocationId;
        public readonly string LocationName;
        public readonly string SenderName;
        public readonly int    SenderSlot;
        public readonly ItemFlags Flags;
        public readonly int    ItemIndex;

        /// <summary>
        /// True when this item is a replay of the slot's history on a new colony (it was
        /// in the server's connect-time item batch and the save had not applied that
        /// history yet). Fixed on the network thread when the item arrives; see
        /// ItemReplayTracker. Consumers skip non-idempotent effects (traps, Skips).
        /// </summary>
        public readonly bool   IsReplay;

        public ApItem(ItemInfo info, int itemIndex, bool isReplay)
        {
            ItemId       = info.ItemId;
            ItemName     = info.ItemName;
            LocationId   = info.LocationId;
            LocationName = info.LocationName;
            SenderName   = info.Player?.Name ?? "Server";
            SenderSlot   = info.Player?.Slot ?? 0;
            Flags        = info.Flags;
            ItemIndex    = itemIndex;
            IsReplay     = isReplay;
        }
    }

    /// <summary>
    /// Static singleton that owns the Archipelago session for the entire process lifetime.
    /// All public members are safe to call from the main thread.
    /// Item callbacks arrive on a background thread — they are queued and drained by
    /// ArchipelagoTicker each frame.
    /// </summary>
    public static class ArchipelagoManager
    {
        // ------------------------------------------------------------------ state
        public static bool   IsConnected  { get; private set; }
        /// <summary>Set to true when connection is blocked (e.g. faction mismatch). Prevents reconnection.</summary>
        public static bool   ConnectionBlocked { get; set; }
        public static string CurrentSlot  { get; private set; }
        public static string CurrentSeed  { get; private set; }
        public static string CurrentHost  { get; private set; }
        public static int    CurrentPort  { get; private set; }

        /// <summary>
        /// Slot data received from the server on login.
        /// Contains shop_layout, goal, options, etc.
        /// </summary>
        public static Dictionary<string, object> SlotData { get; private set; }

        /// <summary>
        /// Index of the next item we have not yet processed.
        /// Persisted to the save file so reconnects don't replay already-handled items.
        /// </summary>
        public static int ProcessedItemIndex { get; set; }

        // ------------------------------------------------------------------ events (main thread)
        /// <summary>Fired on the main thread for each new item received from the server.</summary>
        public static event Action<ApItem> OnItemReceived;

        /// <summary>Fired on the main thread when the connection state changes.</summary>
        public static event Action<bool, string> OnConnectionChanged; // (connected, message)

        /// <summary>Fired on the main thread for AP server messages and log events.</summary>
        public static event Action<ApLogEntry> OnLogMessage;

        /// <summary>
        /// True while the loaded save has not applied its slot's item history yet (new
        /// colony). The next successful connect replays that history (traps and Skips
        /// skipped) and clears this. Set by ArchipelagoSaveData.Load.
        /// </summary>
        public static bool ReplayHistoryOnNextConnect { get; set; }

        private static readonly ItemReplayTracker _replayTracker = new();

        // ------------------------------------------------------------------ internals
        private static ArchipelagoSession _session;
        private static int _sessionId;              // bumped on every connect and disconnect
        private static volatile bool _connecting;
        private static SessionHooks _hooks;
        private static long _loginDeadline;
        private static string _pendingSlot;
        private static string _pendingSeed;

        private static readonly ConcurrentQueue<(int Id, ApItem Item)> _pendingItems = new();
        private static readonly ConcurrentQueue<ApLogEntry> _pendingMessages = new();
        private static readonly ConcurrentQueue<ConnectResult> _connectResults = new();
        private static readonly ConcurrentQueue<(int Id, string Reason)> _socketClosed = new();
        private static readonly ConcurrentQueue<(ApSendTicket Ticket, bool Success)> _sendResults = new();
        private static readonly ConcurrentQueue<(int Id, string Name, long LocationId)> _resolvedNames = new();

        // Unsent location checks and goal, with timeouts and stale-session isolation.
        // Main thread only; network threads report through the queues above.
        private static readonly ApSendTracker _sends = new();
        private static readonly HashSet<string> _resolvingNames = new();

        // Notices a network that went silent without closing the socket.
        private static readonly ApLinkWatch _link = new();

        private sealed class ConnectResult
        {
            public int Id;
            public ArchipelagoSession Session;
            public LoginResult Result;
            public string Host;
            public int Port;
            public string Slot;
        }

        /// <summary>Handlers of one session, kept so the same delegates can be removed again.</summary>
        private sealed class SessionHooks
        {
            public ReceivedItemsHelper.ItemReceivedHandler Items;
            public ArchipelagoSocketHelperDelagates.SocketClosedHandler Closed;
            public MessageLogHelper.MessageReceivedHandler Message;
            public ArchipelagoSocketHelperDelagates.PacketReceivedHandler Packet;
        }

        private static int SessionId => Volatile.Read(ref _sessionId);

        private static long NowMs() => (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);

        /// <summary>True while a connect attempt is waiting for the server (the game keeps running).</summary>
        public static bool IsConnecting => _connecting;

        /// <summary>
        /// Slot and seed this save is bound to, set by ArchipelagoSaveData. Queued checks and the
        /// goal are only sent to a room with the same slot and seed (an unbound save matches any).
        /// </summary>
        public static string ExpectedSlot { get; set; }
        public static string ExpectedSeed { get; set; }

        // ------------------------------------------------------------------ connect / disconnect

        /// <summary>
        /// Starts connecting and logging in. Never blocks the caller: the handshake runs on a
        /// worker thread and the result is applied from the next frame tick, which fires
        /// OnConnectionChanged on the main thread (connected, or the failure reason).
        /// Returns false when the connect was not started (blocked).
        /// </summary>
        public static bool Connect(string host, int port, string slotName,
                                   string password = "")
        {
            if (ConnectionBlocked)
            {
                Debug.LogWarning("[Archipelago] Connection blocked — cannot reconnect.");
                OnConnectionChanged?.Invoke(false, "Connection blocked. Start a new game with the correct faction.");
                return false;
            }

            Disconnect();

            // localhost goes straight to 127.0.0.1 over ws:// (slow ::1 and wss attempts timed out)
            var endpoint = ApHostAddress.ForConnect(host);
            if (endpoint != host)
                Debug.Log($"[Archipelago] Connecting to '{endpoint}' for host '{host}'.");

            var session = ArchipelagoSessionFactory.CreateSession(endpoint, port);
            int id = Interlocked.Increment(ref _sessionId);
            var hooks = new SessionHooks
            {
                Items = helper => OnNetworkItemReceived(id, helper),
                Closed = reason => OnSocketClosed(id, reason),
                Message = message => OnServerMessageReceived(id, message),
                // Subscribed after CreateSession, so it runs after ReceivedItemsHelper has
                // handled the same packet. The history batch is handled on the socket thread
                // while login runs, so the flag must be set before login.
                Packet = packet => OnSocketPacketReceived(id, packet),
            };
            session.Items.ItemReceived += hooks.Items;
            session.Socket.SocketClosed += hooks.Closed;
            session.MessageLog.OnMessageReceived += hooks.Message;
            session.Socket.PacketReceived += hooks.Packet;
            _replayTracker.BeginSession(ReplayHistoryOnNextConnect);

            _session = session;
            _hooks = hooks;
            _connecting = true;
            _loginDeadline = NowMs() + 15000;
            var pw = string.IsNullOrWhiteSpace(password) ? null : password;

            Task.Run(() =>
            {
                LoginResult result;
                try
                {
                    result = session.TryConnectAndLogin("Timberborn", slotName, ItemsHandlingFlags.AllItems, password: pw);
                }
                catch (Exception ex)
                {
                    result = new LoginFailure(ex.Message);
                }
                _connectResults.Enqueue(new ConnectResult
                {
                    Id = id, Session = session, Result = result, Host = host, Port = port, Slot = slotName,
                });
            });
            return true;
        }

        /// <summary>Applies a finished login on the main thread. Stale attempts are closed and dropped.</summary>
        private static void FinishConnect(ConnectResult r)
        {
            if (r.Id != SessionId || r.Session != _session)
            {
                // Superseded by a newer connect or a disconnect while the handshake ran.
                if (r.Result != null && r.Result.Successful) CloseQuietly(r.Session);
                return;
            }

            _connecting = false;
            if (r.Result.Successful)
            {
                // Reject before raising a connected event or dispatching items. A different
                // room must never restore its checks into this save or receive its retries.
                if (!ApCheckReconciler.IdentityMatches(ExpectedSlot, ExpectedSeed,
                        r.Slot, r.Session.RoomState.Seed))
                {
                    DisconnectWithReason("This save belongs to a different slot or seed. Load the matching colony.");
                    return;
                }
                var success  = (LoginSuccessful)r.Result;
                IsConnected  = true;
                CurrentSlot  = r.Slot;
                CurrentHost  = r.Host;
                CurrentPort  = r.Port;
                CurrentSeed  = _session.RoomState.Seed;
                SlotData     = success.SlotData;

                // The history batch belongs to this connect only; later connects of the
                // same save (reconnects) apply everything past ProcessedItemIndex as new.
                bool replaysHistory = _replayTracker.ReplaysHistory;
                ReplayHistoryOnNextConnect = false;

                if (_sends.HasOutstandingWork &&
                    !ApCheckReconciler.IsValidated(_pendingSlot, _pendingSeed, CurrentSlot, CurrentSeed))
                    _sends.Clear();
                _link.Begin(NowMs());
                _sends.BeginSession();
                _sends.RemoveConfirmed(GetAllCheckedLocations());

                Debug.Log($"[Archipelago] Connected to {r.Host}:{r.Port} as '{r.Slot}'. Seed: {CurrentSeed}, ProcessedItemIndex: {ProcessedItemIndex}, ReplayHistory: {replaysHistory}");
                Debug.Log($"[Archipelago] SlotData keys: {string.Join(", ", SlotData.Keys)}");
                _pendingMessages.Enqueue(ApLogEntry.Plain($"Connected to {r.Host}:{r.Port} as '{r.Slot}'"));
                RequestGoalStatus();
                OnConnectionChanged?.Invoke(true, $"Connected as {r.Slot}");
            }
            else
            {
                var failure = (LoginFailure)r.Result;
                var reasons = string.Join(", ", failure.Errors ?? Array.Empty<string>());
                Debug.LogWarning($"[Archipelago] Connection failed: {reasons}");
                _replayTracker.EndSession();
                DetachHooks(_session);
                CloseQuietly(_session);
                _session = null;
                _hooks = null;
                OnConnectionChanged?.Invoke(false, $"Failed: {reasons}");
            }
        }

        public static void Disconnect()
        {
            DisconnectWithReason("Disconnected");
        }

        /// <summary>Disconnect with a custom reason shown in the shop panel status.</summary>
        public static void DisconnectWithReason(string reason)
        {
            if (_session == null) return;

            var dying = _session;
            if (IsConnected)
            {
                _pendingSlot = CurrentSlot;
                _pendingSeed = CurrentSeed;
            }
            Interlocked.Increment(ref _sessionId);   // late callbacks of the old session are now stale
            DetachHooks(dying);
            CloseQuietly(dying);                     // never waits for the server

            _session     = null;
            _hooks       = null;
            _connecting  = false;
            IsConnected  = false;
            GoalStatusKnown = false;
            CurrentSlot  = null;
            CurrentSeed  = null;
            SlotData     = null;
            _replayTracker.EndSession();

            // Drain queues tied to the dying session so a Disconnect→Reconnect
            // cycle doesn't replay items/messages from the old socket. The new
            // session will redeliver everything from scratch via the AP server's
            // ItemsHandlingFlags.AllItems resync.
            while (_pendingItems.TryDequeue(out _)) { }
            while (_pendingMessages.TryDequeue(out _)) { }
            while (_socketClosed.TryDequeue(out _)) { }
            while (_sendResults.TryDequeue(out _)) { }

            // Unconfirmed location checks and the goal stay queued for the next session
            // (EndSession also makes any late completion of this session stale).
            _sends.EndSession();

            Debug.Log($"[Archipelago] {reason}");
            _pendingMessages.Enqueue(ApLogEntry.Plain(reason));
            OnConnectionChanged?.Invoke(false, reason);
        }

        private static void DetachHooks(ArchipelagoSession session)
        {
            var hooks = _hooks;
            if (session == null || hooks == null) return;
            session.Items.ItemReceived  -= hooks.Items;
            session.Socket.SocketClosed -= hooks.Closed;
            session.MessageLog.OnMessageReceived -= hooks.Message;
            session.Socket.PacketReceived -= hooks.Packet;
        }

        /// <summary>Starts closing the socket without waiting; any failure is only observed.</summary>
        private static void CloseQuietly(ArchipelagoSession session)
        {
            if (session == null) return;
            try
            {
                session.Socket.DisconnectAsync().ContinueWith(
                    t => { var ignored = t.Exception; },
                    TaskContinuationOptions.OnlyOnFaulted);
            }
            catch { /* best-effort */ }
        }

        /// <summary>
        /// Clears per-save static state that DisconnectWithReason intentionally
        /// preserves (ProcessedItemIndex is per-(save,slot,seed); ConnectionBlocked
        /// is per-Timberborn-process). Called by ArchipelagoSaveData.Unload on save
        /// switch so the next save starts from a clean slate. Connection-level
        /// state (queues, _session, IsConnected) is already handled by Disconnect.
        /// </summary>
        public static void ResetSessionState()
        {
            ProcessedItemIndex = 0;
            ReplayHistoryOnNextConnect = false;
            ConnectionBlocked = false;
            ExpectedSlot = null;
            ExpectedSeed = null;
            _pendingSlot = null;
            _pendingSeed = null;
            _sends.Clear();
            _resolvingNames.Clear();
            while (_resolvedNames.TryDequeue(out _)) { }
        }

        // ------------------------------------------------------------------ sending

        /// <summary>
        /// Queue a location check by its AP location ID. Never blocks: the packet is sent from
        /// the frame tick. The save reconciles checks against server state on reconnect.
        /// </summary>
        public static void SendLocationCheck(long locationId)
        {
            _sends.EnqueueLocation(locationId);
        }

        /// <summary>
        /// Send a location check looked up by name. The name lookup can wait on the server's
        /// data package, so it runs on a worker thread and the id is queued when it resolves.
        /// </summary>
        public static void SendLocationCheck(string locationName)
        {
            var session = _session;
            if (!IsConnected || session == null || string.IsNullOrEmpty(locationName)) return;
            if (!_resolvingNames.Add(locationName)) return;
            int id = SessionId;
            Task.Run(() =>
            {
                long locId = -1;
                try { locId = session.Locations.GetLocationIdFromName("Timberborn", locationName); }
                catch (Exception ex)
                {
                    Debug.LogError($"[Archipelago] Failed to resolve location '{locationName}': {ex.Message}");
                }
                _resolvedNames.Enqueue((id, locationName, locId));
            });
        }

        /// <summary>Queue goal status without waiting on the socket.</summary>
        public static void SendGoalCompleted()
        {
            _sends.EnqueueGoal();
        }

        /// <summary>Unsent location checks and goal (queued, in flight or backing off).</summary>
        public static bool HasUnsentChecks => _sends.HasOutstandingWork;

        /// <summary>
        /// Issues due sends on the session. Each send is an async packet whose completion is
        /// reported through a queue, so nothing here waits on the network.
        /// </summary>
        private static void PumpSends()
        {
            var now = NowMs();
            if (!IsConnected || _session == null) return;
            // A failed send in MultiClient can leave a task pending forever. Retire
            // the socket instead of adding more packets to a stalled send queue.
            if (!_session.Socket.Connected || _sends.HasExpired(now))
            {
                DisconnectWithReason("Connection lost. Reconnect to send pending checks.");
                return;
            }

            switch (_link.Tick(now))
            {
                case ApLinkAction.Lost:
                    // Checks sent into the silence are reconciled with the server on reconnect.
                    DisconnectWithReason("Connection lost: the server stopped answering. Please reconnect.");
                    return;
                case ApLinkAction.Probe:
                    ProbeServer();
                    break;
            }

            while (_sends.TryBegin(now, out var ticket))
            {
                _link.Sent();
                Task task = null;
                try
                {
                    var socket = _session.Socket;
                    if (!socket.Connected) throw new InvalidOperationException("socket is not open");
                    task = ticket.Kind == ApSendKind.Goal
                        ? socket.SendPacketAsync(new StatusUpdatePacket { Status = ArchipelagoClientState.ClientGoal })
                        : socket.SendPacketAsync(new LocationChecksPacket { Locations = ticket.Locations });
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[Archipelago] Send failed to start, will retry: {ex.Message}");
                    _sends.Complete(ticket, false, now);
                    continue;
                }

                var t = ticket;
                task.ContinueWith(done =>
                {
                    if (done.IsFaulted) { var ignored = done.Exception; }
                    _sendResults.Enqueue((t, done.Status == TaskStatus.RanToCompletion));
                }, TaskContinuationOptions.ExecuteSynchronously);
            }
        }

        /// <summary>Asks for no stored values at all; the server always answers, and nothing changes.</summary>
        private static void ProbeServer()
        {
            try
            {
                _session.Socket.SendPacketAsync(new GetPacket { Keys = Array.Empty<string>() })
                    .ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (Exception ex)
            {
                // No answer will come, so the link watch ends the session.
                Debug.LogWarning($"[Archipelago] Could not ask the server for an answer: {ex.Message}");
            }
        }

        /// <summary>
        /// Broadcasts location hints to the server for the given location IDs.
        /// Uses HintCreationPolicy.CreateAndAnnounceOnce so all players in the multiworld
        /// see what items are at those locations, and the server announces only hints
        /// that did not exist yet. Fire-and-forget; errors are logged.
        /// Called for the next slot of each scouted shop path (ArchipelagoSaveData.HintScoutedNextSlots).
        /// Returns true when the request was sent.
        /// </summary>
        public static bool BroadcastLocationHints(long[] locationIds)
        {
            if (!IsConnected || _session == null || locationIds.Length == 0) return false;
            try
            {
                // ScoutLocationsAsync is async; we fire-and-forget from the main thread.
                // The continuation only logs, so it's safe to discard the Task.
                var task = _session.Locations.ScoutLocationsAsync(
                    Archipelago.MultiClient.Net.Enums.HintCreationPolicy.CreateAndAnnounceOnce,
                    locationIds);
                task.ContinueWith(t =>
                {
                    if (t.IsFaulted)
                        Debug.LogWarning($"[Archipelago] BroadcastLocationHints failed: {t.Exception?.InnerException?.Message}");
                    else
                        Debug.Log($"[Archipelago] Broadcasted hints for {locationIds.Length} location(s): {string.Join(", ", locationIds)}");
                });
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[Archipelago] BroadcastLocationHints threw: {ex.Message}");
                return false;
            }
        }


        // ------------------------------------------------------------------ server state queries

        /// <summary>Returns all location IDs the server considers checked for this slot.</summary>
        public static IReadOnlyCollection<long> GetAllCheckedLocations()
        {
            if (_session == null) return Array.Empty<long>();
            return _session.Locations.AllLocationsChecked;
        }

        /// <summary>
        /// False from login until the server has said whether this slot already reached its goal
        /// (or did not answer in time). Received items and goal checks wait for it, so a colony
        /// on a slot that already won gets no traps and no second victory.
        /// </summary>
        public static bool GoalStatusKnown { get; private set; }

        /// <summary>Fired on the main thread once per connect: whether the server has the goal.</summary>
        public static event Action<bool> OnGoalStatus;

        private const long GoalStatusTimeoutMs = 5000;
        private static long _goalStatusDeadline;
        private static readonly ConcurrentQueue<(int Id, bool Answered, bool Completed)> _goalStatusResults = new();

        /// <summary>Asks the server for this slot's status on a worker thread; the frame tick applies it.</summary>
        private static void RequestGoalStatus()
        {
            var session = _session;
            int id = SessionId;
            _goalStatusDeadline = NowMs() + GoalStatusTimeoutMs;
            Task.Run(async () =>
            {
                try
                {
                    var status = await session.DataStorage.GetClientStatusAsync().ConfigureAwait(false);
                    _goalStatusResults.Enqueue((id, true, status == ArchipelagoClientState.ClientGoal));
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[Archipelago] Could not read the goal status: {ex.Message}");
                    _goalStatusResults.Enqueue((id, false, false));
                }
            });
        }

        private static void ApplyGoalStatus()
        {
            while (_goalStatusResults.TryDequeue(out var result))
            {
                if (result.Id != SessionId || !IsConnected || GoalStatusKnown) continue;
                SetGoalStatus(result.Completed);
            }
            if (IsConnected && !GoalStatusKnown && NowMs() >= _goalStatusDeadline)
            {
                Debug.LogWarning("[Archipelago] The server did not report the goal status in time; continuing without it.");
                SetGoalStatus(false);
            }
        }

        private static void SetGoalStatus(bool completed)
        {
            GoalStatusKnown = true;
            OnGoalStatus?.Invoke(completed);
        }

        // ------------------------------------------------------------------ log messages

        /// <summary>
        /// Queue a message for the AP event log (main-thread safe).
        /// Called from ApItemReceiver and other components to surface events to the player.
        /// </summary>
        public static void PostLogMessage(string message)
        {
            _pendingMessages.Enqueue(ApLogEntry.Plain(message));
        }

        /// <summary>Queue a colored entry for the AP event log (main-thread safe).</summary>
        public static void PostLogEntry(ApLogEntry entry)
        {
            if (entry != null) _pendingMessages.Enqueue(entry);
        }

        /// <summary>
        /// Log a received item as "Received {item} from {sender}{suffix}", with the item
        /// colored by its flags and the sender colored as own or other player.
        /// </summary>
        public static void PostReceivedItem(ApItem item, string itemText, string suffix = "")
        {
            var own = _session?.ConnectionInfo?.Slot ?? -1;
            PostLogEntry(new ApLogEntryBuilder()
                .Text("Received ")
                .Item(itemText, (int)item.Flags)
                .Text(" from ")
                .Player(item.SenderName, item.SenderSlot == own)
                .Text(suffix)
                .Build(true));
        }

        // ------------------------------------------------------------------ frame tick (main thread)

        /// <summary>
        /// Called each frame by ArchipelagoTicker, connected or not. Applies finished logins and
        /// socket closes, fires OnItemReceived for each queued item beyond the processed index,
        /// applies send completions and issues due sends. Never waits on the network.
        /// </summary>
        internal static void DrainItemQueue()
        {
            while (_pendingMessages.TryDequeue(out var msg))
            {
                OnLogMessage?.Invoke(msg);
            }

            while (_socketClosed.TryDequeue(out var closed))
            {
                if (closed.Id != SessionId) continue;
                DisconnectWithReason($"Disconnected: {closed.Reason}");
            }
            while (_connectResults.TryDequeue(out var connectResult))
                FinishConnect(connectResult);
            if (_connecting && NowMs() >= _loginDeadline)
                DisconnectWithReason("Connection timed out. Please reconnect.");

            ApplyGoalStatus();

            // Items wait for a finished login and the goal status (traps are skipped after the goal).
            while (IsConnected && GoalStatusKnown && _pendingItems.TryDequeue(out var entry))
            {
                if (entry.Id != SessionId) continue;
                var item = entry.Item;
                try
                {
                    OnItemReceived?.Invoke(item);
                    // Advance the watermark only after the item has actually been
                    // dispatched. If a handler throws, the item will be re-delivered
                    // on the next reconnect (server resends full history with
                    // ItemsHandlingFlags.AllItems) and re-attempted.
                    if (item.ItemIndex >= ProcessedItemIndex)
                        ProcessedItemIndex = item.ItemIndex + 1;
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[Archipelago] Item dispatch threw for index {item.ItemIndex} ({item.ItemName}): {ex}");
                    // Don't advance watermark — let reconnect retry.
                }
            }

            while (_resolvedNames.TryDequeue(out var resolved))
            {
                _resolvingNames.Remove(resolved.Name);
                if (resolved.Id != SessionId) continue;
                if (resolved.LocationId >= 0)
                    SendLocationCheck(resolved.LocationId);
                else
                    Debug.LogWarning($"[Archipelago] Unknown location: {resolved.Name}");
            }

            var nowForResults = NowMs();
            while (_sendResults.TryDequeue(out var result))
            {
                if (!_sends.Complete(result.Ticket, result.Success, nowForResults))
                    continue; // other session or expired attempt
                if (!result.Success)
                    Debug.LogWarning("[Archipelago] A send was not accepted by the socket, will retry.");
                else if (result.Ticket.Kind == ApSendKind.Goal)
                    Debug.Log("[Archipelago] Goal achieved — sent to server.");
            }

            PumpSends();
        }

        // ------------------------------------------------------------------ network callbacks (background thread)

        private static void OnNetworkItemReceived(int id, ReceivedItemsHelper helper)
        {
            // Skip items we already applied locally (ProcessedItemIndex is the
            // watermark of items handed to HandleItem successfully — it advances
            // in DrainItemQueue after apply, NOT here. Advancing on enqueue
            // would lose items that get queued but never drained, e.g. when a
            // faction-mismatch disconnect runs before the next frame's drain.)
            while (helper.Any())
            {
                var info  = helper.DequeueItem();
                var index = helper.Index - 1; // index of the item we just dequeued

                if (id != SessionId || index < ProcessedItemIndex)
                    continue;

                _pendingItems.Enqueue((id, new ApItem(info, index, _replayTracker.ClassifyItem())));
            }
        }

        private static void OnSocketPacketReceived(int id, ArchipelagoPacketBase packet)
        {
            if (id != SessionId) return;
            _link.Heard(NowMs());
            if (packet is ReceivedItemsPacket items && _replayTracker.InHistoryBatch)
            {
                Debug.Log($"[Archipelago] Connect history: {items.Items?.Length ?? 0} item(s) from index {items.Index}, " +
                          (_replayTracker.ReplaysHistory
                              ? "replayed on this new colony (traps and Skips skipped)"
                              : $"items from ProcessedItemIndex {ProcessedItemIndex} applied as new"));
            }
            _replayTracker.AfterPacket(packet is ConnectedPacket);
        }

        private static void OnServerMessageReceived(int id, LogMessage message)
        {
            if (id != SessionId) return;
            _pendingMessages.Enqueue(ToLogEntry(message));
        }

        /// <summary>Convert a server message into colored segments, following the AP text client.</summary>
        private static ApLogEntry ToLogEntry(LogMessage message)
        {
            var builder = new ApLogEntryBuilder();
            var mentionsSelf = false;
            foreach (var part in message.Parts)
            {
                switch (part)
                {
                    case PlayerMessagePart player:
                        mentionsSelf |= player.IsActivePlayer;
                        builder.Player(part.Text, player.IsActivePlayer);
                        break;
                    case ItemMessagePart item:
                        builder.Item(part.Text, (int)item.Flags);
                        break;
                    case LocationMessagePart _:
                        builder.Location(part.Text);
                        break;
                    case EntranceMessagePart _:
                        builder.Entrance(part.Text);
                        break;
                    default:
                        builder.Text(part.Text);
                        break;
                }
            }

            ApLogMessageKind kind;
            bool senderIsSelf = false, receiverIsSelf = false, playerIsSelf = false;
            switch (message)
            {
                case ItemSendLogMessage itemSend:
                    kind = ApLogMessageKind.ItemSend;
                    senderIsSelf = itemSend.IsSenderTheActivePlayer;
                    receiverIsSelf = itemSend.IsReceiverTheActivePlayer;
                    break;
                case PlayerSpecificLogMessage playerMessage:
                    kind = ApLogMessageKind.PlayerEvent;
                    playerIsSelf = playerMessage.IsActivePlayer;
                    break;
                case CommandResultLogMessage _:
                case AdminCommandResultLogMessage _:
                    kind = ApLogMessageKind.CommandResult;
                    break;
                default:
                    kind = ApLogMessageKind.Other;
                    break;
            }

            return builder.Build(ApLogFeedFilter.InvolvesSelf(kind, senderIsSelf, receiverIsSelf, playerIsSelf, mentionsSelf));
        }

        private static void OnSocketClosed(int id, string reason)
        {
            if (id != SessionId) return;      // a session we already left
            // UI handlers must not run on the socket thread: the frame tick fires the event.
            _socketClosed.Enqueue((id, reason));
        }
    }
}
