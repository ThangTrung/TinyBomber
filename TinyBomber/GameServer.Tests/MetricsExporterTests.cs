using System.Diagnostics;
using System.Globalization;
using System.Text;
using GameShared;

namespace GameServer.Tests;

public sealed class MetricsExporterTests
{
    private static ServerMetricsSnapshot Snapshot(long id = 1, int roomCount = 1)
    {
        var rooms = Enumerable.Range(1, roomCount).Select(room =>
            new RoomMetrics(room, MatchPhase.Playing, 3, 2, 2, 2, 1));
        var collector = new ServerMetrics(0);
        long now = Stopwatch.GetTimestamp();
        return collector.Publish(now, new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.FromHours(7)),
            3, 2, rooms, 4, now, null) with { SampleId = id, WindowSeconds = 1.25 };
    }

    private static Dictionary<string, string> ServerRow(string row) =>
        MetricsExporter.ServerCsvHeader.Split(',').Zip(ParseCsv(row)).ToDictionary(pair => pair.First, pair => pair.Second);

    private static string[] ParseCsv(string row)
    {
        var result = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < row.Length; i++)
        {
            char ch = row[i];
            if (ch == '"')
            {
                if (quoted && i + 1 < row.Length && row[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (ch == ',' && !quoted) { result.Add(cell.ToString()); cell.Clear(); }
            else cell.Append(ch);
        }
        result.Add(cell.ToString());
        return result.ToArray();
    }

    [Fact]
    public void FormattingUsesSameSampleAndDistinguishesMissingValuesFromZero()
    {
        var sample = Snapshot(42);
        var row = ServerRow(MetricsExporter.FormatServerCsv(sample, 7));
        Assert.Equal(MetricsExporter.ServerCsvHeader.Split(',').Length, ParseCsv(MetricsExporter.FormatServerCsv(sample, 7)).Length);
        Assert.Equal("42", row["sample_id"]);
        Assert.Equal("3", row["connections"]);
        Assert.Equal("7", row["dropped_snapshots"]);
        Assert.Equal("", row["tick_rate_per_second"]);
        Assert.Equal("", row["cpu_percent_total_logical_capacity"]);
        var withZeros = sample with { TickRate = 0 };
        Assert.Equal("0", ServerRow(MetricsExporter.FormatServerCsv(withZeros, 0))["tick_rate_per_second"]);
        string[] room = ParseCsv(MetricsExporter.FormatRoomCsv(sample, sample.Rooms[0]));
        Assert.Equal(row["sample_id"], room[0]);
        Assert.Equal(row["timestamp_utc"], room[1]);
        Assert.EndsWith("+00:00", room[1]);
    }

    [Theory]
    [InlineData("vi-VN")]
    [InlineData("fr-FR")]
    public void CsvUsesInvariantCultureAndEscapesText(string culture)
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var sample = Snapshot() with
            {
                TickRate = 29.5,
                Process = new ProcessMetricsSample(0, DateTimeOffset.UtcNow, 0, 0, 12, 0.25,
                    "lỗi, \"ổ đĩa\"\r\nchi tiết")
            };
            string csv = MetricsExporter.FormatServerCsv(sample, 0);
            var row = ServerRow(csv);
            Assert.Equal("1.25", row["window_seconds"]);
            Assert.Equal("29.5", row["tick_rate_per_second"]);
            Assert.Equal("0.25", row["process_query_ms"]);
            Assert.Equal(sample.Process.Error, row["process_error"]);
            Assert.Contains("\"lỗi, \"\"ổ đĩa\"\"\r\nchi tiết\"", csv);
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public async Task NormalShutdownFlushesClosesAndCreatesSeparateUtf8FilesForEachRun()
    {
        string directory = Path.Combine(Path.GetTempPath(), "TinyBomberMetricsTests_" + Guid.NewGuid().ToString("N"));
        try
        {
            var exporter = new MetricsExporter(directory);
            var first = Snapshot(1, 6) with
            {
                GameplayWorkMs = new MetricSummary(3, 2.0, 5.0, 4.5, 5.0),
                Transport = new TransportSample(0, 0, 0, 3, 45.0, 22.5, 25.0),
                RecentRtt = Array.AsReadOnly(new[] { new HeartbeatRtt(10, 10.0), new HeartbeatRtt(20, 22.5), new HeartbeatRtt(30, 25.0) }),
                Workers = Array.AsReadOnly(new[] { new WorkerMetrics(0, DateTimeOffset.UtcNow, false, 30, 6, 18, 5, 60, 3,
                    new TickWindow(Array.AsReadOnly(new[] { 32d, 34d }), 0, 0, 0, 0, 0, Array.AsReadOnly(new[] { 1.5d, 4.5d, 5.0d })),
                    4.5, 5.0) })
            };
            Assert.True(exporter.TryEnqueue(first));
            Assert.True(exporter.TryEnqueue(first));
            Assert.True(exporter.TryEnqueue(Snapshot(2)));
            var stop = await exporter.StopAsync();
            Assert.True(stop.Completed);
            Assert.True(stop.Status.CsvFilesClosed);
            Assert.Null(stop.Status.CsvError);
            Assert.Equal(0, stop.Status.PendingSnapshots);
            Assert.Equal(2, stop.Status.LastCsvSampleId);
            Assert.Equal(5.0, stop.Status.GameplayWorkP95Ms);
            Assert.Equal(5.0, stop.Status.GameplayWorkP99Ms);
            Assert.Equal(25.0, stop.Status.HeartbeatRttP95Ms);
            Assert.Equal(25.0, stop.Status.HeartbeatRttP99Ms);
            string stopText = MetricsExporter.FormatStopResult(stop);
            Assert.Contains("work_p95_ms=5.00", stopText);
            Assert.Contains("rtt_p99_ms=25.00", stopText);
            string[] server = File.ReadAllLines(exporter.ServerCsvPath);
            string[] rooms = File.ReadAllLines(exporter.RoomCsvPath);
            string[] workers = File.ReadAllLines(exporter.WorkerCsvPath);
            Assert.Equal(MetricsExporter.WorkerCsvHeader, workers[0]);
            var worker = workers[0].Split(',').Zip(ParseCsv(workers[1])).ToDictionary(p => p.First, p => p.Second);
            Assert.Equal("34", worker["tick_interval_p95_ms"]);
            Assert.Equal("4.5", worker["gameplay_work_p95_ms"]);
            Assert.Equal("5", worker["gameplay_work_p99_ms"]);
            Assert.Equal("3", worker["gameplay_rejected_total"]);
            Assert.Equal("5", worker["waiting_actions"]);
            var serverRow1 = ServerRow(server[1]);
            Assert.Equal("4.5", serverRow1["gameplay_work_p95_ms"]);
            Assert.Equal("5", serverRow1["gameplay_work_p99_ms"]);
            Assert.Equal("22.5", serverRow1["heartbeat_rtt_p95_ms"]);
            Assert.Equal("25", serverRow1["heartbeat_rtt_p99_ms"]);
            Assert.Equal(3, server.Length);
            Assert.Equal(8, rooms.Length);
            Assert.Equal(MetricsExporter.ServerCsvHeader, server[0]);
            Assert.Equal(MetricsExporter.RoomCsvHeader, rooms[0]);
            Assert.Equal(6, rooms.Skip(1).Select(ParseCsv).Count(row => row[0] == "1"));
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(exporter.ServerCsvPath).Take(3));
            using (File.Open(exporter.ServerCsvPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            using (File.Open(exporter.RoomCsvPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            var nextRun = new MetricsExporter(directory);
            Assert.True((await nextRun.StopAsync()).Completed);
            Assert.NotEqual(exporter.ServerCsvPath, nextRun.ServerCsvPath);
            Assert.Equal(6, Directory.GetFiles(directory).Length);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                foreach (string path in Directory.GetFiles(directory)) File.Delete(path);
                Directory.Delete(directory);
            }
        }
    }

    [Fact]
    public async Task FullQueueDropsNewestWithoutWaitingAndPreservesSampleIdGap()
    {
        using var server = new BlockingWriter();
        using var rooms = new StringWriter();
        var exporter = new MetricsExporter("unused", () => (server, rooms, TextWriter.Null));
        try
        {
            Assert.True(exporter.TryEnqueue(Snapshot(1)));
            Assert.True(server.Entered.Wait(TimeSpan.FromSeconds(5)));
            for (int id = 2; id <= 65; id++) Assert.True(exporter.TryEnqueue(Snapshot(id)));
            Assert.False(exporter.TryEnqueue(Snapshot(66)));
            Assert.Equal(1, exporter.ReadStatus().DroppedSnapshots);
            Assert.Equal(65, exporter.ReadStatus().PendingSnapshots);
            server.Release.Set();
            await WaitUntil(() => exporter.ReadStatus().PendingSnapshots == 0);
            Assert.True(exporter.TryEnqueue(Snapshot(67)));
            var result = await exporter.StopAsync();
            Assert.True(result.Completed);
            var lines = server.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            var ids = lines.Skip(1).Select(row => ServerRow(row)["sample_id"]).ToArray();
            Assert.DoesNotContain("66", ids);
            Assert.Equal("67", ids[^1]);
        }
        finally
        {
            server.Release.Set();
            await exporter.StopAsync();
        }
    }

    [Fact]
    public async Task ShutdownWithBlockedWorkerReportsTimeoutAndOutstandingData()
    {
        using var server = new BlockingWriter();
        using var rooms = new StringWriter();
        var exporter = new MetricsExporter("unused", () => (server, rooms, TextWriter.Null));
        try
        {
            exporter.TryEnqueue(Snapshot());
            Assert.True(server.Entered.Wait(TimeSpan.FromSeconds(5)));
            exporter.TryEnqueue(Snapshot(2));
            var result = await exporter.StopAsync(TimeSpan.FromMilliseconds(20));
            Assert.False(result.Completed);
            Assert.Equal(2, result.Status.PendingSnapshots);
            Assert.False(result.Status.CsvFilesClosed);
            string report = MetricsExporter.FormatStopResult(result);
            Assert.Contains("TIMEOUT", report);
            Assert.Contains("pending=2", report);
            Assert.Contains("chưa xác nhận flush/đóng", report);
        }
        finally
        {
            server.Release.Set();
            var drained = await exporter.StopAsync();
            Assert.True(drained.Completed);
            Assert.True(drained.Status.CsvFilesClosed);
            Assert.Equal(0, drained.Status.PendingSnapshots);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownReportsTimeoutDuringCsvFlushOrClose(bool blockDispose)
    {
        using var server = new BlockingFinalizationWriter(blockDispose);
        using var rooms = new StringWriter();
        var exporter = new MetricsExporter("unused", () => (server, rooms, TextWriter.Null));
        try
        {
            // Headers also need final flush/close when no snapshot has been queued.
            Task<MetricsExporterStopResult> stopping = exporter.StopAsync(TimeSpan.FromMilliseconds(100));
            Assert.True(server.Entered.Wait(TimeSpan.FromSeconds(5)));
            var result = await stopping;
            Assert.False(result.Completed);
            Assert.Equal(0, result.Status.PendingSnapshots);
            Assert.False(result.Status.CsvFilesClosed);
            Assert.Contains("TIMEOUT", MetricsExporter.FormatStopResult(result));
            Assert.Contains("chưa xác nhận flush/đóng", MetricsExporter.FormatStopResult(result));
        }
        finally
        {
            server.Release.Set();
            var completed = await exporter.StopAsync();
            Assert.True(completed.Completed);
            Assert.True(completed.Status.CsvFilesClosed);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CsvOpenOrWriteFailureIsReportedOnShutdown(bool failOpen)
    {
        using var server = new FailingWriter();
        using var rooms = new StringWriter();
        var exporter = new MetricsExporter("unused", () =>
            failOpen ? throw new IOException("controlled open failure") : (server, rooms, TextWriter.Null));
        exporter.TryEnqueue(Snapshot());
        exporter.TryEnqueue(Snapshot(2));
        var result = await exporter.StopAsync();
        Assert.True(result.Completed);
        Assert.Contains("controlled", result.Status.CsvError);
        Assert.Contains("CSV=lỗi", MetricsExporter.FormatStopResult(result));
    }

    [Fact]
    public void CollectorAssignsIncreasingSampleIds()
    {
        var metrics = new ServerMetrics(0);
        long now = Stopwatch.GetTimestamp();
        var first = metrics.Publish(now, DateTimeOffset.UtcNow, 0, 0, Array.Empty<RoomMetrics>(), 0, now, null);
        var second = metrics.Publish(now + 1, DateTimeOffset.UtcNow, 0, 0, Array.Empty<RoomMetrics>(), 0, now, null);
        Assert.Equal(1, first.SampleId);
        Assert.Equal(2, second.SampleId);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        long started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started).TotalSeconds > 5) throw new TimeoutException();
            await Task.Delay(5);
        }
    }

    private sealed class FailingWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("controlled write failure");
    }

    private sealed class BlockingWriter : StringWriter
    {
        internal ManualResetEventSlim Entered { get; } = new();
        internal ManualResetEventSlim Release { get; } = new();
        public override void WriteLine(string? value)
        {
            if (value == MetricsExporter.ServerCsvHeader) { base.WriteLine(value); return; }
            Entered.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("controlled block");
            base.WriteLine(value);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Release.Set();
                Entered.Dispose();
                Release.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class BlockingFinalizationWriter(bool blockDispose) : StringWriter
    {
        private bool disposed;
        internal ManualResetEventSlim Entered { get; } = new();
        internal ManualResetEventSlim Release { get; } = new();
        private void Block()
        {
            Entered.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("controlled finalization block");
        }
        public override void Flush()
        {
            if (!blockDispose) Block();
            base.Flush();
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                if (blockDispose) Block();
                disposed = true;
                Entered.Dispose();
                Release.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
