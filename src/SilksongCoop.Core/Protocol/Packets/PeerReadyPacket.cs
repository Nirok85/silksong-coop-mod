using System;
using SilksongCoop.Core.Networking;

namespace SilksongCoop.Core.Protocol.Packets
{
    [Flags]
    public enum SaveSharing : byte
    {
        None = 0,
        Currency = 1,
        Inventory = 2,
        QuestFlags = 4,
        All = Currency | Inventory | QuestFlags
    }

    /// <summary>Confirms that the receiver has loaded the save and can apply a catch-up.</summary>
    public struct PeerReadyPacket : IPacket
    {
        public PacketHeader Header;

        public Guid SaveInstance;
        public SaveSharing Sharing;

        public const int WireSize = PacketHeader.HeaderSize + 17;

        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteGuid(SaveInstance);
            writer.WriteByte((byte)Sharing);
        }

        public static bool TryRead(ReadOnlySpan<byte> bytes, out PeerReadyPacket packet)
        {
            packet = default;
            if (bytes.Length != WireSize || !PacketHeader.TryReadFrom(bytes, out var header) ||
                header.PacketId != PacketType.PeerReady ||
                header.ChannelId is not (NetworkChannels.Currency or NetworkChannels.World))
                return false;

            var reader = new PacketReader(bytes);
            var candidate = Deserialize(ref reader);
            if (candidate.SaveInstance == Guid.Empty || (candidate.Sharing & ~SaveSharing.All) != 0)
                return false;

            packet = candidate;
            return true;
        }

        public static PeerReadyPacket Deserialize(ref PacketReader reader) => new()
        {
            Header = reader.ReadHeader(),
            SaveInstance = reader.ReadGuid(),
            Sharing = (SaveSharing)reader.ReadByte()
        };
    }
}
