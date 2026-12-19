using System.Collections.ObjectModel;
using System.Diagnostics;
using GameShared;

namespace GameServer;

internal readonly record struct ActionBatchMetrics(
    double ProcessingMs, double SleepMs, int BatchSize, int Succeeded, int Failed, double RequestedSleepMs = 0, double DeadlineLatenessMs = 0);

internal sealed record MetricSummary(int Samples, double? Average, double? Maximum,
    double? P95 = null, double? P99 = null);

internal sealed record RoomMetrics(
    int Id, MatchPhase Phase, int Members, int ReadyClients,
    int RoundParticipants, int ActivePlayers, int AlivePlayers, int RoundId = 0)
{
    internal IReadOnlyList<RoomMemberSample>? MemberSamples { get; init; }

    // Called on the room owner. Only IDs, flags and immutable membership identities leave the worker.
    internal static RoomMetrics Capture(GameLogic room) => new RoomMetrics(room.Id, room.Phase, 0, 0, 0, 0, 0, room.RoundId)
    {
        MemberSamples = Array.AsReadOnly(room.Members.Select(slot => new RoomMemberSample(slot.id, slot.tcp.Membership,
            slot.IsReady, slot.player != null, slot.player is { isAlive: true })).ToArray())
    }.CountMembers(null);

    internal RoomMetrics CountMembers(IReadOnlyDictionary<int, RoomMembership>? routes)
    {
        int members = 0, ready = 0, participants = 0, alive = 0;
        foreach (var member in MemberSamples!)
        {
            if (routes != null && (!routes.TryGetValue(member.Slot, out var current) ||
                !ReferenceEquals(current, member.Membership))) continue;
            members++;
            if (member.Ready) ready++;
            if (member.Participant) participants++;
            if (member.Alive) alive++;
        }
        bool playing = Phase == MatchPhase.Playing;
        return this with
        {
            Members = members, ReadyClients = ready, RoundParticipants = participants,
            ActivePlayers = playing ? participants : 0, AlivePlayers = playing ? alive : 0,
            MemberSamples = routes == null ? MemberSamples : null
        };
    }
}

internal sealed record RoomMemberSample(int Slot, RoomMembership? Membership, bool Ready, bool Participant, bool Alive);
internal readonly record struct HeartbeatRtt(long Timestamp, double Milliseconds);
internal sealed record WorkerMetrics(int Id, DateTimeOffset? SampleUtc, bool Stale, double? TickRate,
    int Rooms, int Members, int WaitingActions, int GameplayPeak, long GameplayRejected, TickWindow? Timing,
    double? GameplayWorkP95Ms = null, double? GameplayWorkP99Ms = null);

internal sealed record ServerMetricsSnapshot(
    DateTimeOffset TimestampUtc, double WindowSeconds, int ConnectedClients, int ReadyClients,
    ReadOnlyCollection<RoomMetrics> Rooms, int WaitingActions, int LargestActionBatch,
    long SuccessfulActions, long FailedActions, MetricSummary ActionProcessingMs,
    MetricSummary RoomUpdateMs, MetricSummary GameplayWorkMs, MetricSummary SleepElapsedMs,
    MetricSummary TickIntervalMs, MetricSummary TickNonSleepWallMs, double? TickRate,
    double SnapshotCaptureMs, ProcessMetricsSample? Process, double? ProcessSampleAgeMs,
    NetworkMetricsSnapshot? Network = null, long SampleId = 0, IReadOnlyDictionary<string, long>? Events = null, TransportSample? Transport = null, TickWindow? Timing = null)
{
    public long PublishedAt { get; init; }
    public int GameplayPeak { get; init; }
    public long GameplayRejected { get; init; }
    public IReadOnlyList<HeartbeatRtt> RecentRtt { get; init; } = Array.Empty<HeartbeatRtt>();
    public IReadOnlyList<WorkerMetrics> Workers { get; init; } = Array.Empty<WorkerMetrics>();
    public int RoomCount => Rooms.Count;
    public int WaitingRooms => Rooms.Count(room => room.Phase == MatchPhase.Waiting);
    public int PlayingRooms => Rooms.Count(room => room.Phase == MatchPhase.Playing);
    public int FinishedRooms => Rooms.Count(room => room.Phase == MatchPhase.Finished);
    public int RoomMembers => Rooms.Sum(room => room.Members);
    public int RoundParticipants => Rooms.Sum(room => room.RoundParticipants);
    public int ActivePlayers => Rooms.Sum(room => room.ActivePlayers);
    public int AlivePlayers => Rooms.Sum(room => room.AlivePlayers);
}

internal sealed class ServerMetrics
{
    private sealed class Accumulator
    {
        private int count;
        private double sum;
        private double maximum;

        internal void Add(double value)
        {
            count++;
            sum += value;
            maximum = Math.Max(maximum, value);
        }

        internal MetricSummary Take()
        {
            var result = new MetricSummary(count, count == 0 ? null : sum / count,
                count == 0 ? null : maximum);
            count = 0;
            sum = maximum = 0;
            return result;
        }
    }

    private readonly Accumulator actions = new();
    private readonly Accumulator rooms = new();
    private readonly Accumulator gameplay = new();
    private readonly Accumulator sleep = new();
    private readonly Accumulator intervals = new();
    private readonly Accumulator nonSleep = new();
    private readonly List<double> intervalSamples = new(64);
    private readonly List<double> workSamples = new(64);
    private double requestedSleep, overshoot, lateness;
    private int workOverruns, intervalOverruns;
    private long windowStart;
    private long? previousTickStart;
    private ActionBatchMetrics? pendingBatch;
    private double pendingRoomMs;
    private int largestBatch;
    private long successful;
    private long failed;
    private ServerMetricsSnapshot? latest;
    private long sampleId;

    internal ServerMetrics(long startTimestamp) => windowStart = startTimestamp;
    internal ServerMetricsSnapshot? Latest => Volatile.Read(ref latest);

    internal void BeginTick(long timestamp)
    {
        // Closing the previous interval here includes its monitoring work and scheduler delays.
        // Gameplay counts in a snapshot are current; timing aggregates contain completed intervals.
        if (previousTickStart is long start && pendingBatch is ActionBatchMetrics batch)
        {
            double intervalMs = Stopwatch.GetElapsedTime(start, timestamp).TotalMilliseconds;
            if (intervalSamples.Count < 256) intervalSamples.Add(intervalMs);
            requestedSleep += batch.RequestedSleepMs;
            overshoot += batch.SleepMs - batch.RequestedSleepMs;
            lateness += batch.DeadlineLatenessMs;
            if (intervalMs - batch.SleepMs > 1000d / 30) workOverruns++;
            if (intervalMs > 1000d / 30) intervalOverruns++;
            double workMs = batch.ProcessingMs + pendingRoomMs;
            actions.Add(batch.ProcessingMs);
            rooms.Add(pendingRoomMs);
            gameplay.Add(workMs);
            if (workSamples.Count < 256) workSamples.Add(workMs);
            sleep.Add(batch.SleepMs);
            intervals.Add(intervalMs);
            nonSleep.Add(intervalMs - batch.SleepMs);
            largestBatch = Math.Max(largestBatch, batch.BatchSize);
            successful += batch.Succeeded;
            failed += batch.Failed;
        }
        previousTickStart = timestamp;
        pendingBatch = null;
    }

    internal void EndGameplay(ActionBatchMetrics batch, double roomUpdateMs)
    {
        pendingBatch = batch;
        pendingRoomMs = roomUpdateMs;
    }

    internal ServerMetricsSnapshot Publish(long timestamp, DateTimeOffset utc,
        int connectedClients, int readyClients, IEnumerable<RoomMetrics> roomMetrics,
        int waitingActions, long captureStarted, ProcessMetricsSample? process,
        NetworkMetricsSnapshot? network = null, TransportSample? transport = null, long? workerWindow = null,
        int gameplayPeak = 0, long gameplayRejected = 0)
    {
        double windowSeconds = Stopwatch.GetElapsedTime(windowStart, timestamp).TotalSeconds;
        var copiedRooms = Array.AsReadOnly(roomMetrics.ToArray());
        double captureMs = Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds;
        MetricSummary tickIntervals = intervals.Take();
        intervalSamples.Sort();
        workSamples.Sort();
        var sortedWork = Array.AsReadOnly(workSamples.ToArray());
        int divisor = Math.Max(1, tickIntervals.Samples);
        var timing = new TickWindow(Array.AsReadOnly(intervalSamples.ToArray()), requestedSleep / divisor,
            overshoot / divisor, lateness / divisor, workOverruns, intervalOverruns, sortedWork);
        intervalSamples.Clear();
        workSamples.Clear();
        requestedSleep = overshoot = lateness = 0;
        workOverruns = intervalOverruns = 0;
        var gameplaySummary = gameplay.Take() with
        {
            P95 = TickWindow.Quantile(sortedWork, 0.95),
            P99 = TickWindow.Quantile(sortedWork, 0.99)
        };
        var snapshot = new ServerMetricsSnapshot(utc, windowSeconds, connectedClients, readyClients,
            copiedRooms, waitingActions, largestBatch, successful, failed,
            actions.Take(), rooms.Take(), gameplaySummary, sleep.Take(), tickIntervals, nonSleep.Take(),
            tickIntervals.Samples == 0 || tickIntervals.Average <= 0
                ? null : 1000.0 / tickIntervals.Average,
            captureMs, process, process == null ? null :
                Stopwatch.GetElapsedTime(process.Timestamp, timestamp).TotalMilliseconds, network, workerWindow ?? ++sampleId, workerWindow.HasValue ? null : EventMetrics.Capture(), transport, timing)
        { PublishedAt = timestamp, GameplayPeak = gameplayPeak, GameplayRejected = gameplayRejected };
        largestBatch = 0;
        successful = failed = 0;
        windowStart = timestamp;
        Volatile.Write(ref latest, snapshot);
        return snapshot;
    }
}
