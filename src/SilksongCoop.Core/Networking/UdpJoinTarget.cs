using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace SilksongCoop.Core.Networking
{
    /// <summary>A validated UDP address or room code. Parsing never performs DNS.</summary>
    public sealed class UdpJoinTarget
    {
        private readonly IPAddress? _address;
        private readonly string _host;
        private readonly int _port;

        public string ConnectionAddress { get; }
        public string? RoomCode { get; }

        private UdpJoinTarget(string host, IPAddress? address, int port, string? roomCode = null)
        {
            _host = host;
            _address = address;
            _port = port;
            RoomCode = roomCode;
            ConnectionAddress = roomCode ?? $"{host}:{port}";
        }

        public static bool TryParse(string? input, int defaultPort, out UdpJoinTarget? target,
            out string? error, bool allowBareHostname = true)
        {
            target = null;
            error = "Invalid address or room code.";
            if (string.IsNullOrWhiteSpace(input)) return false;
            input = input!.Trim();

            if (RoomCodeCodec.IsDeprecatedCode(input))
            {
                error = "8-character room codes are deprecated due to weak security. " +
                    "Please use the 12-character code format (SK-XXXX-XXXX-XXXX).";
                return false;
            }

            if (RoomCodeCodec.TryCanonicalize(input, out string code))
            {
                if (!RoomCodeCodec.TryDecode(code, out var codeIp, out int codePort) || codePort == 0)
                    return false;

                target = new UdpJoinTarget(codeIp.ToString(), codeIp, codePort, code);
                error = null;
                return true;
            }

            int port = defaultPort;
            int separator = input.IndexOf(':');
            string host = input;
            if (separator >= 0)
            {
                if (!int.TryParse(input.Substring(separator + 1), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out port)) return false;
                host = input.Substring(0, separator).Trim();
            }
            else if (input.StartsWith("SK-", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (port < 1 || port > 65535) return false;
            if (IPAddress.TryParse(host, out var ip))
            {
                if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
                host = ip.ToString();
            }
            else
            {
                if ((!allowBareHostname && separator < 0) || Uri.CheckHostName(host) != UriHostNameType.Dns)
                    return false;
                host = host.ToLowerInvariant();
            }

            target = new UdpJoinTarget(host, ip, port);
            error = null;
            return true;
        }

        public async Task<IPEndPoint> ResolveAsync()
        {
            if (_address != null) return new IPEndPoint(_address, _port);

            // UDP uses an IPv4 socket. A dual-stack hostname can return IPv6 first.
            var addresses = await Dns.GetHostAddressesAsync(_host).ConfigureAwait(false);
            foreach (var address in addresses)
                if (address.AddressFamily == AddressFamily.InterNetwork)
                    return new IPEndPoint(address, _port);

            throw new SocketException((int)SocketError.HostNotFound);
        }
    }
}
