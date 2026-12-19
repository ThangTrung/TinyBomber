using System;
using System.IO;

namespace GameShared
{
    public static class ProtocolV3
    {
        public const int Version = 3;
        private const int UdpHealthEchoWireBytes = 84;

        public static Packet CreateServerHello(int slotId) => ProtocolV2.CreateServerHello(slotId, Version);

        public static Packet CreateClientHello(int slotId, string username) =>
            ProtocolV2.CreateClientHello(slotId, username, Version);

        public static Packet CreateHeartbeatPing(long sequence) =>
            CreateSequenceFrame((int)ServerPackets.heartbeatPing, sequence);

        public static long ReadHeartbeatPing(Packet packet) => ReadHeartbeat(packet, (int)ServerPackets.heartbeatPing);

        public static Packet CreateHeartbeatPong(long sequence) =>
            CreateSequenceFrame((int)ClientPackets.heartbeatPong, sequence);

        public static long ReadHeartbeatPong(Packet packet) => ReadHeartbeat(packet, (int)ClientPackets.heartbeatPong);

        public static Packet CreateUdpHealthProbe(int slotId, byte[] token, long sequence) =>
            CreateUdpHealthFrame((int)ClientPackets.udpHealthProbe, token, sequence, slotId);

        public static (byte[] Token, long Sequence) ReadUdpHealthProbe(Packet packet) =>
            ReadUdpHealth(packet, (int)ClientPackets.udpHealthProbe);

        public static Packet CreateUdpHealthEcho(byte[] token, long sequence) =>
            CreateUdpHealthFrame((int)ServerPackets.udpHealthEcho, token, sequence);

        public static (byte[] Token, long Sequence) ReadUdpHealthEcho(Packet packet) =>
            ReadUdpHealth(packet, (int)ServerPackets.udpHealthEcho);

        public static Packet OpenServerDatagram(byte[] datagram)
        {
            if (datagram.Length != UdpHealthEchoWireBytes)
                return ProtocolV2.OpenServerDatagram(datagram);

            return ProtocolV2.OpenFrame(datagram);
        }

        private static Packet CreateUdpHealthFrame(int packetId, byte[] token, long sequence, int? slotId = null)
        {
            if (sequence <= 0)
                throw new ArgumentOutOfRangeException(nameof(sequence), "Health sequence must be positive.");

            Packet packet = ProtocolV2.CreateTokenPacket(packetId, token);
            packet.Write(sequence);
            return ProtocolV2.Seal(packet, slotId);
        }

        private static Packet CreateSequenceFrame(int packetId, long sequence)
        {
            if (sequence <= 0)
                throw new ArgumentOutOfRangeException(nameof(sequence), "Health sequence must be positive.");

            var packet = new Packet(packetId);
            packet.Write(sequence);
            return ProtocolV2.Seal(packet);
        }

        private static long ReadHeartbeat(Packet packet, int packetId)
        {
            ReadHeader(packet, packetId, sizeof(long));
            return ReadSequence(packet);
        }

        private static (byte[] Token, long Sequence) ReadUdpHealth(Packet packet, int packetId)
        {
            ReadHeader(packet, packetId, ProtocolV2.SessionTokenBytes + sizeof(long));
            return (packet.ReadBytes(ProtocolV2.SessionTokenBytes), ReadSequence(packet));
        }

        private static void ReadHeader(Packet packet, int packetId, int fieldBytes)
        {
            if (packet.UnreadLength() != sizeof(int) + fieldBytes || packet.ReadInt() != packetId)
                throw new InvalidDataException("Invalid health packet ID or payload length.");
        }

        private static long ReadSequence(Packet packet)
        {
            long sequence = packet.ReadLong();
            if (sequence <= 0)
                throw new InvalidDataException("Health sequence must be positive.");

            return sequence;
        }
    }
}
