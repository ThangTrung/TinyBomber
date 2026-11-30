using GameShared;
using System;
using System.Globalization;

namespace GameServer
{
    class Program
    {
        private const int DefaultMaxConnections = 8;
        // 2,048 live slots budget roughly 40 MiB for 4 KiB read buffers and 16 KiB TCP frames.
        // Socket buffers, pending writes, and other allocations are additional.
        private const int MaxConnectionSlots = 2048;

        internal static bool TryParseMaxConnections(string[] args, out int maxConnections) =>
            TryParseOptions(args, out maxConnections, out _);

        internal static bool TryParseOptions(string[] args, out int maxConnections, out int? dashboardPort)
        {
            return TryParseOptions(args, out maxConnections, out dashboardPort, out _);
        }

        internal static bool TryParseOptions(string[] args, out int maxConnections, out int? dashboardPort, out int workers) => TryParseOptions(args, out maxConnections, out dashboardPort, out workers, out _);

        internal static bool TryParseOptions(string[] args, out int maxConnections, out int? dashboardPort,
            out int workers, out bool metricsCsv)
        {
            metricsCsv = false;
            workers = 4;
            bool hasWorkers = false;
            maxConnections = DefaultMaxConnections;
            dashboardPort = null;
            bool hasLimit = false;
            for (int i = 0; i < args.Length; i++)
            {
                string option = args[i];
                if (option == "--metrics-csv" && !metricsCsv) { metricsCsv = true; continue; }
                if (i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int value)) return false;
                switch (option)
                {
                    case "--max-connections" when !hasLimit && value is >= 1 and <= MaxConnectionSlots:
                        maxConnections = value;
                        hasLimit = true;
                        break;
                    case "--workers" when !hasWorkers && value is 1 or 2 or 4 or 8:
                        workers = value;
                        hasWorkers = true;
                        break;
                    case "--dashboard-port" when dashboardPort == null && value is >= 1 and <= 65535:
                        dashboardPort = value;
                        break;
                    default: return false;
                }
            }
            return true;
        }

        static async Task<int> Main(string[] args)
        {
            if (!TryParseOptions(args, out int maxConnections, out int? dashboardPort, out int workers, out bool metricsCsv))
            {
                Console.Error.WriteLine(
                    $"Cách dùng: GameServer [--max-connections <số nguyên từ 1 đến {MaxConnectionSlots}>] [--dashboard-port <1–65535>] [--workers <1|2|4|8>] [--metrics-csv]. " +
                    $"Mặc định: {DefaultMaxConnections}.");
                return 2;
            }

            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.Title = "Tiny Bomber Server";
            Console.WriteLine($"[INFO] MaxConnections = {maxConnections}");
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            Server.Start(maxConnections, Constants.PORT, workers, dashboardPort.HasValue || metricsCsv, metricsCsv);
            Monitoring.MonitoringDashboard? dashboard = null;
            try
            {
                if (dashboardPort is int port)
                {
                    try
                    {
                        dashboard = await Monitoring.MonitoringDashboard.StartAsync(port, started,
                            maxConnections, () => Server.LatestMetrics);
                        if (dashboard != null) Console.WriteLine($"[MONITOR] {dashboard.Address}");
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine($"[MONITOR] Startup failed ({error.GetType().Name}). GameServer continues.");
                    }
                }
                Console.WriteLine("\nNhan phim bat ky de tat may chu...\n");
                Console.ReadKey();
            }
            finally
            {
                try
                {
                    if (dashboard != null) await dashboard.DisposeAsync();
                }
                catch (Exception error) { Console.Error.WriteLine($"[MONITOR] Shutdown: {error.Message}"); }
                finally { Server.Shutdown(); }
            }

            Console.WriteLine("Bye!");
            return 0;
        }
    }
}
