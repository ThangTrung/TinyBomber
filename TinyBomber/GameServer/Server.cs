using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using GameShared;

namespace GameServer
{
    class Server
    {
        public static int MaxConnections { get; private set; }
        public static int Port { get; private set; }
        internal static volatile Dictionary<int, Client> clients = new();

        private static readonly int finalPositionIdleMs =
            int.TryParse(Environment.GetEnvironmentVariable("TINYBOMBER_FINAL_POSITION_IDLE_MS"), out int delay) &&
            delay is >= 50 and <= 5000 ? delay : GameLogic.DefaultFinalPositionIdleMs;
        internal static RoomCoordinator Rooms { get; private set; } = new(1, finalPositionIdleMs);

        private static TcpListener tcpListener = null!;
        private static UdpClient udpSocket = null!;
        private static Thread updateThread = null!;
        private static volatile bool isRunning = false;
        private static volatile bool stopping;
        internal static (bool Current, bool Stopping) WriteContext(int id, Client.TCP connection)
        {
            lock (slotLock) return (clients.TryGetValue(id, out var slot) && slot.tcp == connection, stopping);
        }

        private static readonly object slotLock = new object();
        private static volatile ServerMetricsSnapshot? latest;
        private static bool metricsErrorReported;
        private static bool collectMetrics;
        private static long lastCapacityWarning, lastUdpSendWarning, lastUdpReceiveWarning, lastOverloadWarning;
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
            clients = Enumerable.Range(1, maxConnections).ToDictionary(id => id, id => new Client(id));

            tcpListener = new TcpListener(address, tcpPort);
            tcpListener.Start();
            Port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
            Console.WriteLine($"[THANH CONG] May chu da mo tren cong {Port}.");

            try
            {
                udpSocket = new UdpClient(new IPEndPoint(address, udpPort));
                udpSocket.DontFragment = true;
            }
            catch (Exception ex)
            {
                tcpListener.Stop();
                Console.WriteLine($"[ERROR] Khong the tao UDP socket: {ex.Message}");
                throw;
            }

            int boundUdpPort = ((IPEndPoint)udpSocket.Client.LocalEndPoint!).Port;
            Console.WriteLine($"[THANH CONG] UDP socket da mo tren cong {boundUdpPort}.");
            StartUpdateLoop(metricsCsv);
            tcpListener.BeginAcceptTcpClient(TCPConnectCallback, tcpListener);
            udpSocket.BeginReceive(UDPReceiveCallback, udpSocket);
            return (Port, boundUdpPort);
        }

        private static void UDPReceiveCallback(IAsyncResult _result)
        {
            var endpoint = new IPEndPoint(IPAddress.Any, 0);
            byte[]? data = null;
            try
            {
                var receiver = (UdpClient)_result.AsyncState!;
                data = receiver.EndReceive(_result, ref endpoint!);
                if (receiver != udpSocket || stopping) return;
                EventMetrics.Record(ServerEvent.UdpDatagramReceived);
                Network.RecordUdpReceive(data.Length);
            }
            catch (ObjectDisposedException) when (!isRunning || stopping || !ReferenceEquals(_result.AsyncState, udpSocket)) { return; }
            catch (SocketException ex)
            {
                if (isRunning && ShouldLog(ref lastUdpReceiveWarning)) Console.Error.WriteLine($"[UDP Receive Warning] {ex.Message}");
            }

            if (!isRunning || stopping) return;
            try
            {
                var receiver = (UdpClient)_result.AsyncState!;
                receiver.BeginReceive(UDPReceiveCallback, receiver);
            }
            catch (ObjectDisposedException) when (!isRunning || stopping || !ReferenceEquals(_result.AsyncState, udpSocket)) { return; }
            catch (SocketException ex)
            {
                if (isRunning && ShouldLog(ref lastUdpReceiveWarning)) Console.Error.WriteLine($"[UDP Receive Warning] {ex.Message}");
                return;
            }

            if (data != null) HandleUdpDatagram(data, endpoint, (UdpClient)_result.AsyncState!);
        }

        private static void HandleUdpDatagram(byte[] data, IPEndPoint endpoint, UdpClient receiver)
        {
            if (data.Length <= sizeof(int)) { EventMetrics.Record(ServerEvent.UdpMalformed); return; }
            int slotId = BinaryPrimitives.ReadInt32LittleEndian(data);
            if (slotId < 1 || slotId > MaxConnections) return;

            Client slot;
            Client.TCP connection;
            Client.UDP udp;
            lock (slotLock)
            {
                if (receiver != udpSocket || !clients.TryGetValue(slotId, out var current)) return;
                slot = current;
                connection = slot.tcp;
                if (connection.socket == null || connection.Closing || (isRunning && stopping)) return;
                udp = slot.udp;
            }
            var membership = connection.Membership;
            if (udp.endPoint is IPEndPoint bound && !endpoint.Equals(bound)) return;

            try
            {
                using Packet packet = ProtocolV2.OpenClientDatagram(data, out _);
                if (packet.UnreadLength() < sizeof(int)) return;
                switch ((ClientPackets)packet.ReadInt(false))
                {
                    case ClientPackets.udpRegistration:
                        byte[] token = ProtocolV2.ReadUdpRegistration(packet);
                        if (!ServerHandle.HasToken(connection, token) || Interlocked.Exchange(ref connection.RegistrationPending, 1) != 0) return;
                        Rooms.Control.EnqueueAction(() =>
                        {
                            try
                            {
                                if (!connection.Closing && ServerHandle.RegisterUdp(slot, connection, udp, endpoint, token))
                                    ServerSend.UdpProbe(slot);
                            }
                            finally { Volatile.Write(ref connection.RegistrationPending, 0); }
                        });
                        break;
                    case ClientPackets.udpPlayerMovementV4:
                        var orderedMove = ProtocolV4.ReadUdpPlayerMovement(packet);
                        EventMetrics.Record(ServerEvent.MoveUdp);
                        if (!ServerHandle.HasToken(connection, orderedMove.Token) || !endpoint.Equals(udp.endPoint)) return;
                        connection.EnqueueGameplay(slot, membership, current => ServerHandle.UdpMovement(current, connection, udp,
                            endpoint, orderedMove.Token, orderedMove.RoomId, orderedMove.RoundId,
                            orderedMove.X, orderedMove.Y, moveSeq: orderedMove.MoveSeq), udp: true);
                        break;
                    case ClientPackets.udpHealthProbe:
                        var probe = ProtocolV3.ReadUdpHealthProbe(packet);
                        if (!ServerHandle.HasToken(connection, probe.Token) || !endpoint.Equals(udp.endPoint) ||
                            Interlocked.Exchange(ref connection.ProbePending, 1) != 0) return;
                        Rooms.Control.EnqueueAction(() =>
                        {
                            try
                            {
                                if (!connection.Closing)
                                    ServerHandle.UdpHealthProbe(slot, connection, udp, endpoint, probe.Token, probe.Sequence);
                            }
                            finally { Volatile.Write(ref connection.ProbePending, 0); }
                        });
                        break;
                }
            }
            catch (InvalidDataException)
            {
                EventMetrics.Record(ServerEvent.UdpMalformed);
            }
        }

        public static void SendUDPData(IPEndPoint _clientEndPoint, Packet _packet)
        {
            var sender = udpSocket;
            var counters = Network;
            if (_clientEndPoint == null || sender == null) return;

            try
            {
                byte[] data = _packet.ToArray();
                try
                {
                    sender.BeginSend(data, data.Length, _clientEndPoint, UdpSendCallback, (sender, counters));
                }
                catch
                {
                    counters.RecordUdpSendError();
                    throw;
                }
            }
            catch (Exception _ex)
            {
                if (ShouldLog(ref lastUdpSendWarning)) Console.Error.WriteLine($"[ERROR] Loi gui UDP toi {_clientEndPoint}: {_ex.Message}");
            }
        }

        private static void UdpSendCallback(IAsyncResult result)
        {
            var (sender, counters) = ((UdpClient, NetworkMetrics))result.AsyncState!;
            try
            {
                counters.RecordUdpSend(sender.EndSend(result));
                EventMetrics.Record(ServerEvent.UdpDatagramSent);
            }
            catch (Exception)
            {
                // Completion belongs to this socket operation, independent of client slots.
                counters.RecordUdpSendError();
            }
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
                else UpdateConnections(now, dueConnections);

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
                            w.Sample?.GameplayPeak ?? 0, w.Sample?.GameplayRejected ?? 0, sample?.Timing);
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
            udpSocket?.Close();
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
            TcpClient _client;
            try
            {
                var listener = (TcpListener)_result.AsyncState!;
                _client = listener.EndAcceptTcpClient(_result);
                if (listener != tcpListener || stopping) { _client.Close(); return; }
            }
            catch (Exception) when (!isRunning || stopping || !ReferenceEquals(_result.AsyncState, tcpListener))
            {
                return;
            }
            try
            {
                var listener = (TcpListener)_result.AsyncState!;
                listener.BeginAcceptTcpClient(TCPConnectCallback, listener);
            }
            catch (Exception) when (!isRunning || stopping || !ReferenceEquals(_result.AsyncState, tcpListener))
            {
                _client.Close();
                return;
            }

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
            Rooms.Control.EnqueueAction(() =>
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
