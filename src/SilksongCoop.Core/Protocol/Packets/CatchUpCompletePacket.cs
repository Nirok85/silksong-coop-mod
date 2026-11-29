using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Marks the end of initial catch-up traffic on an ordered channel. In v14 the
    /// sender queues one marker each on Currency, Death and World. The receiver waits
    /// for all three markers for the same save instance before declaring the peer ready.
    /// </summary>
    public struct CatchUpCompletePacket : IPacket
    {
        public PacketHeader Header;

        /// <summary>
        /// The PeerReady save-instance token this catch-up belongs to. A marker for an
        /// older (already replaced) session instance is discarded by the receiver.
        /// </summary>
        public Guid SaveInstance;

        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteGuid(SaveInstance);
        }
    }
}
