using System;
using System.Collections.Generic;
using System.Globalization;
using SilksongCoop.Core.Diagnostics;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.Diagnostics
{
    public class LogRedactorTests
    {
        [Fact]
        public void Redact_RoomCode_IsReplaced()
        {
            string line = "Hosting with code SK-A8B3-K9Q2-W1Z4-M4T7-N6P8-Q2R4-S5T6 please join";

            string result = LogRedactor.Redact(line);

            Assert.DoesNotContain("A8B3", result);
            Assert.Contains("SK-<redacted>", result);
            Assert.Contains("please join", result);
        }

        [Fact]
        public void Redact_GitHubToken_IsReplaced()
        {
            string line = "Authorization failed for ghp_abcdefghijklmnopqrstuvwxyz0123456789";

            string result = LogRedactor.Redact(line);

            Assert.DoesNotContain("ghp_", result);
            Assert.Contains("<redacted>", result);
            Assert.Contains("Authorization failed", result);
        }

        [Fact]
        public void Redact_BearerToken_IsReplaced()
        {
            string line = "header: Bearer eyJhbGciOiJIUzI1NiJ9.payload.signature";

            string result = LogRedactor.Redact(line);

            Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", result);
            Assert.Contains("<redacted>", result);
        }

        [Fact]
        public void Redact_OrdinaryLine_IsUnchanged()
        {
            const string line = "[Coop] Peer connected: Player#12345 latency 42 ms";

            Assert.Equal(line, LogRedactor.Redact(line));
        }

        [Fact]
        public void Redact_ShortRoomLikeText_IsNotMangled()
        {
            const string line = "SK-AB12 is not a full room code";

            Assert.Equal(line, LogRedactor.Redact(line));
        }

        [Fact]
        public void Redact_NullOrEmpty_ReturnsEmpty()
        {
            Assert.Equal(string.Empty, LogRedactor.Redact(null));
            Assert.Equal(string.Empty, LogRedactor.Redact(string.Empty));
        }

        [Fact]
        public void Redact_SteamId_IsReplaced()
        {
            string line = "peer steam id 76561198012345678 connected";
            string result = LogRedactor.Redact(line);
            Assert.DoesNotContain("76561198012345678", result);
            Assert.Contains("<steamid>", result);
        }

        [Fact]
        public void Redact_IpAddress_IsReplaced()
        {
            string line = "connecting to 192.168.1.42:7777";
            string result = LogRedactor.Redact(line);
            Assert.DoesNotContain("192.168.1.42", result);
            Assert.Contains("<ip>", result);
        }

        [Fact]
        public void Redact_ProfilePath_IsReplaced()
        {
            string line = @"save path C:\Users\Alice\AppData\Local\SilksongCoop\save.dat";
            string result = LogRedactor.Redact(line);
            Assert.DoesNotContain("Alice", result);
            Assert.Contains(@"<drive>:\Users\<user>", result);
        }

        [Fact]
        public void CollectPeerRedactionTargets_UdpSmallPeerIds_DoNotCorruptVersionDelaysOrCounters()
        {
            var literals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var smallIds = new HashSet<ulong>();
            LogRedactor.CollectPeerRedactionTargets(new NetworkPeerId(1, "Host"), isUdpTransport: true, literals, smallIds);
            LogRedactor.CollectPeerRedactionTargets(new NetworkPeerId(2, "Client"), isUdpTransport: true, literals, smallIds);

            var literalRegex = LogRedactor.BuildLiteralRegex(literals);
            var smallIdRegex = LogRedactor.BuildSmallPeerIdRegex(smallIds);

            string metadataLine = "version=4.0.1 mod 4.0.1 rtt=12ms delay=21.5ms sent=120 recv=21";
            Assert.Equal(metadataLine, LogRedactor.RedactLogLine(metadataLine, literalRegex, smallIdRegex));

            string peerFieldLine = "[LiteNetLibTransport] Rate limit exceeded for peer 1";
            string redactedPeerField = LogRedactor.RedactLogLine(peerFieldLine, literalRegex, smallIdRegex);
            Assert.DoesNotContain("peer 1", redactedPeerField);
            Assert.Contains("peer <redacted>", redactedPeerField);

            string connectLine = "[Coop] Peer disconnected: Client (2), reason: Timeout";
            string redactedConnect = LogRedactor.RedactLogLine(connectLine, literalRegex, smallIdRegex);
            Assert.DoesNotContain("(2)", redactedConnect);
            Assert.Contains("Client (<redacted>)", redactedConnect);
        }

        [Fact]
        public void ObservedPeers_RetainsDepartedSteamPlayerNameAndLobbyForRedaction()
        {
            var session = new CoopSessionState();
            var steamPeer = new NetworkPeerId(76561198012345678UL, "DepartedSteamFriend");
            session.SetConnected(steamPeer, SessionRole.Host);
            session.SteamLobbyId = 109775241234567890UL;
            session.RemoveRemotePeer(steamPeer);
            session.SetDisconnected(DisconnectReason.PeerDisconnected);

            Assert.Empty(session.RemotePeerIds);
            Assert.Empty(session.Peers.Peers);
            Assert.Null(session.SteamLobbyId);

            var literals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var smallIds = new HashSet<ulong>();
            foreach (var peer in session.ObservedPeers)
                LogRedactor.CollectPeerRedactionTargets(peer, isUdpTransport: false, literals, smallIds);
            foreach (ulong lobbyId in session.ObservedSteamLobbyIds)
                literals.Add(lobbyId.ToString(CultureInfo.InvariantCulture));

            var literalRegex = LogRedactor.BuildLiteralRegex(literals);
            var smallIdRegex = LogRedactor.BuildSmallPeerIdRegex(smallIds);

            string logLine = "[Coop] Peer disconnected: DepartedSteamFriend (76561198012345678), lobby=109775241234567890, reason: PeerDisconnected";
            string redacted = LogRedactor.RedactLogLine(logLine, literalRegex, smallIdRegex);

            Assert.DoesNotContain("DepartedSteamFriend", redacted);
            Assert.DoesNotContain("76561198012345678", redacted);
            Assert.DoesNotContain("109775241234567890", redacted);
        }

        [Theory]
        [InlineData("[Info :Silksong Co-op] [Coop] Peer connected: Retired (pilot) (76561198001234567)")]
        [InlineData("[Coop] Peer disconnected: Retired (pilot) (76561198001234567), reason: Timeout")]
        [InlineData("[HandshakeCoordinator] Initial currency-channel marker received from Retired (pilot).")]
        [InlineData("[RemotePlayerController] Animation library bound for peer Retired (pilot) (76561198001234567)")]
        public void ExportRedactsLegacySteamNamesWithoutPeerHistory(string line)
        {
            string redacted = LogRedactor.RedactLogLine(line, null, null);
            Assert.DoesNotContain("Retired", redacted);
            Assert.DoesNotContain("76561198001234567", redacted);
            Assert.EndsWith("<redacted>", redacted);
        }

        [Fact]
        public void NumericSteamDisplayName_IsRedactedInCurrencyJournalAndPeerLines_WithoutCorruptingCounters()
        {
            var literals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var smallIds = new HashSet<ulong>();
            var steamPeer = new NetworkPeerId(76561198012345678UL, "123456");
            LogRedactor.CollectPeerRedactionTargets(steamPeer, isUdpTransport: false, literals, smallIds);

            var literalRegex = LogRedactor.BuildLiteralRegex(literals);
            var smallIdRegex = LogRedactor.BuildSmallPeerIdRegex(smallIds);

            string exhausted = "[Coop] Currency journal exhausted for 123456 (76561198012345678).";
            string redactedExhausted = LogRedactor.RedactLogLine(exhausted, literalRegex, smallIdRegex);
            Assert.DoesNotContain("123456", redactedExhausted);
            Assert.DoesNotContain("76561198012345678", redactedExhausted);

            string warning = "[Coop] Currency journal for 123456 (76561198012345678) is at 75/100 unconfirmed transactions; the partner may have stopped confirming receipts.";
            string redactedWarning = LogRedactor.RedactLogLine(warning, literalRegex, smallIdRegex);
            Assert.DoesNotContain("123456", redactedWarning);
            Assert.DoesNotContain("76561198012345678", redactedWarning);
            Assert.Contains("75/100", redactedWarning);

            string arbitraryPeerLine = "[Custom] Action failed for 123456 (76561198012345678)";
            string redactedArbitrary = LogRedactor.RedactLogLine(arbitraryPeerLine, literalRegex, smallIdRegex);
            Assert.DoesNotContain("123456", redactedArbitrary);
            Assert.DoesNotContain("76561198012345678", redactedArbitrary);

            string statusLine = "Connected to 123456";
            Assert.DoesNotContain("123456", LogRedactor.RedactLogLine(statusLine, literalRegex, smallIdRegex));

            string legacyExhausted = LogRedactor.RedactLogLine(exhausted, null, null);
            Assert.DoesNotContain("123456", legacyExhausted);
            Assert.DoesNotContain("76561198012345678", legacyExhausted);

            string counterLine = "version=4.0.2 rtt=12ms sent=123456";
            Assert.Equal(counterLine, LogRedactor.RedactLogLine(counterLine, literalRegex, smallIdRegex));
        }

        [Fact]
        public void NumericSteamDisplayName_LeadingZerosAndZero_AreRedactedWithoutCorruptingProse()
        {
            var literals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var smallIds = new HashSet<ulong>();
            var contextualNumericNames = new HashSet<string>(StringComparer.Ordinal);
            LogRedactor.CollectPeerRedactionTargets(new NetworkPeerId(76561198012345678UL, "007"), false, literals, smallIds, contextualNumericNames);
            LogRedactor.CollectPeerRedactionTargets(new NetworkPeerId(76561198098765432UL, "0"), false, literals, smallIds, contextualNumericNames);

            var literalRegex = LogRedactor.BuildLiteralRegex(literals);
            var smallIdRegex = LogRedactor.BuildSmallPeerIdRegex(smallIds, contextualNumericNames);

            string agentLine = "[Custom] Action for 007 (76561198012345678)";
            string redactedAgent = LogRedactor.RedactLogLine(agentLine, literalRegex, smallIdRegex);
            Assert.DoesNotContain("007", redactedAgent);
            Assert.DoesNotContain("76561198012345678", redactedAgent);

            string zeroLine = "[Custom] Action for 0 (76561198098765432)";
            string redactedZero = LogRedactor.RedactLogLine(zeroLine, literalRegex, smallIdRegex);
            Assert.DoesNotContain(" 0 ", redactedZero);
            Assert.DoesNotContain("76561198098765432", redactedZero);

            Assert.DoesNotContain("007", LogRedactor.RedactLogLine("Connected to 007", literalRegex, smallIdRegex));
            Assert.Equal("Connected to <redacted>", LogRedactor.RedactLogLine("Connected to 0", literalRegex, smallIdRegex));

            string safeProse = "transition from 0 to 10 rtt=7ms sent=007 version=4.0.2";
            Assert.Equal(safeProse, LogRedactor.RedactLogLine(safeProse, literalRegex, smallIdRegex));
        }

        [Fact]
        public void Redact_ValidRoomCodeVariants_AreRedactedWhilePreservingAdjacentText()
        {
            string canonical = RoomCodeCodec.EncodeWithSecret("198.51.100.42", 7777);
            string bodyNoPrefix = canonical.Substring(3).Replace("-", string.Empty);
            string[] variants =
            {
                canonical,
                canonical.ToLowerInvariant(),
                "SK-" + bodyNoPrefix,
                "SK" + bodyNoPrefix,
                bodyNoPrefix,
                bodyNoPrefix.ToLowerInvariant(),
                canonical.Substring(3).Replace('-', ' ')
            };

            string secretTail = bodyNoPrefix.Substring(bodyNoPrefix.Length - 8);
            foreach (string variant in variants)
            {
                string line = $"[Coop] Previous room {variant} closed; host ready";
                string redacted = LogRedactor.RedactLogLine(line, null, null);

                Assert.DoesNotContain(secretTail, redacted, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(bodyNoPrefix.Substring(0, 8), redacted, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("[Coop] Previous room SK-<redacted> closed; host ready", redacted);
            }
        }

        [Fact]
        public void Redact_HistoricalRoomCode_PreservesFollowingWord()
        {
            string body = RoomCodeCodec.Encode("198.51.100.42", 7777).Substring(3).Replace("-", string.Empty);
            string historical = body + "01234567";
            Assert.True(RoomCodeCodec.TryCanonicalize(historical, out _));

            Assert.Equal("Previous room SK-<redacted> restored.",
                LogRedactor.Redact($"Previous room {historical} restored."));
        }
    }
}
