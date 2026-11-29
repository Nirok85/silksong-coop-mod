using SilksongCoop.Core.Networking;
using SilksongCoop.Mod.Networking;

namespace SilksongCoop.Mod.Services
{
    public class TransportService : ITransportService
    {
        public INetworkTransport? ActiveTransport { get; private set; }
        public LiteNetLibTransport? UdpTransport { get; private set; }
        public SteamP2PTransport? SteamTransport { get; private set; }

        public TransportService(LiteNetLibTransport? udpTransport, SteamP2PTransport? steamTransport)
        {
            UdpTransport = udpTransport;
            SteamTransport = steamTransport;
            ActiveTransport = (INetworkTransport?)udpTransport ?? steamTransport;
        }

        public void SetActiveTransport(INetworkTransport transport)
        {
            if (transport == null) return;
            ActiveTransport = transport;
        }
    }
}
