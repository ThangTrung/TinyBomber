using System;
using System.IO;

namespace GameShared
{
    public static class ProtocolV4
    {
        public const int Version = 4;
        private const int MovementBytes = 2 * sizeof(int) + sizeof(long) + 2 * sizeof(float);
        private const int PositionBytes = MovementBytes + sizeof(int);
        private const int CorrectionBytes = PositionBytes + sizeof(long);
        private const int ServerUdpPositionWireBytes = 116;

        public static Packet CreateServerHello(int slotId) => ProtocolV2.CreateServerHello(slotId, Version);

        public static Packet CreateClientHello(int slotId, string username) =>
            ProtocolV2.CreateClientHello(slotId, username, Version);

        public static bool TryGetNextMovementSequence(long lastSequence, out long nextSequence)
        {
            if (lastSequence < 0) throw new ArgumentOutOfRangeException(nameof(lastSequence));
            if (lastSequence == long.MaxValue)
            {
                nextSequence = 0;
                return false;
            }

            nextSequence = lastSequence + 1;
            return true;
        }

        public static Packet CreateTcpPlayerMovement(int roomId, int roundId, long moveSeq, float x, float y)
        {
            RequirePositive(moveSeq, nameof(moveSeq));
            var packet = new Packet((int)ClientPackets.playerMovementV4);
            WriteMovement(packet, roomId, roundId, moveSeq, x, y);
            return ProtocolV2.Seal(packet);
        }

        public static Packet CreateUdpPlayerMovement(int slotId, byte[] token, int roomId, int roundId,
            long moveSeq, float x, float y)
        {
            RequirePositive(moveSeq, nameof(moveSeq));
            var packet = ProtocolV2.CreateTokenPacket((int)ClientPackets.udpPlayerMovementV4, token);
            WriteMovement(packet, roomId, roundId, moveSeq, x, y);
            return ProtocolV2.Seal(packet, slotId);
        }

        public static (int RoomId, int RoundId, long MoveSeq, float X, float Y) ReadTcpPlayerMovement(Packet packet)
        {
            ReadHeader(packet, (int)ClientPackets.playerMovementV4, MovementBytes);
            return ReadMovement(packet);
        }

        public static (byte[] Token, int RoomId, int RoundId, long MoveSeq, float X, float Y)
            ReadUdpPlayerMovement(Packet packet)
        {
            ReadHeader(packet, (int)ClientPackets.udpPlayerMovementV4, ProtocolV2.SessionTokenBytes + MovementBytes);
            byte[] token = packet.ReadBytes(ProtocolV2.SessionTokenBytes);
            var (roomId, roundId, moveSeq, x, y) = ReadMovement(packet);
            return (token, roomId, roundId, moveSeq, x, y);
        }

        public static Packet CreateTcpPlayerPosition(int roomId, int roundId, int playerId,
            long acceptedMoveSeq, float x, float y)
        {
            RequirePositive(acceptedMoveSeq, nameof(acceptedMoveSeq));
            var packet = new Packet((int)ServerPackets.playerPositionV4);
            WritePosition(packet, roomId, roundId, playerId, acceptedMoveSeq, x, y);
            return ProtocolV2.Seal(packet);
        }

        public static Packet CreateUdpPlayerPosition(byte[] token, int roomId, int roundId, int playerId,
            long acceptedMoveSeq, float x, float y)
        {
            RequirePositive(acceptedMoveSeq, nameof(acceptedMoveSeq));
            var packet = ProtocolV2.CreateTokenPacket((int)ServerPackets.udpPlayerPositionV4, token);
            WritePosition(packet, roomId, roundId, playerId, acceptedMoveSeq, x, y);
            return ProtocolV2.Seal(packet);
        }

        public static (int RoomId, int RoundId, int PlayerId, long AcceptedMoveSeq, float X, float Y)
            ReadTcpPlayerPosition(Packet packet)
        {
            ReadHeader(packet, (int)ServerPackets.playerPositionV4, PositionBytes);
            return ReadPosition(packet);
        }

        public static (byte[] Token, int RoomId, int RoundId, int PlayerId, long AcceptedMoveSeq, float X, float Y)
            ReadUdpPlayerPosition(Packet packet)
        {
            ReadHeader(packet, (int)ServerPackets.udpPlayerPositionV4, ProtocolV2.SessionTokenBytes + PositionBytes);
            byte[] token = packet.ReadBytes(ProtocolV2.SessionTokenBytes);
            var (roomId, roundId, playerId, acceptedMoveSeq, x, y) = ReadPosition(packet);
            return (token, roomId, roundId, playerId, acceptedMoveSeq, x, y);
        }

        public static Packet CreateTcpPlayerCorrection(int roomId, int roundId, int playerId,
            long processedMoveSeq, long lastAcceptedMoveSeq, float x, float y)
        {
            RequirePositive(processedMoveSeq, nameof(processedMoveSeq));
            if (lastAcceptedMoveSeq < 0 || lastAcceptedMoveSeq >= processedMoveSeq)
                throw new ArgumentOutOfRangeException(nameof(lastAcceptedMoveSeq));

            var packet = new Packet((int)ServerPackets.playerCorrectionV4);
            packet.Write(roomId);
            packet.Write(roundId);
            packet.Write(playerId);
            packet.Write(processedMoveSeq);
            packet.Write(lastAcceptedMoveSeq);
            packet.Write(x);
            packet.Write(y);
            return ProtocolV2.Seal(packet);
        }

        public static (int RoomId, int RoundId, int PlayerId, long ProcessedMoveSeq, long LastAcceptedMoveSeq,
            float X, float Y) ReadTcpPlayerCorrection(Packet packet)
        {
            ReadHeader(packet, (int)ServerPackets.playerCorrectionV4, CorrectionBytes);
            int roomId = packet.ReadInt();
            int roundId = packet.ReadInt();
            int playerId = packet.ReadInt();
            long processedMoveSeq = ReadPositiveSequence(packet);
            long lastAcceptedMoveSeq = packet.ReadLong();
            if (lastAcceptedMoveSeq < 0 || lastAcceptedMoveSeq >= processedMoveSeq)
                throw new InvalidDataException("Invalid last accepted movement sequence in correction.");

            return (roomId, roundId, playerId, processedMoveSeq, lastAcceptedMoveSeq,
                packet.ReadFloat(), packet.ReadFloat());
        }

        public static Packet OpenServerDatagram(byte[] datagram)
        {
            if (datagram.Length != ServerUdpPositionWireBytes)
                return ProtocolV3.OpenServerDatagram(datagram);

            return ProtocolV2.OpenFrame(datagram);
        }

        private static void ReadHeader(Packet packet, int packetId, int fieldBytes)
        {
            if (packet.UnreadLength() != sizeof(int) + fieldBytes || packet.ReadInt() != packetId)
                throw new InvalidDataException("Invalid v4 movement packet ID or payload length.");
        }

        private static void WriteMovement(Packet packet, int roomId, int roundId, long moveSeq, float x, float y)
        {
            packet.Write(roomId);
            packet.Write(roundId);
            packet.Write(moveSeq);
            packet.Write(x);
            packet.Write(y);
        }

        private static (int RoomId, int RoundId, long MoveSeq, float X, float Y) ReadMovement(Packet packet) =>
            (packet.ReadInt(), packet.ReadInt(), ReadPositiveSequence(packet), packet.ReadFloat(), packet.ReadFloat());

        private static void WritePosition(Packet packet, int roomId, int roundId, int playerId,
            long acceptedMoveSeq, float x, float y)
        {
            packet.Write(roomId);
            packet.Write(roundId);
            packet.Write(playerId);
            packet.Write(acceptedMoveSeq);
            packet.Write(x);
            packet.Write(y);
        }

        private static (int RoomId, int RoundId, int PlayerId, long AcceptedMoveSeq, float X, float Y)
            ReadPosition(Packet packet) =>
            (packet.ReadInt(), packet.ReadInt(), packet.ReadInt(), ReadPositiveSequence(packet),
                packet.ReadFloat(), packet.ReadFloat());

        private static void RequirePositive(long sequence, string paramName)
        {
            if (sequence <= 0) throw new ArgumentOutOfRangeException(paramName);
        }

        private static long ReadPositiveSequence(Packet packet)
        {
            long sequence = packet.ReadLong();
            if (sequence <= 0) throw new InvalidDataException("Movement sequence must be positive.");
            return sequence;
        }
    }
}
