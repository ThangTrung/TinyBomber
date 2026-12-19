using System.Diagnostics;

namespace GameServer.LoadClient;

// Each key is an inclusive upper bound in ms; 2001 is the overflow bucket.
internal sealed class LatencyHistogram
{
    private readonly int[] counts = new int[2002];
    private double total, maximum;
    internal void Record(long start, long end)
    {
        double ms = Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
        int bucket = (int)Math.Min(2001, Math.Ceiling(Math.Max(0, ms)));
        counts[bucket]++;
        total += ms;
        maximum = Math.Max(ms, maximum);
    }

    internal void MergeFrom(LatencyHistogram other)
    {
        for (int i = 0; i < counts.Length; i++) counts[i] += other.counts[i];
        total += other.total;
        maximum = Math.Max(maximum, other.maximum);
    }

    internal object Report()
    {
        int n = counts.Sum();
        return new { Samples = n, MeanMs = n == 0 ? (double?)null : total / n, MaxMs = n == 0 ? (double?)null : maximum,
            P50Ms = Percentile(n, .5), P95Ms = Percentile(n, .95), P99Ms = Percentile(n, .99),
            UpperBoundMs = Enumerable.Range(0, counts.Length).Where(i => counts[i] != 0).ToDictionary(i => i, i => counts[i]) };
    }

    internal object Summary()
    {
        int n = counts.Sum();
        return new { Samples = n, MeanMs = n == 0 ? (double?)null : total / n, MaxMs = n == 0 ? (double?)null : maximum,
            P50Ms = Percentile(n, .5), P95Ms = Percentile(n, .95), P99Ms = Percentile(n, .99) };
    }

    private int? Percentile(int n, double p)
    {
        if (n == 0) return null;
        int rank = (int)Math.Ceiling(n * p), seen = 0;
        for (int i = 0; i < counts.Length; i++)
            if ((seen += counts[i]) >= rank) return i;
        return null;
    }
}

