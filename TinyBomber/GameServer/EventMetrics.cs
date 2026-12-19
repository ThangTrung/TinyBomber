using System.Collections.ObjectModel;

namespace GameServer;

internal enum ServerEvent
{
    TcpFrameReceived, TcpFrameWritten, UdpDatagramReceived, UdpDatagramSent, TcpMalformed, UdpMalformed,
    MoveTcp, MoveUdp, MoveScopeRejected, MoveStale, MoveCollisionRejected, MoveCreditRejected,
    MoveAccepted, OwnerAck, Correction, FinalRefresh, BombRequest, BombPlaced, Explosion,
    SoftDestroyed, ItemSpawn, ItemCollect, RoundStart, RoundFinish
}

internal static class EventMetrics
{
    internal static readonly IReadOnlyList<ServerEvent> Names = Array.AsReadOnly(Enum.GetValues<ServerEvent>());
    private static readonly long[] totals = new long[Names.Count];
    internal static void Record(ServerEvent name, int count = 1) => Interlocked.Add(ref totals[(int)name], count);
    internal static IReadOnlyDictionary<string, long> Capture() =>
        new ReadOnlyDictionary<string, long>(Names.ToDictionary(name => name.ToString(), name => Interlocked.Read(ref totals[(int)name])));
}

internal sealed record TransportSample(int Pending, int HighWater, int InFlight, long HeartbeatSamples, double HeartbeatTotalMs,
    double? HeartbeatP95Ms = null, double? HeartbeatP99Ms = null);

internal sealed record TickWindow(IReadOnlyList<double> IntervalsMs, double RequestedSleepAvgMs,
    double SleepOvershootAvgMs, double DeadlineLatenessAvgMs, int WorkOverruns, int IntervalOverruns,
    IReadOnlyList<double>? WorkMs = null)
{
    public double? P50Ms => Quantile(IntervalsMs, 0.50);
    public double? P95Ms => Quantile(IntervalsMs, 0.95);
    public double? P99Ms => Quantile(IntervalsMs, 0.99);
    internal static double? Quantile(IReadOnlyList<double> sorted, double p) => sorted.Count == 0 ? null :
        sorted[(int)Math.Ceiling(sorted.Count * p) - 1];
}

