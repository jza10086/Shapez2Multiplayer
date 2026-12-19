using System;

namespace Shapez2Multiplayer.Networking
{
    // One incoming probe per 100 ms. Measure missing sequence numbers, never
    // missing reliable ACKs (which can simply be delayed or coalesced).
    internal sealed class LinkMetrics
    {
        internal const int Interval = 100;
        private const int Samples = 200, Grace = 4;
        private readonly bool[] seen = new bool[Samples + Grace];
        private int head, span;
        private uint newest, sentAt;
        private long receivedAt;
        private long? rateStart;
        private long incoming, outgoing;

        public bool RemoteStable { get; private set; }
        public long SimulationTicks = -1;
        public long RemoteTicks { get; private set; } = -1;
        public int SendBytesPerSecond { get; private set; }
        public int ReceiveBytesPerSecond { get; private set; }
        public double JitterMs { get; private set; }
        public int SampleCount => Math.Max(0, span - Grace);
        public bool Fresh(long now) => span != 0 && now - receivedAt < 2000;

        public void Sent(int bytes) => outgoing += bytes;
        public void Received(int bytes) => incoming += bytes;

        public void UpdateRates(long now)
        {
            long elapsed = now - (rateStart ??= now);
            if (elapsed < 1000) return;
            SendBytesPerSecond = (int)Math.Min(int.MaxValue, outgoing * 1000 / elapsed);
            ReceiveBytesPerSecond = (int)Math.Min(int.MaxValue, incoming * 1000 / elapsed);
            rateStart = now;
            incoming = outgoing = 0;
        }

        // Permille, or -1 during warm-up / a stale connection.
        public int Loss(long now)
        {
            if (!Fresh(now) || SampleCount < 20) return -1;
            int missing = 0;
            for (int age = Grace; age < span; age++)
                if (!seen[(head + seen.Length - age) % seen.Length]) missing++;
            return (missing * 1000 + SampleCount / 2) / SampleCount;
        }

        public void Observe(uint sequence, uint senderMs, long now, long simulationTicks, bool stable = false)
        {
            int advance = unchecked((int)(sequence - newest));
            if (span == 0) advance = 1;
            if (advance <= 0)
            {
                if (advance > -span) seen[(head + seen.Length + advance) % seen.Length] = true;
                return;
            }

            // Difference of inter-arrival times cancels the hosts' clock offset.
            if (Fresh(now))
            {
                long difference = now - receivedAt - unchecked(senderMs - sentAt);
                JitterMs += (Math.Abs(difference) - JitterMs) / 16.0;
            }
            else JitterMs = 0;
            int steps = Math.Min(advance, seen.Length);
            for (int i = 0; i < steps; i++)
            {
                head = (head + 1) % seen.Length;
                seen[head] = false;
            }
            span = Math.Min(seen.Length, span + steps);
            seen[head] = true;
            newest = sequence;
            sentAt = senderMs;
            receivedAt = now;
            RemoteTicks = simulationTicks;
            RemoteStable = stable;
        }
    }
}
