using System.Threading;

namespace ArchipelagoIntegration
{
    public enum ApLinkAction { None, Probe, Lost }

    /// <summary>
    /// Notices a network that went silent without closing the socket. Sends still succeed
    /// locally then, so only an answer from the server shows that the connection works.
    /// Asks for one after a quiet period and after every send, and reports the link lost
    /// when nothing arrives in time. Pure logic: the caller supplies the clock.
    /// Heard may be called from any thread, everything else from the main thread.
    /// </summary>
    public sealed class ApLinkWatch
    {
        public const long DefaultQuietMs = 10000;
        public const long DefaultAnswerMs = 15000;
        /// <summary>A gap between two ticks this long means the game itself was frozen or suspended.</summary>
        public const long FrozenMs = 3000;

        private readonly long _quietMs;
        private readonly long _answerMs;
        private long _heardAt;
        private long _lastTick;
        private long _probeAt;
        private long _deadline;
        private bool _waiting;
        private bool _sent;

        public ApLinkWatch(long quietMs = DefaultQuietMs, long answerMs = DefaultAnswerMs)
        {
            _quietMs = quietMs;
            _answerMs = answerMs;
        }

        /// <summary>Starts watching a new connection.</summary>
        public void Begin(long now)
        {
            Interlocked.Exchange(ref _heardAt, now);
            _lastTick = now;
            _waiting = false;
            _sent = false;
        }

        /// <summary>Something arrived from the server.</summary>
        public void Heard(long now) => Interlocked.Exchange(ref _heardAt, now);

        /// <summary>Something was sent that the server should have received: ask for an answer soon.</summary>
        public void Sent() => _sent = true;

        /// <summary>Call once per frame while connected. On Probe, send a packet the server always answers.</summary>
        public ApLinkAction Tick(long now)
        {
            bool frozen = now - _lastTick >= FrozenMs;
            _lastTick = now;
            long heard = Interlocked.Read(ref _heardAt);

            if (_waiting)
            {
                if (heard >= _probeAt)
                {
                    _waiting = false;
                }
                else
                {
                    // After a long load or a suspended computer the answer may still be unread.
                    if (frozen) _deadline = now + _answerMs;
                    return now >= _deadline ? ApLinkAction.Lost : ApLinkAction.None;
                }
            }

            if (!_sent && now - heard < _quietMs) return ApLinkAction.None;
            _sent = false;
            _waiting = true;
            _probeAt = now;
            _deadline = now + _answerMs;
            return ApLinkAction.Probe;
        }
    }
}
