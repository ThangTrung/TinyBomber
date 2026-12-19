using System.Diagnostics;

namespace GameShared
{
    public sealed class HeartbeatWatchdog
    {
        private const int TimeoutSeconds = 25;
        private static readonly long Timeout = TimeoutSeconds * Stopwatch.Frequency;
        private long lastSequence;

        public long? Deadline { get; private set; }

        public void Start(long now) => Deadline ??= now + Timeout;

        public bool HasExpired(long now) => Deadline is long deadline && now >= deadline;

        public bool ShouldReply(long sequence, long now)
        {
            if (Deadline == null || HasExpired(now) || sequence <= 0 || sequence < lastSequence) return false;
            if (sequence > lastSequence)
            {
                lastSequence = sequence;
                Deadline = now + Timeout;
            }
            return true;
        }
    }
}
