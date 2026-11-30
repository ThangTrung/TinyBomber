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
        internal string? Username { get; set; }
        internal bool UdpConfirmed { get; set; }
        internal bool IsReady => Username != null && UdpConfirmed;
        public TCP tcp;
        public UDP udp;

        public Client(int _clientId)
        {
            id = _clientId;
            tcp = new TCP(id);
            udp = new UDP(id);
        }

        public class TCP
        {
            private const int HandshakeTimeoutSeconds = 20;
            private static readonly long HeartbeatInterval = 5 * Stopwatch.Frequency;
            private static readonly long HeartbeatTimeout = 20 * Stopwatch.Frequency;
            public TcpClient socket = null!;
            private readonly int id;
            private static long nextConnection;
            private readonly long connectionId = Interlocked.Increment(ref nextConnection);
            private long? handshakeDeadline;
            private NetworkStream stream = null!;
            private byte[] receiveBuffer = null!;
            private TcpFrameReader frameReader = null!;
            private readonly Queue<(byte[] Frame, bool Heartbeat)> pendingWrites = new();
            private bool writing;
            private bool heartbeatWritePending;
            private bool writeFailed;
            private volatile bool closed;
            internal volatile bool Retiring;
            internal volatile RoomMembership? Membership;
            // Coordinator-owned while a membership change is in flight.
            internal GameplayWorker? PendingOwner;

            // The coordinator grants a session before publishing its gameplay route.
            internal volatile int AcceptedProtocolVersion;
            internal bool UsesMovementOrdering => AcceptedProtocolVersion == ProtocolV5.Version;
            // Stable throughout membership, including worker cleanup.
            internal byte[]? SessionToken { get; set; }
            private long? lastHeartbeatProof;
            private int highWater, inFlight;
            private long? challengeStarted;
            private long rttSamples;
            private double rttTotalMs;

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
                socket.ReceiveBufferSize = Constants.DATA_BUFFER_SIZE;
                socket.SendBufferSize = Constants.DATA_BUFFER_SIZE;

                stream = socket.GetStream();
                receiveBuffer = new byte[Constants.DATA_BUFFER_SIZE];
                frameReader = new TcpFrameReader();

                stream.BeginRead(receiveBuffer, 0, Constants.DATA_BUFFER_SIZE, ReceiveCallback, null);

                ServerSend.ServerHello(this, id);
            }

            internal void Close()
            {
                lock (pendingWrites)
                {
                    closed = true;
                    pendingWrites.Clear();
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
                    rttSamples++;
                    rttTotalMs += Stopwatch.GetElapsedTime(started, now).TotalMilliseconds;
                }
                challengeStarted = null;
                pendingChallenge = null;
                lastHeartbeatProof = now;
                heartbeatAttempt = 0;
            }

            public void SendData(Packet packet) => QueueWrite(packet, heartbeat: false);

            internal bool SendHeartbeat(Packet packet) => QueueWrite(packet, heartbeat: true);

            private bool QueueWrite(Packet packet, bool heartbeat)
            {
                lock (pendingWrites)
                {
                    if (socket == null || closed || writeFailed || (heartbeat && heartbeatWritePending)) return false;
                    pendingWrites.Enqueue((packet.ToArray(), heartbeat));
                    highWater = Math.Max(highWater, pendingWrites.Count);
                    if (heartbeat) heartbeatWritePending = true;
                    if (writing) return true;
                    writing = true;
                }

                _ = WritePending();
                return true;
            }

            private async Task WritePending()
            {
                try
                {
                    while (true)
                    {
                        (byte[] Frame, bool Heartbeat) write;
                        lock (pendingWrites)
                        {
                            if (closed || !pendingWrites.TryDequeue(out write))
                            {
                                writing = false;
                                return;
                            }
                        }

                        try
                        {
                            Volatile.Write(ref inFlight, 1);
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
                            Console.WriteLine($"[TCP_WRITE_ERROR] utc={DateTimeOffset.UtcNow:O} slot={id} connection={connectionId} " +
                                $"type={error.GetType().Name} socket={socketError?.ToString() ?? "unknown"} closed={wrapperClosed} " +
                                $"current={context.Current} stopping={context.Stopping} pending={pending} in_flight=1 " +
                                $"frame={(write.Heartbeat ? "heartbeat" : "unknown")} bytes={write.Frame.Length} " +
                                $"classification={(localClose ? "local-close" : "unclassified")}");

                            throw;
                        }
                        finally { Volatile.Write(ref inFlight, 0); }
                        EventMetrics.Record(ServerEvent.TcpFrameWritten);
                        Server.Network.RecordTcpWrite(write.Frame.Length);
                        if (write.Heartbeat)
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
                        EnqueueCurrent(slot => ServerHandle.ClientHello(slot, this, hello.Version, hello.SlotId, hello.Username));
                        return Task.CompletedTask;
                    }
                    if (packetId == (int)ClientPackets.udpConfirm)
                    {
                        var confirm = ProtocolV2.ReadUdpConfirm(_packet);
                        EnqueueCurrent(slot => ServerHandle.ConfirmUdp(slot, this, confirm.Token, confirm.Nonce));
                        return Task.CompletedTask;
                    }
                    if (packetId == (int)ClientPackets.heartbeatPong)
                    {
                        long sequence = ProtocolV3.ReadHeartbeatPong(_packet);
                        EnqueueCurrent(slot => ServerHandle.HeartbeatPong(slot, this, sequence));
                        return Task.CompletedTask;
                    }
                    if (packetId is (int)ClientPackets.welcomeReceived or (int)ClientPackets.udpReady)
                        throw new InvalidDataException($"Legacy v1 handshake packet on a v{ProtocolV5.Version} server.");
                    if (packetId == (int)ClientPackets.playerMovementV4)
                    {
                        if (!UsesMovementOrdering) return Task.CompletedTask;
                        var move = ProtocolV4.ReadTcpPlayerMovement(_packet);
                        EventMetrics.Record(ServerEvent.MoveTcp);
                        EnqueueGameplay(slot => ServerHandle.PlayerMovement(slot, move.RoomId, move.RoundId,
                            move.X, move.Y, moveSeq: move.MoveSeq));
                        return Task.CompletedTask;
                    }

                    _packet.ReadInt();
                    if (packetId == (int)ClientPackets.placeBomb)
                    {
                        int roomId = _packet.ReadInt();
                        int roundId = _packet.ReadInt();
                        EnqueueGameplay(slot => slot.Room?.PlaceBomb(slot, roomId, roundId));
                    }
                    else if (packetId == (int)ClientPackets.playerMovement && !UsesMovementOrdering)
                    {
                        int roomId = _packet.ReadInt();
                        int roundId = _packet.ReadInt();
                        float _x = _packet.ReadFloat();
                        float _y = _packet.ReadFloat();
                        EnqueueGameplay(slot => ServerHandle.PlayerMovement(slot, roomId, roundId, _x, _y));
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

            private void EnqueueCurrent(Action<Client> action)
            {
                Server.Rooms.Control.EnqueueAction(() =>
                {
                    if (!closed && !Retiring && Server.clients.TryGetValue(id, out var slot) && slot.tcp == this)
                        action(slot);
                });
            }

            private void EnqueueGameplay(Action<Client> action)
            {
                if (Server.clients.TryGetValue(id, out var slot))
                    EnqueueGameplay(slot, Membership, action);
            }

            internal void EnqueueGameplay(Client slot, RoomMembership? membership, Action<Client> action)
            {
                if (membership == null || Retiring) return;
                membership.Worker.Actions.EnqueueAction(() =>
                {
                    if (!closed && !Retiring && slot.tcp == this &&
                        ReferenceEquals(Membership, membership))
                        action(slot);
                });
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
                                if (closed || Retiring) return;
                                await HandleFrame(frame).ConfigureAwait(false);
                            }
                    }
                    catch { EventMetrics.Record(ServerEvent.TcpMalformed); throw; }

                    if (!closed && !Retiring) stream.BeginRead(receiveBuffer, 0, Constants.DATA_BUFFER_SIZE, ReceiveCallback, null);
                }
                catch (Exception _ex)
                {
                    if (closed) return;
                    Console.WriteLine($"Loi nhan du lieu tu ID {id}: {_ex}");
                    Server.QueueDisconnect(id, this);
                }
            }
        }
        public class UDP
        {
            public volatile IPEndPoint? endPoint;
            internal byte[]? ProbeNonce { get; private set; }
            private readonly int id;

            public UDP(int _id)
            {
                id = _id;
            }

            public void Connect(IPEndPoint _endPoint)
            {
                ProbeNonce = ProtocolV2.NewProbeNonce();
                endPoint = _endPoint;
                Console.WriteLine($"[UDP] Client {id} UDP endpoint discovered: {endPoint}");
            }

            public void SendData(Packet _packet)
            {
                var recipient = endPoint;
                if (recipient != null) Server.SendUDPData(recipient, _packet);
            }

        }
    }
}
