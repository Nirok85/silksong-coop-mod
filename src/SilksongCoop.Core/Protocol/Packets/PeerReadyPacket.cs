using System;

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

        public static PeerReadyPacket Deserialize(ref PacketReader reader) => new()
        {
            Header = reader.ReadHeader(),
            SaveInstance = reader.ReadGuid(),
            Sharing = (SaveSharing)reader.ReadByte()
        };
    }
}
