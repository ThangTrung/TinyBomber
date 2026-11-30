using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace GameServer.Monitoring;

internal sealed class MonitoringDashboard : IAsyncDisposable
{
    private readonly WebApplication host;
    private MonitoringDashboard(WebApplication app) => host = app;
    internal string Address => host.Urls.Single();

    internal static async Task<MonitoringDashboard?> StartAsync(int port, long serverStarted,
        int maxConnections, Func<ServerMetricsSnapshot?> latest)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
        builder.Services.AddRouting();
        var app = builder.Build();
        try
        {
            var runId = Guid.NewGuid().ToString("N");
            MapAsset("/", "index.html", "text/html; charset=utf-8");
            MapAsset("/monitor.css", "monitor.css", "text/css; charset=utf-8");
            MapAsset("/monitor.js", "monitor.js", "text/javascript; charset=utf-8");
            app.MapGet("/api/monitor", (HttpContext context) =>
            {
                var sample = latest();
                long now = Stopwatch.GetTimestamp();
                bool stale = sample != null && Stopwatch.GetElapsedTime(sample.PublishedAt, now) >= TimeSpan.FromSeconds(3);
                context.Response.Headers.CacheControl = "no-store";
                return Results.Json(new
                {
                    runId, maxConnections, uptimeSeconds = Stopwatch.GetElapsedTime(serverStarted, now).TotalSeconds,
                    state = sample == null ? "starting" : stale ? "stale" :
                        sample.Workers.Any(worker => worker.Stale) ? "partial" : "running",
                    sampleUtc = sample?.TimestampUtc,
                    metrics = sample == null || stale ? null : Project(sample, now),
                    workers = sample?.Workers.Select(worker => new
                    {
                        worker.Id, rooms = stale || worker.Stale ? (int?)null : worker.Rooms,
                        members = stale || worker.Stale ? (int?)null : worker.Members,
                        tickRate = stale || worker.Stale ? null : worker.TickRate,
                        state = stale || worker.Stale ? "stale" : "running"
                    }),
                    rooms = stale ? null : sample?.Rooms.Select(room => new
                    {
                        room.Id, phase = room.Phase.ToString(), room.Members, room.AlivePlayers
                    })
                });
            });
            await app.StartAsync();
            return new MonitoringDashboard(app);
        }
        catch (Exception e) when (e is IOException or SocketException)
        {
            await app.DisposeAsync();
            Console.Error.WriteLine($"[MONITOR] Loopback port {port} unavailable ({e.GetType().Name}). GameServer continues.");
            return null;
        }
        catch { await app.DisposeAsync(); throw; }

        void MapAsset(string route, string name, string contentType)
        {
            using var input = typeof(MonitoringDashboard).Assembly.GetManifestResourceStream("TinyBomber.Monitor." + name)
                ?? throw new InvalidOperationException($"Missing embedded monitor asset {name}.");
            using var memory = new MemoryStream();
            input.CopyTo(memory);
            var bytes = memory.ToArray();
            app.MapGet(route, () => Results.Bytes(bytes, contentType));
        }
    }

    private static object Project(ServerMetricsSnapshot s, long now)
    {
        bool hasWorkers = s.Workers.Any(w => !w.Stale);
        var process = s.Process is { } p && Stopwatch.GetElapsedTime(p.Timestamp, now) < TimeSpan.FromSeconds(3) ? p : null;
        return new
        {
            s.ConnectedClients,
            roomCount = hasWorkers ? s.RoomCount : (int?)null,
            playingRooms = hasWorkers ? s.PlayingRooms : (int?)null,
            activePlayers = hasWorkers ? s.ActivePlayers : (int?)null,
            alivePlayers = hasWorkers ? s.AlivePlayers : (int?)null,
            s.TickRate,
            pingMs = s.RecentRtt.Where(rtt => Stopwatch.GetElapsedTime(rtt.Timestamp, now) < TimeSpan.FromSeconds(15))
                .Select(rtt => (double?)rtt.Milliseconds).Average(),
            cpuPercent = process?.CpuPercent,
            workingSetBytes = process?.WorkingSetBytes,
            receiveBytesPerSecond = s.Network?.Rates.TcpReceivedBytesPerSecond + s.Network?.Rates.UdpReceivedBytesPerSecond,
            sendBytesPerSecond = s.Network?.Rates.TcpCompletedWriteBytesPerSecond + s.Network?.Rates.UdpCompletedSendBytesPerSecond
        };
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await host.StopAsync(timeout.Token); }
        finally { await host.DisposeAsync(); }
    }
}

