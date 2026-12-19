using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace GameServer;

internal sealed record MetricsExporterStatus(
    long DroppedSnapshots, long PendingSnapshots,
    long LastCsvSampleId, bool CsvFilesClosed, string? CsvError,
    double? GameplayWorkP95Ms = null, double? GameplayWorkP99Ms = null,
    double? HeartbeatRttP95Ms = null, double? HeartbeatRttP99Ms = null);

internal sealed record MetricsExporterStopResult(bool Completed, MetricsExporterStatus Status);

internal sealed class MetricsExporter
{
    internal const int QueueCapacity = 64;
    private const int MaxSessionSamples = 100_000;
    private readonly Channel<ServerMetricsSnapshot> queue = Channel.CreateBounded<ServerMetricsSnapshot>(
        new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
    private readonly Func<(TextWriter Server, TextWriter Rooms, TextWriter Workers)> openCsv;
    private readonly Task worker;
    private long dropped;
    private long pending;
    private long lastCsvSampleId;
    private int csvFilesClosed;
    private string? csvError;
    private readonly List<double> sessionWorkSamples = new(1024);
    private readonly List<double> sessionRttSamples = new(1024);
    private long lastRttCutoff;
    private double? sessionWorkP95, sessionWorkP99, sessionRttP95, sessionRttP99;

    internal string ServerCsvPath { get; }
    internal string RoomCsvPath { get; }
    internal string WorkerCsvPath { get; }

    internal MetricsExporter(string directory,
        Func<(TextWriter Server, TextWriter Rooms, TextWriter Workers)>? openCsv = null)
    {
        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        string runId = $"{stamp}_{Environment.ProcessId}_{Guid.NewGuid():N}";
        ServerCsvPath = Path.Combine(directory, $"server_metrics_{runId}.csv");
        RoomCsvPath = Path.Combine(directory, $"room_metrics_{runId}.csv");
        WorkerCsvPath = Path.Combine(directory, $"worker_metrics_{runId}.csv");
        this.openCsv = openCsv ?? OpenCsv;
        worker = Task.Run(RunAsync);
    }

    // Pending includes the snapshot currently being written plus the bounded queue.
    // This method performs no I/O and never waits for queue capacity.
    internal bool TryEnqueue(ServerMetricsSnapshot snapshot)
    {
        Interlocked.Increment(ref pending);
        if (queue.Writer.TryWrite(snapshot)) return true;
        Interlocked.Decrement(ref pending);
        Interlocked.Increment(ref dropped);
        return false;
    }

    internal MetricsExporterStatus ReadStatus() => new(
        Interlocked.Read(ref dropped), Interlocked.Read(ref pending),
        Interlocked.Read(ref lastCsvSampleId),
        Volatile.Read(ref csvFilesClosed) != 0, Volatile.Read(ref csvError),
        sessionWorkP95, sessionWorkP99, sessionRttP95, sessionRttP99);

    internal async Task<MetricsExporterStopResult> StopAsync(TimeSpan? timeout = null)
    {
        queue.Writer.TryComplete();
        try
        {
            await worker.WaitAsync(timeout ?? TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return new MetricsExporterStopResult(true, ReadStatus());
        }
        catch (TimeoutException)
        {
            // The worker retains ownership of its writers and can finish if blocked I/O resumes.
            return new MetricsExporterStopResult(false, ReadStatus());
        }
    }

    internal static string FormatStopResult(MetricsExporterStopResult result)
    {
        var status = result.Status;
        string csv = status.CsvError != null ? $"lỗi {status.CsvError}"
            : status.CsvFilesClosed ? "đã flush/đóng" : "chưa xác nhận flush/đóng";
        static string Fmt(double? v) => v.HasValue ? v.Value.ToString("F2", CultureInfo.InvariantCulture) : "n/a";
        return $"[METRICS] shutdown={(result.Completed ? "worker hoàn tất" : "TIMEOUT khi chờ exporter")} " +
            $"pending={status.PendingSnapshots} dropped={status.DroppedSnapshots} CSV={csv} " +
            $"work_p95_ms={Fmt(status.GameplayWorkP95Ms)} work_p99_ms={Fmt(status.GameplayWorkP99Ms)} " +
            $"rtt_p95_ms={Fmt(status.HeartbeatRttP95Ms)} rtt_p99_ms={Fmt(status.HeartbeatRttP99Ms)}";
    }

    private (TextWriter Server, TextWriter Rooms, TextWriter Workers) OpenCsv()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ServerCsvPath)!);
        var server = Open(ServerCsvPath);
        TextWriter? rooms = null;
        try
        {
            rooms = Open(RoomCsvPath);
            return (server, rooms, Open(WorkerCsvPath));
        }
        catch
        {
            CloseCsv(server);
            CloseCsv(rooms);
            throw;
        }

        static StreamWriter Open(string path) => new(new FileStream(path, FileMode.CreateNew,
            FileAccess.Write, FileShare.Read), new UTF8Encoding(true));
    }

    private async Task RunAsync()
    {
        TextWriter? server = null;
        TextWriter? rooms = null;
        TextWriter? workers = null;
        try
        {
            try
            {
                (server, rooms, workers) = openCsv();
                server.WriteLine(ServerCsvHeader);
                rooms.WriteLine(RoomCsvHeader);
                workers.WriteLine(WorkerCsvHeader);
            }
            catch (Exception ex) { RecordCsvError(ex); }

            long? lastSampleId = null;
            await foreach (var snapshot in queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    if (lastSampleId.HasValue && snapshot.SampleId <= lastSampleId) continue;
                    RecordSessionSamples(snapshot);
                    long droppedAtWrite = Interlocked.Read(ref dropped);
                    if (csvError == null)
                    {
                        try
                        {
                            foreach (var room in snapshot.Rooms)
                                rooms!.WriteLine(FormatRoomCsv(snapshot, room));
                            foreach (var worker in snapshot.Workers)
                                workers!.WriteLine(FormatWorkerCsv(snapshot, worker));
                            rooms!.Flush();
                            workers!.Flush();
                            // The summary follows all room rows for this sample.
                            server!.WriteLine(FormatServerCsv(snapshot, droppedAtWrite));
                            server.Flush();
                            Interlocked.Exchange(ref lastCsvSampleId, snapshot.SampleId);
                        }
                        catch (Exception ex) { RecordCsvError(ex); }
                    }
                    lastSampleId = snapshot.SampleId;
                }
                finally { Interlocked.Decrement(ref pending); }
            }
        }
        finally
        {
            FinalizeSessionSummary();
            bool serverClosed = CloseCsv(server);
            bool roomsClosed = CloseCsv(rooms);
            bool workersClosed = CloseCsv(workers);
            if (serverClosed && roomsClosed && workersClosed) Volatile.Write(ref csvFilesClosed, 1);
        }
    }

    private void RecordSessionSamples(ServerMetricsSnapshot snapshot)
    {
        if (sessionWorkSamples.Count < MaxSessionSamples)
        {
            bool anyWorkerWork = false;
            foreach (var w in snapshot.Workers)
            {
                if (w.Stale || w.Timing?.WorkMs is not { Count: > 0 } works) continue;
                anyWorkerWork = true;
                for (int i = 0; i < works.Count && sessionWorkSamples.Count < MaxSessionSamples; i++)
                    sessionWorkSamples.Add(works[i]);
            }
            if (!anyWorkerWork && snapshot.Timing?.WorkMs is { Count: > 0 } fallbackWorks)
            {
                for (int i = 0; i < fallbackWorks.Count && sessionWorkSamples.Count < MaxSessionSamples; i++)
                    sessionWorkSamples.Add(fallbackWorks[i]);
            }
        }

        if (snapshot.RecentRtt.Count > 0 && sessionRttSamples.Count < MaxSessionSamples)
        {
            long maxTs = lastRttCutoff;
            for (int i = 0; i < snapshot.RecentRtt.Count && sessionRttSamples.Count < MaxSessionSamples; i++)
            {
                var rtt = snapshot.RecentRtt[i];
                if (rtt.Timestamp <= lastRttCutoff) continue;
                sessionRttSamples.Add(rtt.Milliseconds);
                if (rtt.Timestamp > maxTs) maxTs = rtt.Timestamp;
            }
            lastRttCutoff = maxTs;
        }
    }

    private void FinalizeSessionSummary()
    {
        if (sessionWorkSamples.Count > 0)
        {
            sessionWorkSamples.Sort();
            sessionWorkP95 = TickWindow.Quantile(sessionWorkSamples, 0.95);
            sessionWorkP99 = TickWindow.Quantile(sessionWorkSamples, 0.99);
        }
        if (sessionRttSamples.Count > 0)
        {
            sessionRttSamples.Sort();
            sessionRttP95 = TickWindow.Quantile(sessionRttSamples, 0.95);
            sessionRttP99 = TickWindow.Quantile(sessionRttSamples, 0.99);
        }
    }

    private bool CloseCsv(TextWriter? writer)
    {
        if (writer == null) return false;
        bool success = true;
        try { writer.Flush(); }
        catch (Exception ex) { success = false; RecordCsvError(ex); }
        try { writer.Dispose(); }
        catch (Exception ex) { success = false; RecordCsvError(ex); }
        return success;
    }

    private void RecordCsvError(Exception error) =>
        Interlocked.CompareExchange(ref csvError, Describe(error), null);

    private static string Describe(Exception error) => $"{error.GetType().Name}: {error.Message}";
    internal const string WorkerCsvHeader =
        "sample_id,timestamp_utc,worker_id,worker_sample_utc,stale,rooms,members,tick_rate_per_second," +
        "waiting_actions,gameplay_peak,gameplay_rejected_total,tick_interval_p95_ms,tick_interval_p99_ms," +
        "gameplay_work_p95_ms,gameplay_work_p99_ms,tick_intervals_ms";

    internal static string FormatWorkerCsv(ServerMetricsSnapshot s, WorkerMetrics w) =>
        CsvRow(s.SampleId, s.TimestampUtc, w.Id, w.SampleUtc, w.Stale, w.Rooms, w.Members, w.TickRate,
            w.WaitingActions, w.GameplayPeak, w.GameplayRejected, w.Timing?.P95Ms, w.Timing?.P99Ms,
            w.GameplayWorkP95Ms, w.GameplayWorkP99Ms, Intervals(w.Timing));

    private static string? Intervals(TickWindow? timing) => timing == null ? null :
        string.Join("|", timing.IntervalsMs.Select(ms => ms.ToString("F4", CultureInfo.InvariantCulture)));

    internal const string RoomCsvHeader =
        "sample_id,timestamp_utc,room_id,phase,members,ready_clients,round_participants,active_players,alive_players,round_id";

    internal static readonly string ServerCsvHeader =
        "sample_id,timestamp_utc,window_seconds,connections,ready_clients,rooms,waiting_rooms,playing_rooms,finished_rooms," +
        "room_members,round_participants,active_players,alive_players,waiting_actions,largest_action_batch,successful_actions,failed_actions," +
        "action_samples,action_avg_ms,action_max_ms,room_update_samples,room_update_avg_ms,room_update_max_ms," +
        "gameplay_work_samples,gameplay_work_avg_ms,gameplay_work_max_ms,gameplay_work_p95_ms,gameplay_work_p99_ms,sleep_samples,sleep_avg_ms,sleep_max_ms," +
        "tick_interval_samples,tick_interval_avg_ms,tick_interval_max_ms,non_sleep_wall_samples,non_sleep_wall_avg_ms,non_sleep_wall_max_ms," +
        "tick_rate_per_second,snapshot_capture_ms,process_timestamp_utc,cpu_percent_total_logical_capacity,logical_processors," +
        "working_set_bytes,process_query_ms,process_sample_age_ms,process_error," +
        "tcp_received_bytes,tcp_completed_write_bytes,tcp_send_errors,udp_received_bytes,udp_completed_send_bytes,udp_send_errors," +
        "network_interval_seconds,tcp_received_bytes_per_second,tcp_completed_write_bytes_per_second," +
        "udp_received_bytes_per_second,udp_completed_send_bytes_per_second,dropped_snapshots," +
        "tcp_queue_depth,tcp_queue_high_water,tcp_in_flight,heartbeat_rtt_samples,heartbeat_rtt_total_ms,heartbeat_rtt_p95_ms,heartbeat_rtt_p99_ms," +
        "private_bytes,managed_bytes,gc_gen0,gc_gen1,gc_gen2,threads,handles,requested_sleep_avg_ms," +
        "sleep_overshoot_avg_ms,deadline_lateness_avg_ms,work_overruns,interval_overruns,tick_intervals_ms," +
        string.Join(",", EventMetrics.Names);

    internal static string FormatServerCsv(ServerMetricsSnapshot s, long dropped)
    {
        var p = s.Process;
        var n = s.Network?.Totals;
        var r = s.Network?.Rates;
        return CsvRow(s.SampleId, s.TimestampUtc, s.WindowSeconds, s.ConnectedClients, s.ReadyClients,
            s.RoomCount, s.WaitingRooms, s.PlayingRooms, s.FinishedRooms, s.RoomMembers, s.RoundParticipants,
            s.ActivePlayers, s.AlivePlayers, s.WaitingActions, s.LargestActionBatch, s.SuccessfulActions, s.FailedActions,
            s.ActionProcessingMs.Samples, s.ActionProcessingMs.Average, s.ActionProcessingMs.Maximum,
            s.RoomUpdateMs.Samples, s.RoomUpdateMs.Average, s.RoomUpdateMs.Maximum,
            s.GameplayWorkMs.Samples, s.GameplayWorkMs.Average, s.GameplayWorkMs.Maximum, s.GameplayWorkMs.P95, s.GameplayWorkMs.P99,
            s.SleepElapsedMs.Samples, s.SleepElapsedMs.Average, s.SleepElapsedMs.Maximum,
            s.TickIntervalMs.Samples, s.TickIntervalMs.Average, s.TickIntervalMs.Maximum,
            s.TickNonSleepWallMs.Samples, s.TickNonSleepWallMs.Average, s.TickNonSleepWallMs.Maximum,
            s.TickRate, s.SnapshotCaptureMs, p?.TimestampUtc, p?.CpuPercent, p?.LogicalProcessors,
            p?.WorkingSetBytes, p?.QueryMs, s.ProcessSampleAgeMs, p?.Error,
            n?.TcpReceivedBytes, n?.TcpCompletedWriteBytes, n?.TcpSendErrors,
            n?.UdpReceivedBytes, n?.UdpCompletedSendBytes, n?.UdpSendErrors,
            s.Network?.IntervalSeconds, r?.TcpReceivedBytesPerSecond, r?.TcpCompletedWriteBytesPerSecond,
            r?.UdpReceivedBytesPerSecond, r?.UdpCompletedSendBytesPerSecond, dropped,
            s.Transport?.Pending, s.Transport?.HighWater, s.Transport?.InFlight, s.Transport?.HeartbeatSamples, s.Transport?.HeartbeatTotalMs,
            s.Transport?.HeartbeatP95Ms, s.Transport?.HeartbeatP99Ms,
            p?.Resources?.PrivateBytes, p?.Resources?.ManagedBytes, p?.Resources?.Gen0, p?.Resources?.Gen1, p?.Resources?.Gen2,
            p?.Resources?.Threads, p?.Resources?.Handles, s.Timing?.RequestedSleepAvgMs, s.Timing?.SleepOvershootAvgMs,
            s.Timing?.DeadlineLatenessAvgMs, s.Timing?.WorkOverruns, s.Timing?.IntervalOverruns,
            Intervals(s.Timing)) +
            "," + string.Join(",", EventMetrics.Names.Select(name => s.Events?.GetValueOrDefault(name.ToString()).ToString(CultureInfo.InvariantCulture)));
    }

    internal static string FormatRoomCsv(ServerMetricsSnapshot s, RoomMetrics room) =>
        CsvRow(s.SampleId, s.TimestampUtc, room.Id, room.Phase, room.Members, room.ReadyClients,
            room.RoundParticipants, room.ActivePlayers, room.AlivePlayers, room.RoundId);

    private static string CsvRow(params object?[] values) => string.Join(",", values.Select(value =>
    {
        string text = value switch
        {
            null => "",
            DateTimeOffset time => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()!
        };
        return text.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0
            ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
    }));
}
