using System;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using GameShared;

namespace GameServer
{
    class ServerHandle
    {
        private static long lastHandshakeWarning;

        internal static void ClientHello(Client slot, Client.TCP connection, int version, int slotId,
            string username, long? now = null)
        {
            if (slot.tcp != connection || connection.HandshakeHasExpired(now ?? Stopwatch.GetTimestamp())) return;

            if (version != ProtocolV5.Version || slotId != slot.id)
            {
                if (Server.ShouldLog(ref lastHandshakeWarning))
                    Console.Error.WriteLine(version != ProtocolV5.Version
                    ? $"Client protocol version {version} does not match {ProtocolV5.Version}."
                    : $"ClientHello slot does not match connection {slot.id}.");
                Server.Disconnect(slot.id, connection);
                return;
            }

            if (connection.SessionToken != null) return;
            byte[] sessionToken = ProtocolV2.NewSessionToken();
            connection.SessionToken = sessionToken;
            slot.Username = username;
            ServerSend.SessionGranted(connection, sessionToken);
        }

        internal static bool RegisterUdp(Client slot, Client.TCP connection, Client.UDP udp, IPEndPoint endpoint,
            byte[] token, long? now = null)
        {
            if (slot.tcp != connection || slot.udp != udp || slot.Username == null || slot.UdpConfirmed ||
                connection.HandshakeHasExpired(now ?? Stopwatch.GetTimestamp()) || !HasToken(connection, token))
                return false;

            if (udp.endPoint == null) udp.Connect(endpoint);
            return endpoint.Equals(udp.endPoint);
        }

        internal static void ConfirmUdp(Client slot, Client.TCP connection, byte[] token, byte[] nonce, long? now = null)
        {
            long appliedAt = now ?? Stopwatch.GetTimestamp();
            if (slot.tcp != connection || slot.Username == null || slot.UdpConfirmed || slot.udp.endPoint == null ||
                slot.udp.ProbeNonce is not byte[] probeNonce || !HasToken(connection, token) ||
                !CryptographicOperations.FixedTimeEquals(probeNonce, nonce) ||
                connection.HandshakeHasExpired(appliedAt)) return;

            slot.UdpConfirmed = true;
            connection.StartHeartbeat(appliedAt);
            ServerSend.LobbyReady(slot);
        }

        internal static void HeartbeatPong(Client slot, Client.TCP connection, long sequence, long? now = null)
        {
            if (slot.tcp != connection || !slot.IsReady) return;
            connection.AcceptHeartbeatPong(sequence, now ?? Stopwatch.GetTimestamp());
        }

        internal static void UdpMovement(Client slot, Client.TCP connection, Client.UDP udp, IPEndPoint endpoint,
            byte[] token, int roomId, int roundId, float x, float y, long moveSeq, long? now = null)
        {
            if (slot.tcp != connection || slot.udp != udp || !slot.IsReady ||
                !endpoint.Equals(udp.endPoint) || !HasToken(connection, token)) return;

            PlayerMovement(slot, roomId, roundId, x, y, moveSeq, now, viaUdp: true);
        }

        internal static void UdpHealthProbe(Client slot, Client.TCP connection, Client.UDP udp, IPEndPoint endpoint,
            byte[] token, long sequence)
        {
            if (slot.tcp != connection || slot.udp != udp || !slot.IsReady ||
                !endpoint.Equals(udp.endPoint) || !HasToken(connection, token)) return;

            ServerSend.UdpHealthEcho(udp, token, sequence);
        }

        internal static bool HasToken(Client.TCP connection, byte[] token) =>
            connection.SessionToken is byte[] expected && CryptographicOperations.FixedTimeEquals(expected, token);

        public static void PlayerMovement(Client slot, int roomId, int roundId, float x, float y,
            long moveSeq, long? now = null, bool viaUdp = false)
        {
            if (!slot.IsReady || slot.tcp.SessionToken == null ||
                slot.Room is not GameLogic room || !room.AcceptsInput(slot, roomId, roundId))
            {
                EventMetrics.Record(ServerEvent.MoveScopeRejected);
                return;
            }

            Player player = slot.player!;
            if (!player.TryMarkMovementProcessed(moveSeq))
            {
                // A TCP tail-retry for a move already accepted via UDP still needs a reliable owner ACK.
                if (!viaUdp && moveSeq == player.LastAcceptedMoveSeq && moveSeq > player.LastReliableAckSeq)
                {
                    ServerSend.AcknowledgeMovement(room, slot, player, viaUdp: false);
                    return;
                }
                EventMetrics.Record(ServerEvent.MoveStale);
                return;
            }

            long appliedAt = now ?? Stopwatch.GetTimestamp();
            bool canMove = room.CanMove(player, x, y);
            if (canMove && player.TrySpendMovementCredit(x, y, appliedAt))
            {
                EventMetrics.Record(ServerEvent.MoveAccepted);
                player.AcceptMovement(x, y, moveSeq, appliedAt);
                ServerSend.AcknowledgeMovement(room, slot, player, viaUdp);
            }
            else
            {
                EventMetrics.Record(canMove ? ServerEvent.MoveCreditRejected : ServerEvent.MoveCollisionRejected);
                ServerSend.SnapPlayerPosition(room, slot, player);
            }
        }
    }
}
