using System;
using System.Collections.Generic;
using System.Linq;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// What an outstanding send was: a batch of location checks or the goal status.
    /// </summary>
    public enum ApSendKind { Locations, Goal }

    /// <summary>
    /// A send handed to the network layer. Complete it with <see cref="ApSendTracker.Complete"/>
    /// using the same Generation and Ticket.
    /// </summary>
    public readonly struct ApSendTicket
    {
        public readonly ApSendKind Kind;
        public readonly int Generation;
        public readonly long Ticket;
        public readonly long[] Locations;

        public ApSendTicket(ApSendKind kind, int generation, long ticket, long[] locations)
        {
            Kind = kind;
            Generation = generation;
            Ticket = ticket;
            Locations = locations;
        }
    }

    /// <summary>
    /// Pure bookkeeping for non-blocking location and goal sends. Main thread only: network
    /// completions are queued by the caller and applied here from the frame tick.
    ///
    /// Guarantees:
    /// - at most one location batch and one goal send outstanding (bounded work);
    /// - every outstanding send has a deadline; when it passes the work returns to the
    ///   pending set, so a send task that never completes cannot lock sends out;
    /// - completions carry the session generation and a ticket, so a late result from a
    ///   dead session or an expired attempt is ignored;
    /// - failures back off before the next attempt.
    /// Time is passed in (milliseconds, any monotonic clock) so behavior is deterministic.
    /// </summary>
    public sealed class ApSendTracker
    {
        public const int MaxBatchSize = 50;
        public const long DefaultTimeoutMs = 10000;
        public const long BaseBackoffMs = 1000;
        public const long MaxBackoffMs = 30000;

        private readonly long _timeoutMs;
        private readonly SortedSet<long> _pending = new();
        private HashSet<long> _inFlight;
        private long _flightTicket;
        private long _flightDeadline;

        private bool _goalPending;
        private bool _goalInFlight;
        private long _goalTicket;
        private long _goalDeadline;

        private long _nextTicket;
        private long _notBefore;
        private int _failures;

        public ApSendTracker(long timeoutMs = DefaultTimeoutMs)
        {
            if (timeoutMs <= 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
            _timeoutMs = timeoutMs;
        }

        /// <summary>Current session generation. Completions from other generations are ignored.</summary>
        public int Generation { get; private set; }

        public int PendingLocationCount => _pending.Count;
        public void RemoveConfirmed(IEnumerable<long> checkedIds) => _pending.ExceptWith(checkedIds);
        public int InFlightLocationCount => _inFlight?.Count ?? 0;
        public bool GoalPending => _goalPending;
        public bool GoalInFlight => _goalInFlight;
        public bool HasOutstandingWork => _pending.Count > 0 || _inFlight != null || _goalPending || _goalInFlight;

        /// <summary>Queue a location check. Duplicates, and ids already in flight, are ignored.</summary>
        public void EnqueueLocation(long id)
        {
            if (_inFlight != null && _inFlight.Contains(id)) return;
            _pending.Add(id);
        }

        public void EnqueueGoal()
        {
            _goalPending = true;
        }

        /// <summary>
        /// Starts a new session. Returns its generation. In-flight work from the previous
        /// session returns to pending (its send was never confirmed) and retry backoff resets.
        /// </summary>
        public int BeginSession()
        {
            Requeue();
            Generation++;
            _failures = 0;
            _notBefore = 0;
            return Generation;
        }

        /// <summary>Ends the session. Unconfirmed work stays queued for the next session.</summary>
        public void EndSession()
        {
            Requeue();
            Generation++;
        }

        /// <summary>Drops everything, including queued work. Used when the save unloads.</summary>
        public void Clear()
        {
            _pending.Clear();
            _inFlight = null;
            _goalPending = false;
            _goalInFlight = false;
            Generation++;
            _failures = 0;
            _notBefore = 0;
        }

        /// <summary>Drops queued location checks only (identity mismatch). Goal state is kept.</summary>
        public void ClearLocations()
        {
            _pending.Clear();
            _inFlight = null;
        }

        /// <summary>Drops the queued goal send (identity mismatch).</summary>
        public void ClearGoal()
        {
            _goalPending = false;
            _goalInFlight = false;
        }

        public bool HasExpired(long now) =>
            (_inFlight != null && now >= _flightDeadline) || (_goalInFlight && now >= _goalDeadline);

        /// <summary>Returns expired outstanding work to the pending set. Call once per frame.</summary>
        public void Expire(long now)
        {
            if (_inFlight != null && now >= _flightDeadline)
            {
                foreach (var id in _inFlight) _pending.Add(id);
                _inFlight = null;
                RegisterFailure(now);
            }
            if (_goalInFlight && now >= _goalDeadline)
            {
                _goalInFlight = false;
                _goalPending = true;
                RegisterFailure(now);
            }
        }

        /// <summary>
        /// Takes the next send to issue, or false when nothing is due (nothing queued,
        /// one already outstanding, or backing off). Call after <see cref="Expire"/>.
        /// </summary>
        public bool TryBegin(long now, out ApSendTicket ticket)
        {
            ticket = default;
            if (now < _notBefore) return false;

            if (_inFlight == null && _pending.Count > 0)
            {
                var batch = _pending.Take(MaxBatchSize).ToArray();
                foreach (var id in batch) _pending.Remove(id);
                _inFlight = new HashSet<long>(batch);
                _flightTicket = ++_nextTicket;
                _flightDeadline = now + _timeoutMs;
                ticket = new ApSendTicket(ApSendKind.Locations, Generation, _flightTicket, batch);
                return true;
            }

            if (!_goalInFlight && _goalPending)
            {
                _goalPending = false;
                _goalInFlight = true;
                _goalTicket = ++_nextTicket;
                _goalDeadline = now + _timeoutMs;
                ticket = new ApSendTicket(ApSendKind.Goal, Generation, _goalTicket, Array.Empty<long>());
                return true;
            }

            return false;
        }

        /// <summary>
        /// Applies the result of a send. Returns false when the completion was stale
        /// (other session, expired or unknown ticket) and was ignored.
        /// </summary>
        public bool Complete(ApSendTicket ticket, bool success, long now)
        {
            if (ticket.Generation != Generation) return false;

            if (ticket.Kind == ApSendKind.Locations)
            {
                if (_inFlight == null || ticket.Ticket != _flightTicket) return false;
                if (!success)
                    foreach (var id in _inFlight) _pending.Add(id);
                _inFlight = null;
            }
            else
            {
                if (!_goalInFlight || ticket.Ticket != _goalTicket) return false;
                _goalInFlight = false;
                if (!success) _goalPending = true;
            }

            if (success)
            {
                _failures = 0;
                _notBefore = 0;
            }
            else
            {
                RegisterFailure(now);
            }
            return true;
        }

        private void RegisterFailure(long now)
        {
            _failures++;
            long backoff = BaseBackoffMs;
            for (int i = 1; i < _failures && backoff < MaxBackoffMs; i++) backoff *= 2;
            _notBefore = now + Math.Min(backoff, MaxBackoffMs);
        }

        private void Requeue()
        {
            if (_inFlight != null)
            {
                foreach (var id in _inFlight) _pending.Add(id);
                _inFlight = null;
            }
            if (_goalInFlight)
            {
                _goalInFlight = false;
                _goalPending = true;
            }
        }
    }

    /// <summary>
    /// Decides which locally recorded checks the server has not confirmed, and whether
    /// the save may talk to the connected room at all.
    /// </summary>
    public static class ApCheckReconciler
    {
        /// <summary>
        /// True when the live connection is the one the save is bound to. An unbound save
        /// (no slot yet) matches. A bound save needs the same slot and, when the save
        /// stored a seed, the same seed.
        /// </summary>
        public static bool IdentityMatches(string boundSlot, string boundSeed, string liveSlot, string liveSeed)
        {
            if (string.IsNullOrEmpty(boundSlot)) return true;
            if (!string.Equals(boundSlot, liveSlot, StringComparison.Ordinal)) return false;
            if (string.IsNullOrEmpty(boundSeed)) return true;
            return string.Equals(boundSeed, liveSeed, StringComparison.Ordinal);
        }

        /// <summary>
        /// Strict form for reconciliation: the save must be bound with both slot and seed,
        /// and both must match the live connection. Legacy saves without a seed are not
        /// reconciled.
        /// </summary>
        public static bool IsValidated(string boundSlot, string boundSeed, string liveSlot, string liveSeed)
        {
            if (string.IsNullOrEmpty(boundSlot) || string.IsNullOrEmpty(boundSeed)) return false;
            return IdentityMatches(boundSlot, boundSeed, liveSlot, liveSeed);
        }

        /// <summary>
        /// Locations the save paid for or completed that the server does not list as
        /// checked. Only ids belonging to this slot (known) are returned, sorted.
        /// </summary>
        public static long[] MissingOnServer(
            IEnumerable<long> localChecked,
            IEnumerable<long> knownLocations,
            ICollection<long> serverChecked)
        {
            var known = new HashSet<long>(knownLocations ?? Enumerable.Empty<long>());
            var result = new SortedSet<long>();
            foreach (var id in localChecked ?? Enumerable.Empty<long>())
            {
                if (!known.Contains(id)) continue;
                if (serverChecked != null && serverChecked.Contains(id)) continue;
                result.Add(id);
            }
            return result.ToArray();
        }
    }
}
