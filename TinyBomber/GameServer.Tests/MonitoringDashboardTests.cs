using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Diagnostics;
using GameServer.Monitoring;
using GameShared;

namespace GameServer.Tests;

[Collection("Network metrics server state")]
public sealed class MonitoringDashboardTests
{
    [Fact]
    public void OnlyExplicitValidPortEnablesDashboard()
    {
        Assert.True(Program.TryParseOptions([], out int limit, out int? port));
        Assert.Null(port);
        Assert.Equal(8, limit);
        Assert.True(Program.TryParseOptions([], out _, out _, out _, out bool csv));
        Assert.False(csv);
        Assert.True(Program.TryParseOptions(["--metrics-csv", "--workers", "2"], out _, out _, out int workers, out csv));
        Assert.True(csv);
        Assert.Equal(2, workers);
        Assert.False(Program.TryParseOptions(["--metrics-csv", "--metrics-csv"], out _, out _, out _, out _));
        Assert.True(Program.TryParseOptions(["--dashboard-port","8080","--max-connections","4"], out limit, out port));
        Assert.Equal(8080, port);
        Assert.Equal(4, limit);
        foreach (string[] args in new[] { new[] {"--dashboard-port","0"}, ["--dashboard-port","65536"],
            ["--dashboard-port","8080","--dashboard-port","8081"], ["--dashboard-port"] })
            Assert.False(Program.TryParseOptions(args, out _, out _));
    }

    [Fact]
    public async Task AmbientEndpointConfigurationCannotAddAListener()
    {
        const string setting = "Kestrel__Endpoints__Unexpected__Url";
        string? original = Environment.GetEnvironmentVariable(setting);
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        try
        {
            Environment.SetEnvironmentVariable(setting, $"http://127.0.0.1:{((IPEndPoint)occupied.LocalEndpoint).Port}");
            await using var web = Assert.IsType<MonitoringDashboard>(await MonitoringDashboard.StartAsync(
                0, Stopwatch.GetTimestamp(), 8, () => null));
            var endpoint = new Uri(web.Address);
            Assert.Equal("127.0.0.1", endpoint.Host);
            Assert.NotEqual(((IPEndPoint)occupied.LocalEndpoint).Port, endpoint.Port);
        }
        finally { Environment.SetEnvironmentVariable(setting, original); }
    }

    [Fact]
    public async Task ReadsPublishedSnapshotOnceAndServesOnlyEmbeddedAssets()
    {
        ServerMetricsSnapshot? latest = null;
        var metrics = new ServerMetrics(Stopwatch.GetTimestamp());
        int reads = 0;
        var timer = Stopwatch.GetTimestamp();
        await using var app = Assert.IsType<MonitoringDashboard>(await MonitoringDashboard.StartAsync(0, timer, 8,
            () => { Interlocked.Increment(ref reads); return Volatile.Read(ref latest); }));
        using var client = new HttpClient { BaseAddress = new Uri(app.Address), Timeout = TimeSpan.FromSeconds(5) };
        Assert.Equal("127.0.0.1", client.BaseAddress.Host);
        using var initial = await client.GetAsync("/api/monitor");
        Assert.True(initial.Headers.CacheControl?.NoStore);
        var starting = JsonDocument.Parse(await initial.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("starting", starting.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, starting.GetProperty("metrics").ValueKind);
        foreach (string asset in new[] {"/","/monitor.css","/monitor.js"})
            Assert.NotEmpty(await client.GetStringAsync(asset));
        using var denied = await client.PostAsync("/api/monitor", null);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, denied.StatusCode);

        var snapshot = Publish(1);
        var row = MetricsExporter.FormatRoomCsv(snapshot,snapshot.Rooms.Single());
        var snapshotJson = await client.GetStringAsync("/api/monitor");
        Assert.DoesNotContain("private-test-error",snapshotJson);
        var json = JsonDocument.Parse(snapshotJson).RootElement;
        Assert.Equal(8, json.GetProperty("maxConnections").GetInt32());
        Assert.False(json.TryGetProperty("sampleId", out _));
        Assert.False(json.TryGetProperty("diagnostics", out _));
        Assert.Equal("partial", json.GetProperty("state").GetString());
        Assert.Equal("stale", json.GetProperty("workers")[1].GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("workers")[1].GetProperty("tickRate").ValueKind);
        var values = json.GetProperty("metrics");
        Assert.Equal(29, values.GetProperty("tickRate").GetDouble());
        Assert.Equal(12, values.GetProperty("pingMs").GetDouble());
        Assert.Equal(100, values.GetProperty("receiveBytesPerSecond").GetDouble());
        Assert.Equal(300, values.GetProperty("sendBytesPerSecond").GetDouble());
        Assert.Equal(snapshot.TimestampUtc,json.GetProperty("sampleUtc").GetDateTimeOffset());
        Assert.Equal("1",row.Split(',')[0]);
        Assert.Equal(1,json.GetProperty("rooms")[0].GetProperty("members").GetInt32());

        using var stop = new CancellationTokenSource();
        var publisher = Task.Run(async () =>
        {
            int id=2;
            while(!stop.IsCancellationRequested) { Publish(id++); await Task.Delay(1); }
        });
        try
        {
            await Task.WhenAll(Enumerable.Range(0,24).Select(async _ =>
            {
                var response=JsonDocument.Parse(await client.GetStringAsync("/api/monitor")).RootElement;
                Assert.Equal(response.GetProperty("metrics").GetProperty("connectedClients").GetInt32(),
                    response.GetProperty("rooms")[0].GetProperty("members").GetInt32());
            }));
        }
        finally { stop.Cancel();await publisher; }
        Assert.Equal(26,reads);
        Volatile.Write(ref latest, snapshot with { RecentRtt = new[] { new HeartbeatRtt(timer - 20 * Stopwatch.Frequency, 1000) } });
        var noPing = JsonDocument.Parse(await client.GetStringAsync("/api/monitor")).RootElement;
        Assert.Equal(JsonValueKind.Null, noPing.GetProperty("metrics").GetProperty("pingMs").ValueKind);
        Volatile.Write(ref latest, snapshot with { PublishedAt = timer - 4 * Stopwatch.Frequency });
        var stale = JsonDocument.Parse(await client.GetStringAsync("/api/monitor")).RootElement;
        Assert.Equal("stale", stale.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, stale.GetProperty("metrics").ValueKind);
        Assert.Equal("stale", stale.GetProperty("workers")[0].GetProperty("state").GetString());

        ServerMetricsSnapshot Publish(int members)
        {
            long now = Stopwatch.GetTimestamp();
            var next = metrics.Publish(now, DateTimeOffset.UtcNow, members, members,
                [new RoomMetrics(1, MatchPhase.Playing, members, members, 1, 1, 1)], 0, now,
                new ProcessMetricsSample(timer, DateTimeOffset.UtcNow, null, null, 1, 0, "private-test-error"),
                new NetworkMetricsSnapshot(now, 1, new NetworkTotals(0,0,0,0,0,0), new NetworkByteRates(40,120,60,180)))
                with
                {
                    TickRate = 29,
                    RecentRtt = Array.AsReadOnly(new[] { new HeartbeatRtt(now, 12), new HeartbeatRtt(now - 20 * Stopwatch.Frequency, 1000) }),
                    Workers = Array.AsReadOnly(new[]
                    {
                        new WorkerMetrics(0, DateTimeOffset.UtcNow, false, 29, 1, members, 0, 0, 0, null),
                        new WorkerMetrics(1, DateTimeOffset.UtcNow, true, null, 0, 0, 0, 0, 0, null)
                    })
                };
            Volatile.Write(ref latest, next);
            return next;
        }
    }

    [Fact]
    public async Task StalledWorkerIsVisibleAndHealthyWorkerKeepsPublishing()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var resume = new ManualResetEventSlim();
        var token = timeout.Token;
        Server.Start(2, IPAddress.Loopback, 0, 0, 2);
        try
        {
            await WaitUntil(snapshot => snapshot.Workers.All(worker => !worker.Stale));
            Server.Rooms.Workers[0].Actions.EnqueueAction(() => resume.Wait(token));
            var partial = await WaitUntil(snapshot => snapshot.Workers[0].Stale && !snapshot.Workers[1].Stale);
            Assert.Null(partial.Workers[0].TickRate);
            Assert.Equal(partial.Workers[1].TickRate, partial.TickRate);
            resume.Set();
            await WaitUntil(snapshot => snapshot.SampleId > partial.SampleId && snapshot.Workers.All(worker => !worker.Stale));
        }
        finally
        {
            resume.Set();
            Server.Shutdown();
        }

        async Task<ServerMetricsSnapshot> WaitUntil(Func<ServerMetricsSnapshot, bool> condition)
        {
            while (true)
            {
                if (Server.LatestMetrics is { } snapshot && condition(snapshot)) return snapshot;
                await Task.Delay(15, token);
            }
        }
    }

    [Fact]
    public async Task BindFailureIsRecoverableAndDisposeReleasesListener()
    {
        var time=Stopwatch.GetTimestamp();
        Task<MonitoringDashboard?> Start(int port) => MonitoringDashboard.StartAsync(port,time,8,()=>null);
        int port;
        using (var listener=new TcpListener(IPAddress.Loopback,0))
        {
            listener.Start();
            port=((IPEndPoint)listener.LocalEndpoint).Port;
            Assert.Null(await Start(port));
        }
        await using (var web=Assert.IsType<MonitoringDashboard>(await Start(port)))
            Assert.Equal(port,new Uri(web.Address).Port);
        using var again = new TcpListener(IPAddress.Loopback,port);
        again.Start();
    }
}

