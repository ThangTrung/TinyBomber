using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using GameShared;

namespace GameServer
{
    class Server
    {
        public static int MaxConnections { get; private set; }
        public static int Port { get; private set; }
        internal static volatile Dictionary<int, Client> clients = new();
        private static volatile Client[] slotTable = Array.Empty<Client>();

        private const int UdpSocketBufferSize = 4 * 1024 * 1024;
        private const int UdpSendWorkerCount = 8; // Power of 2 for bitmask sharding
        private const int UdpSendShardCapacity = 8_192;
        private static readonly long ConnectionScanInterval = Stopwatch.Frequency / 4; // 4 Hz (250 ms)
        private readonly record struct UdpSendItem(byte[] Data, IPEndPoint EndPoint, SocketAddress? Address);

        private static readonly int finalPositionIdleMs =
            int.TryParse(Environment.GetEnvironmentVariable("TINYBOMBER_FINAL_POSITION_IDLE_MS"), out int delay) &&
            delay is >= 50 and <= 5000 ? delay : GameLogic.DefaultFinalPositionIdleMs;
        internal static RoomCoordinator Rooms { get; private set; } = new(1, finalPositionIdleMs);

        private static TcpListener tcpListener = null!;
        private static UdpClient udpSocket = null!;
        private static Channel<UdpSendItem>[]? udpSendChannels;
        private static Thread[]? udpSendThreads;
        private static CancellationTokenSource? udpCts;
        private static Task? udpReceiveTask;
        private static IDisposable? timerPeriodScope;
        private static Thread updateThread = null!;
        private static volatile bool isRunning = false;
        internal static bool IsRunning => isRunning;
        private static volatile bool stopping;
        internal static (bool Current, bool Stopping) WriteContext(int id, Client.TCP connection)
        {
            lock (slotLock) return (clients.TryGetValue(id, out var slot) && slot.tcp == connection, stopping);
        }

        private static readonly object slotLock = new object();
        private static volatile ServerMetricsSnapshot? latest;
        private static bool metricsErrorReported;
        private static bool collectMetrics;
        private static long lastCapacityWarning, lastUdpSendWarning, lastUdpReceiveWarning, lastTcpAcceptWarning, lastOverloadWarning;
        private static long sampleId;
        private static ProcessMetricsSampler? processMetrics;
        private static volatile MetricsExporter? exporter;
        internal static bool BenchmarkMetricsEnabled => exporter != null;
        internal static ServerMetricsSnapshot? LatestMetrics => latest;
        // One collector for the server process, including late socket completions.
        internal static NetworkMetrics Network { get; } = new();

        public static void Start(int maxConnections, int port, int workers, bool monitoring, bool metricsCsv) =>
            Start(maxConnections, IPAddress.Any, port, Constants.UDP_PORT, workers, monitoring, metricsCsv);

        internal static (int TcpPort, int UdpPort) Start(int maxConnections, IPAddress address, int tcpPort, int udpPort, int workers = 4,
            bool monitoring = true, bool metricsCsv = false)
        {
            Console.WriteLine("Dang khoi dong may chu Tiny Bomber...");
            if (isRunning) throw new InvalidOperationException("Server already running.");
            if (workers is not (1 or 2 or 4 or 8)) throw new ArgumentOutOfRangeException(nameof(workers));
            MaxConnections = maxConnections;
            stopping = false;
            latest = null;
            metricsErrorReported = false;
            lastCapacityWarning = 0;
            collectMetrics = monitoring || metricsCsv;
            sampleId = 0;
            Rooms = new RoomCoordinator(workers, finalPositionIdleMs);
            // Publish the fully populated slot table in one step; late callbacks may still hold the old table.
            var slots = new Client[maxConnections + 1];
            var map = new Dictionary<int, Client>(maxConnections);
            for (int id = 1; id <= maxConnections; id++)
            {
                var client = new Client(id);
                slots[id] = client;
                map[id] = client;
            }
            slotTable = slots;
            clients = map;

            tcpListener = new TcpListener(address, tcpPort);
            tcpListener.Start();
            Port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
            Console.WriteLine($"[THANH CONG] May chu da mo tren cong {Port}.");

            try
            {
                udpSocket = new UdpClient(new IPEndPoint(address, udpPort));
                udpSocket.DontFragment = true;
                udpSocket.Client.ReceiveBufferSize = UdpSocketBufferSize;
                udpSocket.Client.SendBufferSize = UdpSocketBufferSize;
                if (OperatingSystem.IsWindows())
                {
                    const int SioUdpConnReset = -1744830452;
                    udpSocket.Client.IOControl((IOControlCode)SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
                }
            }
            catch (Exception ex)
            {
                tcpListener.Stop();
                slotTable = Array.Empty<Client>();
                Console.WriteLine($"[ERROR] Khong the tao UDP socket: {ex.Message}");
                throw;
            }

            int boundUdpPort = ((IPEndPoint)udpSocket.Client.LocalEndPoint!).Port;
            Console.WriteLine($"[THANH CONG] UDP socket da mo tren cong {boundUdpPort}.");
            timerPeriodScope = TickPacer.EnableHighResolutionTimer();
            StartUdpSender(udpSocket);
            StartUpdateLoop(metricsCsv);
            tcpListener.BeginAcceptTcpClient(TCPConnectCallback, tcpListener);
            udpCts = new CancellationTokenSource();
            var receiver = udpSocket;
            var receiveToken = udpCts.Token;
            udpReceiveTask = Task.Run(() => RunUdpReceiveLoopAsync(receiver, receiveToken));
            return (Port, boundUdpPort);
        }

        private static void StartUdpSender(UdpClient sender)
        {
            var channels = new Channel<UdpSendItem>[UdpSendWorkerCount];
            var threads = new Thread[UdpSendWorkerCount];
            var counters = Network;
            var options = new BoundedChannelOptions(UdpSendShardCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            };
            for (int i = 0; i < UdpSendWorkerCount; i++)
            {
                var channel = Channel.CreateBounded<UdpSendItem>(options);
                channels[i] = channel;
                var thread = new Thread(() => RunUdpSendLoop(sender, channel, counters))
                {
                    Name = $"UdpSender-{i}",
                    IsBackground = true
                };
                thread.Start();
                threads[i] = thread;
            }
            udpSendChannels = channels;
            udpSendThreads = threads;
        }

        private static void RunUdpSendLoop(UdpClient sender, Channel<UdpSendItem> channel, NetworkMetrics counters)
        {
            var socket = sender.Client;
            var reader = channel.Reader;
            try
            {
                while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                {
                    while (reader.TryRead(out var item))
                    {
                        SendUdpPacket(socket, counters, item);
                    }
                }
            }
            catch (Exception) when (stopping || !isRunning || !ReferenceEquals(sender, udpSocket))
            {
                // Expected when channel completes or socket closes during shutdown.
            }
        }

        private static void SendUdpPacket(Socket socket, NetworkMetrics counters, UdpSendItem item)
        {
            try
            {
                int sent = item.Address != null
                    ? socket.SendTo(item.Data.AsSpan(), SocketFlags.None, item.Address)
                    : socket.SendTo(item.Data, 0, item.Data.Length, SocketFlags.None, item.EndPoint);
                counters.RecordUdpSend(sent);
                EventMetrics.Record(ServerEvent.UdpDatagramSent);
            }
            catch (Exception ex)
            {
                counters.RecordUdpSendError();
                if (ShouldLog(ref lastUdpSendWarning))
                    Console.Error.WriteLine($"[ERROR] Loi gui UDP toi {item.EndPoint}: {ex.Message}");
            }
        }

        private static async Task RunUdpReceiveLoopAsync(UdpClient receiver, CancellationToken token)
        {
            var socket = receiver.Client;
            var buffer = new byte[Constants.DATA_BUFFER_SIZE];
            EndPoint anyEndPoint = new IPEndPoint(IPAddress.Any, 0);
            while (isRunning && !stopping && ReferenceEquals(receiver, udpSocket))
            {
                try
                {
                    var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, anyEndPoint, token).ConfigureAwait(false);
                    if (!ReferenceEquals(receiver, udpSocket) || stopping) break;
                    int length = result.ReceivedBytes;
                    EventMetrics.Record(ServerEvent.UdpDatagramReceived);
                    Network.RecordUdpReceive(length);
                    byte[] datagram = new byte[length];
                    Buffer.BlockCopy(buffer, 0, datagram, 0, length);
                    HandleUdpDatagram(datagram, (IPEndPoint)result.RemoteEndPoint, receiver);
                }
                catch (OperationCanceledException) when (!isRunning || stopping || !ReferenceEquals(receiver, udpSocket))
                {
                    break;
                }
                catch (ObjectDisposedException) when (!isRunning || stopping || !ReferenceEquals(receiver, udpSocket))
                {
                    break;
                }
                catch (SocketException ex)
                {
                    if (!isRunning || stopping || !ReferenceEquals(receiver, udpSocket)) break;
                    if (ShouldLog(ref lastUdpReceiveWarning))
                        Console.Error.WriteLine($"[UDP Receive Warning] {ex.Message}");
                }
                catch (Exception ex)
                {
                    if (!isRunning || stopping || !ReferenceEquals(receiver, udpSocket)) break;
                    if (ShouldLog(ref lastUdpReceiveWarning))
                        Console.Error.WriteLine($"[UDP Receive Warning] {ex.Message}");
                }
            }
        }

        private static void HandleUdpDatagram(byte[] data, IPEndPoint endpoint, UdpClient receiver)
        {
            if (data.Length <= sizeof(int)) { EventMetrics.Record(ServerEvent.UdpMalformed); return; }
            int slotId = BinaryPrimitives.ReadInt32LittleEndian(data);
            if (slotId < 1 || slotId > MaxConnections) return;
            if (!ReferenceEquals(receiver, udpSocket) || (isRunning && stopping)) return;

            var table = slotTable;
            Client? slot = (uint)slotId < (uint)table.Length ? table[slotId] : null;
            if (slot == null && !isRunning) clients.TryGetValue(slotId, out slot);
            if (slot == null) return;

            Client.TCP connection = slot.tcp;
            if (connection.socket == null || connection.Closing) return;
            Client.UDP udp = slot.udp;
            var membership = connection.Membership;

            try
            {
                using Packet packet = ProtocolV2.OpenClientDatagram(data, out _);
                if (packet.UnreadLength() < sizeof(int)) return;
                switch ((ClientPackets)packet.ReadInt(false))
                {
                    case ClientPackets.udpRegistration:
                        byte[] token = ProtocolV2.ReadUdpRegistration(packet);
                        if (udp.endPoint is IPEndPoint bound && !endpoint.Equals(bound)) return;
                        if (!ServerHandle.HasToken(connection, token) || Interlocked.Exchange(ref connection.RegistrationPending, 1) != 0) return;
                        if (!Rooms.Control.TryEnqueueControl(() =>
                        {
                            try
                            {
                                if (!connection.Closing && ServerHandle.RegisterUdp(slot, connection, udp, endpoint, token))
                                    ServerSend.UdpProbe(slot);
                            }
                            finally { Volatile.Write(ref connection.RegistrationPending, 0); }
                        }))
                        {
                            Volatile.Write(ref connection.RegistrationPending, 0);
                        }
                        break;
                    case ClientPackets.udpPlayerMovementV4:
                        var orderedMove = ProtocolV4.ReadUdpPlayerMovement(packet);
                        EventMetrics.Record(ServerEvent.MoveUdp);
                        if (!AuthorizeUdpEndpoint(slot, connection, udp, endpoint, orderedMove.Token)) return;
                        connection.EnqueueGameplay(slot, membership, current => ServerHandle.UdpMovement(current, connection, udp,
                            endpoint, orderedMove.Token, orderedMove.RoomId, orderedMove.RoundId,
                            orderedMove.X, orderedMove.Y, moveSeq: orderedMove.MoveSeq), udp: true);
                        break;
                    case ClientPackets.udpHealthProbe:
                        var probe = ProtocolV3.ReadUdpHealthProbe(packet);
                        if (!AuthorizeUdpEndpoint(slot, connection, udp, endpoint, probe.Token) ||
                            Interlocked.Exchange(ref connection.ProbePending, 1) != 0) return;
                        if (!Rooms.Control.TryEnqueueControl(() =>
                        {
                            try
                            {
                                if (!connection.Closing)
                                    ServerHandle.UdpHealthProbe(slot, connection, udp, endpoint, probe.Token, probe.Sequence);
                            }
                            finally { Volatile.Write(ref connection.ProbePending, 0); }
                        }))
                        {
                            Volatile.Write(ref connection.ProbePending, 0);
                        }
                        break;
                }
            }
            catch (InvalidDataException)
            {
                EventMetrics.Record(ServerEvent.UdpMalformed);
            }
        }

        internal static bool AuthorizeUdpEndpoint(Client slot, Client.TCP connection, Client.UDP udp, IPEndPoint endpoint, byte[] token)
        {
            if (!ServerHandle.HasToken(connection, token)) return false;
            var bound = udp.endPoint;
            if (bound == null) return false;
            if (endpoint.Equals(bound)) return true;
            if (!slot.UdpConfirmed) return false;
            udp.Rebind(endpoint);
            return true;
        }

        public static void SendUDPData(IPEndPoint _clientEndPoint, Packet _packet) =>
            SendUDPData(_clientEndPoint, null, _packet);

        internal static void SendUDPData(IPEndPoint _clientEndPoint, SocketAddress? _socketAddress, Packet _packet)
        {
            var sender = udpSocket;
            var counters = Network;
            if (_clientEndPoint == null || sender == null) return;

            byte[] data = _packet.ToArray();
            var item = new UdpSendItem(data, _clientEndPoint, _socketAddress);
            var channels = udpSendChannels;
            if (channels != null && isRunning && !stopping)
            {
                // Shard by recipient port so each client receives UDP datagrams in strict FIFO order without cross-core cursor contention.
                int shard = _clientEndPoint.Port & (UdpSendWorkerCount - 1);
                if (!channels[shard].Writer.TryWrite(item)) counters.RecordUdpSendError();
                return;
            }

            // Direct send fallback for unit tests that inject udpSocket without starting Server.Start.
            Socket? socket;
            try { socket = sender.Client; }
            catch (ObjectDisposedException)
            {
                counters.RecordUdpSendError();
                return;
            }
            if (socket == null) { counters.RecordUdpSendError(); return; }
            SendUdpPacket(socket, counters, item);
        }

        private static void StartUpdateLoop(bool metricsCsv)
        {
            if (isRunning)
            {
                Console.WriteLine("[WARNING] Update loop da chay roi!");
                return;
            }

            foreach (var worker in Rooms.Workers) worker.Start();
            if (collectMetrics)
            {
                processMetrics = new ProcessMetricsSampler(benchmark: metricsCsv);
                processMetrics.Start();
            }
            exporter = metricsCsv ? new MetricsExporter(Path.Combine(AppContext.BaseDirectory, "metrics")) : null;
            isRunning = true;
            updateThread = new Thread(UpdateLoop)
            {
                Name = "SessionCoordinator",
                IsBackground = true
            };
            updateThread.Start();
            Console.WriteLine($"[INFO] Session coordinator started with {Rooms.Workers.Length} gameplay worker(s) (30 Hz)");
        }

        private static void UpdateLoop()
        {
            var dueConnections = new List<(int Id, Client.TCP Connection)>();
            long deadline = Stopwatch.GetTimestamp() + TickPacer.Period;
            long nextConnectionScan = Stopwatch.GetTimestamp();
            long window = 0;
            long requestedAt = Stopwatch.GetTimestamp();
            bool awaitingSnapshots = false;
            bool shutdownRequested = false;
            while (true)
            {
                long now = Stopwatch.GetTimestamp();
                if (stopping)
                {
                    if (!shutdownRequested)
                    {
                        shutdownRequested = true;
                        foreach (var slot in clients.Values)
                            if (slot.tcp.socket != null) Disconnect(slot.id, slot.tcp);
                    }
                }
                else if (now >= nextConnectionScan)
                {
                    UpdateConnections(now, dueConnections);
                    nextConnectionScan = now + ConnectionScanInterval;
                }

                var batch = Rooms.Control.DrainActions();
                if (shutdownRequested && clients.Values.All(s => s.tcp.socket == null)) return;
                // Workers keep ticking independently. Publish available samples even if an owner stalls.
                var age = Stopwatch.GetElapsedTime(requestedAt, now);
                if (awaitingSnapshots && (Rooms.Workers.All(w => w.PublishedWindow == window) ||
                    age >= TimeSpan.FromMilliseconds(200)))
                {
                    CaptureMetrics(window);
                    awaitingSnapshots = false;
                }
                if (collectMetrics && age >= TimeSpan.FromSeconds(1))
                {
                    requestedAt = now;
                    awaitingSnapshots = true;
                    window++;
                    foreach (var worker in Rooms.Workers) worker.RequestSnapshot(window);
                }
                TickPacer.WaitUntil(deadline, batch);
                deadline = TickPacer.Next(deadline, Stopwatch.GetTimestamp());
            }
        }

        private static void UpdateConnections(long now, List<(int Id, Client.TCP Connection)> due)
        {
            lock (slotLock)
            {
                foreach (var slot in clients.Values)
                {
                    Client.TCP connection = slot.tcp;
                    if (connection.socket != null && (slot.IsReady
                        ? connection.HeartbeatIsDue(now)
                        : connection.HandshakeHasExpired(now)))
                        due.Add((slot.id, connection));
                }
            }

            foreach (var (id, connection) in due)
                UpdateConnection(id, connection, Stopwatch.GetTimestamp());
            due.Clear();
        }

        internal static void UpdateConnection(int id, Client.TCP connection, long now)
        {
            Client slot = clients[id];
            if (slot.tcp != connection || connection.Retiring || connection.socket == null) return;
            if (!slot.IsReady)
            {
                ExpireHandshake(id, connection, now);
                return;
            }

            if (connection.HeartbeatHasExpired(now)) Disconnect(id, connection);
            else connection.SendHeartbeatIfDue(now);
        }

        // Runs on the update thread. Ignore a timeout for a TCP wrapper that has already been removed.
        internal static void ExpireHandshake(int id, Client.TCP connection, long now)
        {
            Client slot = clients[id];
            if (slot.tcp == connection && connection.socket != null && !slot.IsReady && connection.HandshakeHasExpired(now))
                Disconnect(id, connection);
        }

        private static void CaptureMetrics(long window)
        {
            try
            {
                long captureStarted = Stopwatch.GetTimestamp();
                var workers = Rooms.Workers.Select(worker => (worker.Id, Sample: worker.Latest)).ToArray();
                var current = workers.Where(w => w.Sample?.SampleId == window)
                    .ToDictionary(w => w.Id, w => w.Sample!);
                int connected = 0, ready = 0;
                var routes = new Dictionary<int, RoomMembership>();
                var rtts = new List<HeartbeatRtt>();
                var transport = new TransportSample(0, 0, 0, 0, 0);
                lock (slotLock)
                {
                    foreach (var slot in clients.Values)
                    {
                        var connection = slot.tcp;
                        if (connection.socket == null) continue;
                        connected++;
                        if (slot.IsReady) ready++;
                        if (connection.Membership is { } route) routes.Add(slot.id, route);
                        if (!connection.Closing && connection.LatestRtt is { } rtt)
                            rtts.Add(rtt);
                        if (exporter == null) continue;
                        var tcp = connection.ReadTransport();
                        transport = new TransportSample(transport.Pending + tcp.Pending, Math.Max(transport.HighWater, tcp.HighWater),
                            transport.InFlight + tcp.InFlight, transport.HeartbeatSamples + tcp.HeartbeatSamples,
                            transport.HeartbeatTotalMs + tcp.HeartbeatTotalMs);
                    }
                }
                if (exporter != null && rtts.Count > 0)
                {
                    var sortedRtt = new double[rtts.Count];
                    for (int i = 0; i < rtts.Count; i++) sortedRtt[i] = rtts[i].Milliseconds;
                    Array.Sort(sortedRtt);
                    transport = transport with
                    {
                        HeartbeatP95Ms = TickWindow.Quantile(sortedRtt, 0.95),
                        HeartbeatP99Ms = TickWindow.Quantile(sortedRtt, 0.99)
                    };
                }
                var roomsByWorker = current.ToDictionary(pair => pair.Key, pair =>
                    pair.Value.Rooms.Select(room => room.CountMembers(routes)).Where(room => room.Members > 0).ToArray());
                var slowest = current.Values.Where(sample => sample.TickRate.HasValue).MinBy(sample => sample.TickRate)
                    ?? new ServerMetrics(captureStarted).Publish(captureStarted, DateTimeOffset.UtcNow, 0, 0,
                        Array.Empty<RoomMetrics>(), 0, captureStarted, null, workerWindow: window);
                var process = processMetrics?.Latest;
                var snapshot = slowest with
                {
                    TimestampUtc = DateTimeOffset.UtcNow, PublishedAt = Stopwatch.GetTimestamp(), SampleId = ++sampleId,
                    ConnectedClients = connected, ReadyClients = ready,
                    Rooms = Array.AsReadOnly(roomsByWorker.Values.SelectMany(rooms => rooms).ToArray()),
                    WaitingActions = Rooms.Control.GetWaitingActionCount() + Rooms.Workers.Sum(w => w.Actions.GetWaitingActionCount()),
                    LargestActionBatch = current.Values.Select(s => s.LargestActionBatch).DefaultIfEmpty().Max(),
                    SuccessfulActions = current.Values.Sum(s => s.SuccessfulActions), FailedActions = current.Values.Sum(s => s.FailedActions),
                    Network = Network.Capture(captureStarted), Events = exporter == null ? null : EventMetrics.Capture(),
                    Process = process, Transport = exporter == null ? null : transport,
                    ProcessSampleAgeMs = process == null ? null : Stopwatch.GetElapsedTime(process.Timestamp).TotalMilliseconds,
                    RecentRtt = rtts.AsReadOnly(),
                    Workers = Array.AsReadOnly(workers.Select(w =>
                    {
                        current.TryGetValue(w.Id, out var sample);
                        roomsByWorker.TryGetValue(w.Id, out var rooms);
                        return new WorkerMetrics(w.Id, w.Sample?.TimestampUtc, sample?.TickRate == null, sample?.TickRate,
                            rooms?.Length ?? 0, rooms?.Sum(room => room.Members) ?? 0, sample?.WaitingActions ?? 0,
                            w.Sample?.GameplayPeak ?? 0, w.Sample?.GameplayRejected ?? 0, sample?.Timing,
                            sample?.GameplayWorkMs.P95, sample?.GameplayWorkMs.P99);
                    }).ToArray()),
                    SnapshotCaptureMs = Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds
                };
                latest = snapshot;
                metricsErrorReported = false;
                exporter?.TryEnqueue(snapshot);
            }
            catch (Exception ex)
            {
                if (!metricsErrorReported) Console.Error.WriteLine($"[METRICS] Capture: {ex.Message}");
                metricsErrorReported = true;
            }
        }

        public static void Shutdown()
        {
            Console.WriteLine("[INFO] Dang tat may chu...");
            lock (slotLock) stopping = true;
            tcpListener?.Stop();
            if (updateThread != null && !updateThread.Join(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Session coordinator did not finish room cleanup.");
            foreach (var worker in Rooms.Workers) worker.Stop();
            isRunning = false;
            if (udpSendChannels != null)
            {
                foreach (var channel in udpSendChannels) channel.Writer.TryComplete();
            }
            udpCts?.Cancel();
            udpSocket?.Close();
            if (udpSendThreads != null)
            {
                foreach (var thread in udpSendThreads) thread.Join(TimeSpan.FromSeconds(2));
            }
            try { udpReceiveTask?.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
            udpSendChannels = null;
            udpSendThreads = null;
            udpReceiveTask = null;
            udpCts?.Dispose();
            udpCts = null;
            slotTable = Array.Empty<Client>();
            timerPeriodScope?.Dispose();
            timerPeriodScope = null;
            processMetrics?.Dispose();
            processMetrics = null;
            if (exporter != null)
            {
                var result = exporter.StopAsync().GetAwaiter().GetResult();
                exporter = null;
                try { Console.Error.WriteLine(MetricsExporter.FormatStopResult(result)); }
                catch (Exception) { /* The shutdown result remains available to the host/debugger. */ }
            }
            Console.WriteLine("[INFO] May chu da tat.");
        }

        private static void TCPConnectCallback(IAsyncResult _result)
        {
            var listener = (TcpListener)_result.AsyncState!;
            TcpClient? _client = null;
            try
            {
                _client = listener.EndAcceptTcpClient(_result);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (!isRunning || stopping || !ReferenceEquals(listener, tcpListener)) return;
                if (ShouldLog(ref lastTcpAcceptWarning))
                    Console.Error.WriteLine($"[TCP Accept Warning] {ex.Message}");
            }

            if (isRunning && !stopping && ReferenceEquals(listener, tcpListener))
            {
                try
                {
                    listener.BeginAcceptTcpClient(TCPConnectCallback, listener);
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    if (isRunning && !stopping && ReferenceEquals(listener, tcpListener) &&
                        ShouldLog(ref lastTcpAcceptWarning))
                        Console.Error.WriteLine($"[TCP Accept Rearm Error] {ex.Message}");
                    _client?.Close();
                    return;
                }
            }

            if (_client == null) return;
            if (!ReferenceEquals(listener, tcpListener) || stopping) { _client.Close(); return; }

            Client.TCP? connection = null;
            int slotId = 0;
            lock (slotLock)
            {
                for (int i = 1; !stopping && _result.AsyncState == tcpListener && i <= MaxConnections; i++)
                {
                    if (clients[i].tcp.socket == null)
                    {
                        connection = clients[i].tcp;
                        connection.Attach(_client);
                        slotId = i;
                        break;
                    }
                }
            }
            if (connection == null)
            {
                if (!stopping && ShouldLog(ref lastCapacityWarning))
                    Console.Error.WriteLine($"[WARNING] Đã đạt giới hạn {MaxConnections} kết nối.");
                _client.Close();
                return;
            }

            try { connection.StartReceiving(); }
            catch (Exception ex)
            {
                if (stopping) return;
                Console.WriteLine($"TCP setup failed for slot {slotId}: {ex.Message}");
                QueueDisconnect(slotId, connection);
            }
        }

        internal static bool ShouldLog(ref long last)
        {
            long now = Stopwatch.GetTimestamp();
            long previous = Volatile.Read(ref last);
            return (previous == 0 || Stopwatch.GetElapsedTime(previous, now) >= TimeSpan.FromSeconds(5)) &&
                Interlocked.CompareExchange(ref last, now, previous) == previous;
        }

        internal static Task RequestRoomChange(int id, Client.TCP connection, RoomOperation operation, int roomId)
            => AdmitControl(id, connection, slot => Rooms.ChangeRoom(slot, connection, operation, roomId));

        internal static Task AdmitControl(int id, Client.TCP connection, Func<Client, Task> enqueue)
        {
            lock (slotLock)
            {
                if ((stopping && isRunning) || connection.Closing ||
                    !clients.TryGetValue(id, out var slot) || slot.tcp != connection)
                    return Task.CompletedTask;
                return enqueue(slot);
            }
        }

        internal static void QueueDisconnect(int id, Client.TCP connection, string? reason = null)
        {
            if (!connection.RequestDisconnectOnce()) return;
            Rooms.Control.EnqueueSystemAction(() =>
            {
                if (reason != null && (BenchmarkMetricsEnabled || ShouldLog(ref lastOverloadWarning)))
                    Console.Error.WriteLine($"[OVERLOAD] slot={id} reason={reason}");
                Disconnect(id, connection);
            });
        }

        internal static void Disconnect(int id, Client.TCP connection)
        {
            if (!clients.TryGetValue(id, out var slot)) return;
            Rooms.Disconnect(slot, connection, () =>
            {
                connection.Close();
                lock (slotLock)
                {
                    slot.Username = null;
                    slot.UdpConfirmed = false;
                    slot.udp = new Client.UDP();
                    slot.tcp = new Client.TCP(id);
                }
            });
        }

    }
}
