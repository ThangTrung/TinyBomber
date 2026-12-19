using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using GameShared;

namespace GameServer
{
    class Client
    {
        public int id;
        public Player? player;
        internal GameLogic? Room { get; set; }
        private volatile string? username;
        private volatile bool udpConfirmed;
        internal string? Username { get => username; set => username = value; }
        internal bool UdpConfirmed { get => udpConfirmed; set => udpConfirmed = value; }
        internal bool IsReady => username != null && udpConfirmed;
        public volatile TCP tcp;
        public volatile UDP udp;

        public Client(int _clientId)
        {
            id = _clientId;
            tcp = new TCP(id);
            udp = new UDP();
        }

        public class TCP
        {
            private const int HandshakeTimeoutSeconds = 20;
            private static readonly long HeartbeatInterval = 5 * Stopwatch.Frequency;
            private static readonly long HeartbeatTimeout = 20 * Stopwatch.Frequency;
            internal const int TcpSocketBufferSize = 32 * 1024;
            public volatile TcpClient socket = null!;
            private readonly int id;
            private static long nextConnection;
            private static long lastWriteWarning, lastReadWarning;
            private readonly long connectionId = Interlocked.Increment(ref nextConnection);
            private long? handshakeDeadline;
            private NetworkStream stream = null!;
            private byte[] receiveBuffer = null!;
            private TcpFrameReader frameReader = null!;
            private readonly Queue<(byte[] Frame, string Kind)> pendingWrites = new();
            internal const int SendFrameLimit = 2048;
            internal const int SendByteLimit = SendFrameLimit * 100; // encrypted V4 position ACK, checked by fixture
            private int pendingBytes, inFlightBytes;
            private int disconnectRequested;
            internal bool Closing => Retiring || Volatile.Read(ref disconnectRequested) != 0;
            internal bool RequestDisconnectOnce() => !Retiring && Interlocked.Exchange(ref disconnectRequested, 1) == 0;
            internal int RegistrationPending, ProbePending;
            private bool writing;
            private bool heartbeatWritePending;
            private bool writeFailed;
            private volatile bool closed;
            internal volatile bool Retiring;
            internal volatile RoomMembership? Membership;
            // Coordinator-owned while a membership change is in flight.
            internal GameplayWorker? PendingOwner;

            // The coordinator grants a session before publishing its gameplay route.
            // Stable throughout membership, including worker cleanup.
            internal volatile byte[]? SessionToken;
            private long? lastHeartbeatProof;
            private int highWater, inFlight;
            private long? challengeStarted;
            private long rttSamples;
            private double rttTotalMs;
            internal HeartbeatRtt? LatestRtt { get; private set; }

            internal TransportSample ReadTransport()
            {
                lock (pendingWrites)
                    return new TransportSample(pendingWrites.Count, highWater, Volatile.Read(ref inFlight), rttSamples, rttTotalMs);
            }

            private long heartbeatSequence;
            private long? pendingChallenge;
            private long heartbeatAttempt;

            public TCP(int _id)
            {
                id = _id;
            }

            internal void StartHandshake(long now)
            {
                handshakeDeadline ??= now + HandshakeTimeoutSeconds * Stopwatch.Frequency;
            }

            internal bool HandshakeHasExpired(long now) =>
                handshakeDeadline is long deadline && now >= deadline;

            internal void Attach(TcpClient clientSocket)
            {
                StartHandshake(Stopwatch.GetTimestamp());
                socket = clientSocket;
            }

            internal void StartReceiving()
            {
                socket.NoDelay = true;
                socket.ReceiveBufferSize = TcpSocketBufferSize;
                socket.SendBufferSize = TcpSocketBufferSize;

                stream = socket.GetStream();
                receiveBuffer = new byte[TcpSocketBufferSize];
                frameReader = new TcpFrameReader();

                stream.BeginRead(receiveBuffer, 0, receiveBuffer.Length, ReceiveCallback, null);

                ServerSend.ServerHello(this, id);
            }

            internal void Close()
            {
                lock (pendingWrites)
                {
                    closed = true;
                    pendingWrites.Clear();
                    pendingBytes = 0;
                    heartbeatWritePending = false;
                }
                socket?.Close();
            }

            internal void StartHeartbeat(long now) => lastHeartbeatProof ??= now;

            internal bool HeartbeatHasExpired(long now) =>
                lastHeartbeatProof is long proof && now - proof >= HeartbeatTimeout;

            internal bool HeartbeatIsDue(long now) =>
                lastHeartbeatProof is long proof && (now - proof) / HeartbeatInterval > heartbeatAttempt;

            internal void SendHeartbeatIfDue(long now, Func<long, bool>? queuePing = null)
            {
                if (!HeartbeatIsDue(now) || HeartbeatHasExpired(now)) return;

                // Consume elapsed send windows without enqueuing a burst after an update-thread stall.
                heartbeatAttempt = (now - lastHeartbeatProof!.Value) / HeartbeatInterval;
                long sequence = pendingChallenge ?? checked(heartbeatSequence + 1);
                if (!(queuePing?.Invoke(sequence) ?? ServerSend.HeartbeatPing(this, sequence))) return;

                challengeStarted = pendingChallenge.HasValue ? null : now;
                heartbeatSequence = sequence;
                pendingChallenge = sequence;
            }

            internal void AcceptHeartbeatPong(long sequence, long now)
            {
                if (pendingChallenge != sequence || HeartbeatHasExpired(now)) return;
                if (challengeStarted is long started)
                {
                    var rtt = new HeartbeatRtt(now, Stopwatch.GetElapsedTime(started, now).TotalMilliseconds);
                    LatestRtt = rtt;
                    rttSamples++;
                    rttTotalMs += rtt.Milliseconds;
                }
                challengeStarted = null;
                pendingChallenge = null;
                lastHeartbeatProof = now;
                heartbeatAttempt = 0;
            }

            public void SendData(Packet packet, string kind = "game") => QueueWrite(packet, kind);
            internal bool SendHeartbeat(Packet packet) => QueueWrite(packet, "heartbeat");

            private bool QueueWrite(Packet packet, string kind)
            {
                bool overflow;
                lock (pendingWrites)
                {
                    if (socket == null || closed || Closing || writeFailed ||
                        (kind == "heartbeat" && heartbeatWritePending)) return false;
                    overflow = pendingWrites.Count + inFlight >= SendFrameLimit ||
                        packet.Length() > SendByteLimit - pendingBytes - inFlightBytes;
                    if (overflow) writeFailed = true;
                    else
                    {
                        byte[] frame = packet.ToArray();
                        pendingWrites.Enqueue((frame, kind));
                        pendingBytes += frame.Length;
                        highWater = Math.Max(highWater, pendingWrites.Count);
                        if (kind == "heartbeat") heartbeatWritePending = true;
                        if (writing) return true;
                        writing = true;
                    }
                }
                if (overflow)
                {
                    Server.QueueDisconnect(id, this, "tcp-send-limit");
                    return false;
                }
                if (Server.IsRunning)
                    ThreadPool.UnsafeQueueUserWorkItem(static state => _ = ((TCP)state!).WritePending(), this, preferLocal: false);
                else
                    _ = WritePending();
                return true;
            }

            private async Task WritePending()
            {
                try
                {
                    while (true)
                    {
                        (byte[] Frame, string Kind) write;
                        lock (pendingWrites)
                        {
                            if (closed || writeFailed || !pendingWrites.TryDequeue(out write))
                            {
                                writing = false;
                                return;
                            }
                            pendingBytes -= write.Frame.Length;
                            inFlightBytes = write.Frame.Length;
                            inFlight = 1;
                        }

                        try
                        {
                            await stream.WriteAsync(write.Frame.AsMemory()).ConfigureAwait(false);
                        }
                        catch (Exception error)
                        {
                            Server.Network.RecordTcpSendError();
                            int pending;
                            lock (pendingWrites) pending = pendingWrites.Count;
                            var context = Server.WriteContext(id, this);
                            var socketError = (error.GetBaseException() as SocketException)?.SocketErrorCode;
                            bool wrapperClosed = closed;
                            bool localClose = wrapperClosed && (error is ObjectDisposedException || socketError is
                                SocketError.OperationAborted or SocketError.Interrupted or SocketError.NotSocket);
                            if (Server.BenchmarkMetricsEnabled || Server.ShouldLog(ref lastWriteWarning))
                                Console.Error.WriteLine($"[TCP_WRITE_ERROR] utc={DateTimeOffset.UtcNow:O} slot={id} connection={connectionId} " +
                                $"type={error.GetType().Name} socket={socketError?.ToString() ?? "unknown"} closed={wrapperClosed} " +
                                $"current={context.Current} stopping={context.Stopping} pending={pending} in_flight=1 " +
                                $"frame={write.Kind} bytes={write.Frame.Length} " +
                                $"classification={(localClose ? "local-close" : "unclassified")}");

                            throw;
                        }
                        finally { lock (pendingWrites) { inFlight = 0; inFlightBytes = 0; } }
                        EventMetrics.Record(ServerEvent.TcpFrameWritten);
                        Server.Network.RecordTcpWrite(write.Frame.Length);
                        if (write.Kind == "heartbeat")
                        {
                            lock (pendingWrites) heartbeatWritePending = false;
                        }
                    }
                }
                catch (Exception)
                {
                    lock (pendingWrites)
                    {
                        writeFailed = true;
                        writing = false;
                        heartbeatWritePending = false;
                        pendingWrites.Clear();
                        pendingBytes = 0;
                    }
                    if (closed) return;
                    Server.QueueDisconnect(id, this);
                }
            }

            private Task HandleFrame(byte[] _data)
            {
                EventMetrics.Record(ServerEvent.TcpFrameReceived);
                using (Packet _packet = new Packet(_data))
                {
                    _packet.DecryptPayload();

                    _packet.ReadInt();
                    int packetId = _packet.ReadInt(false);

                    if (packetId == (int)ClientPackets.clientHello)
                    {
                        var hello = ProtocolV2.ReadClientHello(_packet);
                        return EnqueueCurrent(slot => ServerHandle.ClientHello(slot, this, hello.Version, hello.SlotId, hello.Username));
                    }
                    if (packetId == (int)ClientPackets.udpConfirm)
                    {
                        var confirm = ProtocolV2.ReadUdpConfirm(_packet);
                        return EnqueueCurrent(slot => ServerHandle.ConfirmUdp(slot, this, confirm.Token, confirm.Nonce));
                    }
                    if (packetId == (int)ClientPackets.heartbeatPong)
                    {
                        long sequence = ProtocolV3.ReadHeartbeatPong(_packet);
                        return EnqueueCurrent(slot => ServerHandle.HeartbeatPong(slot, this, sequence));
                    }
                    if (packetId is (int)ClientPackets.welcomeReceived or (int)ClientPackets.udpReady)
                        throw new InvalidDataException($"Legacy v1 handshake packet on a v{ProtocolV5.Version} server.");
                    if (packetId == (int)ClientPackets.playerMovementV4)
                    {
                        if (SessionToken == null) return Task.CompletedTask;
                        var move = ProtocolV4.ReadTcpPlayerMovement(_packet);
                        EventMetrics.Record(ServerEvent.MoveTcp);
                        EnqueueGameplay(slot => ServerHandle.PlayerMovement(slot, move.RoomId, move.RoundId,
                            move.X, move.Y, moveSeq: move.MoveSeq));
                        return Task.CompletedTask;
                    }

                    _packet.ReadInt();
                    if (SessionToken == null) return Task.CompletedTask;
                    if (packetId == (int)ClientPackets.placeBomb)
                    {
                        int roomId = _packet.ReadInt();
                        int roundId = _packet.ReadInt();
                        EnqueueGameplay(slot => slot.Room?.PlaceBomb(slot, roomId, roundId));
                    }
                    else if (packetId == (int)ClientPackets.requestStart)
                    {
                        int roomId = _packet.ReadInt();
                        int roundId = _packet.ReadInt();
                        EnqueueGameplay(slot => slot.Room?.StartRound(slot, roomId, roundId));
                    }
                    else if (packetId == (int)ClientPackets.createRoom)
                    {
                        return ChangeRoom(RoomOperation.Create, 0);
                    }
                    else if (packetId == (int)ClientPackets.joinRoom)
                    {
                        int roomId = _packet.ReadInt();
                        return ChangeRoom(RoomOperation.Join, roomId);
                    }
                    else if (packetId == (int)ClientPackets.leaveRoom)
                    {
                        int roomId = _packet.ReadInt();
                        return ChangeRoom(RoomOperation.Leave, roomId);
                    }
                }
                return Task.CompletedTask;
            }

            private Task ChangeRoom(RoomOperation operation, int roomId) =>
                closed ? Task.CompletedTask : Server.RequestRoomChange(id, this, operation, roomId);

            private Task EnqueueCurrent(Action<Client> action) => Server.AdmitControl(id, this, slot =>
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!Server.Rooms.Control.TryEnqueueControl(() =>
                {
                    try
                    {
                        if (!closed && !Closing && slot.tcp == this)
                            action(slot);
                        done.SetResult();
                    }
                    catch (Exception error) { done.SetException(error); }
                }))
                {
                    return Task.CompletedTask;
                }
                return done.Task;
            });

            private void EnqueueGameplay(Action<Client> action)
            {
                if (Server.clients.TryGetValue(id, out var slot))
                    EnqueueGameplay(slot, Membership, action);
            }

            internal void EnqueueGameplay(Client slot, RoomMembership? membership, Action<Client> action, bool udp = false)
            {
                if (membership == null || Closing) return;
                bool admitted = membership.Worker.Actions.TryEnqueueGameplay(() =>
                {
                    if (!closed && !Retiring && slot.tcp == this &&
                        ReferenceEquals(Membership, membership))
                        action(slot);
                });
                if (!admitted && !udp) Server.QueueDisconnect(id, this, "worker-gameplay-limit");
            }

            private async void ReceiveCallback(IAsyncResult _result)
            {
                try
                {
                    int _byteLength = stream.EndRead(_result);
                    if (_byteLength > 0) Server.Network.RecordTcpReceive(_byteLength);
                    if (closed) return;
                    if (_byteLength <= 0)
                    {
                        if (Environment.GetEnvironmentVariable("TB_TRACE_TEARDOWN") == "1")
                            Console.WriteLine($"[TCP_EOF] utc={DateTimeOffset.UtcNow:O} slot={id} connection={connectionId}");
                        Server.QueueDisconnect(id, this);
                        return;
                    }

                    // Only one read per connection. A handoff pauses dispatch of later TCP frames,
                    // including complete frames already coalesced in this one bounded read buffer.
                    Task handoff = Task.CompletedTask;
                    List<byte[]>? following = null;
                    try
                    {
                        frameReader.Feed(receiveBuffer.AsSpan(0, _byteLength), frame =>
                        {
                            // Once a frame is deferred, its successors must stay behind it even if
                            // the handoff completes while Feed is still parsing this read.
                            if (following == null && handoff.IsCompletedSuccessfully) handoff = HandleFrame(frame);
                            else (following ??= new()).Add(frame);
                        });
                        await handoff.ConfigureAwait(false);
                        if (following != null)
                            foreach (var frame in following)
                            {
                                if (closed || Closing) return;
                                await HandleFrame(frame).ConfigureAwait(false);
                            }
                    }
                    catch { EventMetrics.Record(ServerEvent.TcpMalformed); throw; }

                    if (!closed && !Closing) stream.BeginRead(receiveBuffer, 0, receiveBuffer.Length, ReceiveCallback, null);
                }
                catch (Exception _ex)
                {
                    if (closed) return;
                    if (Server.ShouldLog(ref lastReadWarning))
                        Console.Error.WriteLine($"[TCP_READ_ERROR] slot={id}: {_ex.Message}");
                    Server.QueueDisconnect(id, this);
                }
            }
        }
        public class UDP
        {
            private sealed class CachedEndpoint(IPEndPoint endPoint, SocketAddress address)
            {
                internal readonly IPEndPoint EndPoint = endPoint;
                internal readonly SocketAddress Address = address;
            }

            public volatile IPEndPoint? endPoint;
            private volatile CachedEndpoint? cachedEndpoint;
            internal byte[]? ProbeNonce { get; private set; }
            public void Connect(IPEndPoint _endPoint)
            {
                ProbeNonce = ProtocolV2.NewProbeNonce();
                Rebind(_endPoint);
            }

            internal void Rebind(IPEndPoint _endPoint)
            {
                cachedEndpoint = new CachedEndpoint(_endPoint, _endPoint.Serialize());
                endPoint = _endPoint;
            }

            public void SendData(Packet _packet)
            {
                var recipient = endPoint;
                if (recipient == null) return;
                var cached = cachedEndpoint;
                SocketAddress? address = cached != null && ReferenceEquals(cached.EndPoint, recipient)
                    ? cached.Address
                    : null;
                Server.SendUDPData(recipient, address, _packet);
            }

        }
    }
}
