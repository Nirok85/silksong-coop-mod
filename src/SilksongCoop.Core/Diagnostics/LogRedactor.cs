using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using SilksongCoop.Core.Networking;

namespace SilksongCoop.Core.Diagnostics
{
    /// <summary>
    /// Removes secrets from text that is about to leave the machine (for example, a
    /// diagnostics bundle attached to a bug report). Kept in Core so the rules are
    /// unit-testable without Unity or BepInEx.
    /// </summary>
    public static class LogRedactor
    {
        // Room codes are the join secret on the UDP path. Codes are grouped in blocks of
        // four characters; a shorter match is left alone so ordinary text is not mangled.
        private static readonly Regex RoomCodePattern =
            new Regex(@"SK-[A-Z0-9]{4}(?:-[A-Z0-9]{4}){2,}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // Lookahead preserves overlapping candidates. Allow spaces between four-character
        // groups without extending a complete code into a following prose word.
        private static readonly Regex[] RoomCodeCandidates = new[] { 28, 20, 12 }
            .Select(n => new Regex(
                @"(?<![A-Z0-9])(?=(?<code>(?:SK[-\s]*)?(?:" +
                @"(?:[A-Z0-9]-*){" + (n - 1) + @"}[A-Z0-9]|" +
                @"[A-Z0-9]{4}(?:[-\s]+[A-Z0-9]{4}){" + (n / 4 - 1) + @"}))(?![A-Z0-9]))",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100)))
            .ToArray();

        // Defence in depth: no token belongs in a game log, but redact common formats so a
        // previously leaked value cannot be re-published through a diagnostics bundle.
        private static readonly Regex CredentialPattern =
            new Regex(
                @"(gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|Bearer\s+[A-Za-z0-9\-\._~\+\/]{20,})",
                RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // Steam64 identifiers are 17 digits and identify a player; never publish them.
        private static readonly Regex SteamIdPattern =
            new Regex(@"\b\d{17}\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // Older builds logged Steam display names directly. Match their log templates so
        // exported lines remain safe after the peer has left or been evicted from history.
        private static readonly Regex LegacySteamPeerPattern = new Regex(
            @"(\[HandshakeCoordinator\] Initial currency-channel marker received from ).*$" +
            @"|(\[Coop\] Peer (?:connected|disconnected): " +
            @"|\[HandshakeCoordinator\] Cannot resume wallet sync for " +
            @"|\[IncomingPacketRouter\] Error processing packet from " +
            @"|\[RemotePlayerController\] (?:Update error for|Animation library bound for|Sprite collection set for) peer " +
            @"|\[RemoteHornetSpawner\] SpawnRemotePlayer error for peer " +
            @"|\[NetworkOrchestrator\] Transform send refused for peer ).* \([0-9]{17}\).*$" +
            @"|(\[Coop\] Currency journal (?:exhausted )?for )[^\r\n]*? \([0-9]{17}\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

        // IPv4 addresses can identify a peer's network; redact them.
        private static readonly Regex IpPattern =
            new Regex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // Local profile paths contain the OS user name; redact the user segment.
        private static readonly Regex ProfilePathPattern =
            new Regex(@"[A-Za-z]:\\Users\\[^\\]+", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static string HideRoomCodes(string value)
        {
            var spans = new List<(int Start, int End)>();
            try
            {
                foreach (var pattern in RoomCodeCandidates)
                {
                    foreach (Match m in pattern.Matches(value))
                    {
                        var code = m.Groups["code"];
                        if (RoomCodeCodec.TryCanonicalize(code.Value, out _))
                            spans.Add((code.Index, code.Index + code.Length));
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return "<redacted: scan timeout>";
            }

            if (spans.Count == 0)
                return RoomCodePattern.Replace(value, "SK-<redacted>");

            var text = new StringBuilder(value.Length);
            int end = 0;
            foreach (var span in spans.OrderBy(s => s.Start).ThenByDescending(s => s.End))
            {
                if (span.End <= end) continue;
                if (span.Start >= end)
                    text.Append(value, end, span.Start - end).Append("SK-<redacted>");
                end = span.End;
            }
            text.Append(value, end, value.Length - end);
            return RoomCodePattern.Replace(text.ToString(), "SK-<redacted>");
        }

        /// <summary>
        /// Returns the input with room codes, credential-shaped strings, Steam IDs, IP
        /// addresses and local profile paths replaced.
        /// </summary>
        public static string Redact(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;

            string result = HideRoomCodes(value!);
            result = CredentialPattern.Replace(result, "<redacted>");
            result = SteamIdPattern.Replace(result, "<steamid>");
            result = IpPattern.Replace(result, "<ip>");
            return ProfilePathPattern.Replace(result, @"<drive>:\Users\<user>");
        }

        /// <summary>
        /// Returns true if <paramref name="value"/> consists solely of ASCII digits.
        /// Purely numeric peer labels (such as UDP slot IDs 1 or 2) must not be added to an
        /// unanchored substring redaction pattern because they would corrupt versions and counters.
        /// </summary>
        public static bool IsNumericOnly(string? value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] < '0' || value[i] > '9') return false;
            }
            return true;
        }

        /// <summary>
        /// Splits a peer identity into safe global literal targets (personal names, 64-bit Steam IDs)
        /// and contextual small peer IDs (such as UDP peer 1 or 2).
        /// </summary>
        public static void CollectPeerRedactionTargets(
            NetworkPeerId peer,
            bool isUdpTransport,
            ISet<string> literalTargets,
            ISet<ulong> smallPeerIds)
            => CollectPeerRedactionTargets(peer, isUdpTransport, literalTargets, smallPeerIds, contextualNumericNames: null);

        /// <summary>
        /// Splits a peer identity into safe global literal targets (personal names, 64-bit Steam IDs),
        /// contextual small peer IDs, and verbatim numeric display names (preserving leading zeros and "0").
        /// </summary>
        public static void CollectPeerRedactionTargets(
            NetworkPeerId peer,
            bool isUdpTransport,
            ISet<string> literalTargets,
            ISet<ulong> smallPeerIds,
            ISet<string>? contextualNumericNames)
        {
            if (literalTargets == null) throw new ArgumentNullException(nameof(literalTargets));
            if (smallPeerIds == null) throw new ArgumentNullException(nameof(smallPeerIds));

            bool isBuiltInUdpLabel = string.Equals(peer.DisplayName, "Host", StringComparison.Ordinal) ||
                                     string.Equals(peer.DisplayName, "Client", StringComparison.Ordinal);
            bool skipBuiltInLabel = isBuiltInUdpLabel && (isUdpTransport || peer.Value < 1_000_000UL);
            if (!string.IsNullOrWhiteSpace(peer.DisplayName) && !skipBuiltInLabel)
            {
                if (!IsNumericOnly(peer.DisplayName))
                {
                    literalTargets.Add(peer.DisplayName);
                }
                else if (contextualNumericNames != null)
                {
                    contextualNumericNames.Add(peer.DisplayName);
                }
                else if (ulong.TryParse(peer.DisplayName, NumberStyles.None, CultureInfo.InvariantCulture, out ulong numericName) &&
                         numericName != 0)
                {
                    smallPeerIds.Add(numericName);
                }
            }

            if (peer.Value >= 1_000_000UL)
            {
                literalTargets.Add(peer.Value.ToString(CultureInfo.InvariantCulture));
            }
            else if (peer.Value != 0)
            {
                smallPeerIds.Add(peer.Value);
            }
        }

        public static Regex? BuildLiteralRegex(IEnumerable<string> literalTargets)
        {
            var ordered = literalTargets
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(value => value.Length)
                .ToList();
            if (ordered.Count == 0) return null;

            return new Regex(
                string.Join("|", ordered.ConvertAll(Regex.Escape)),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100));
        }

        public static Regex? BuildSmallPeerIdRegex(
            IReadOnlyCollection<ulong> smallPeerIds,
            IReadOnlyCollection<string>? contextualNumericNames = null)
        {
            var tokens = new HashSet<string>(StringComparer.Ordinal);
            if (smallPeerIds != null)
            {
                foreach (ulong id in smallPeerIds)
                {
                    if (id != 0)
                        tokens.Add(id.ToString(CultureInfo.InvariantCulture));
                }
            }
            if (contextualNumericNames != null)
            {
                foreach (string name in contextualNumericNames)
                {
                    if (!string.IsNullOrWhiteSpace(name) && IsNumericOnly(name))
                        tokens.Add(name);
                }
            }

            if (tokens.Count == 0) return null;

            var orderedAll = tokens
                .OrderByDescending(v => v.Length)
                .ThenByDescending(v => v, StringComparer.Ordinal)
                .Select(Regex.Escape)
                .ToList();
            string safeAlternation = string.Join("|", orderedAll);

            var orderedFromTo = tokens
                .Where(v => !string.Equals(v, "0", StringComparison.Ordinal))
                .OrderByDescending(v => v.Length)
                .ThenByDescending(v => v, StringComparer.Ordinal)
                .Select(Regex.Escape)
                .ToList();

            string pattern =
                $@"(?<=\bpeer\s+(?:id\s+)?)(?:{safeAlternation})\b" +
                $@"|(?<=\bpeer[=:]\s*)(?:{safeAlternation})\b" +
                $@"|(?<=(?:\bConnected to|Player left:)\s+)(?:{safeAlternation})\b" +
                $@"|(?<!\d)(?:{safeAlternation})(?=\s*\((?:[0-9]+|<redacted>|<steamid>)\))" +
                $@"|(?<=\b(?:Host|Client)\s*\()(?:{safeAlternation})(?=\))";
            if (orderedFromTo.Count > 0)
            {
                string fromToAlternation = string.Join("|", orderedFromTo);
                pattern += $@"|(?<=\b(?:from|to)\s+(?:id\s+)?)(?:{fromToAlternation})\b";
            }
            return new Regex(
                pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100));
        }

        public static string RedactLogLine(string? line, Regex? literalPattern, Regex? smallPeerIdPattern)
        {
            if (string.IsNullOrEmpty(line)) return string.Empty;

            string sanitized = LegacySteamPeerPattern.Replace(line!, "$1$2$3<redacted>");
            sanitized = literalPattern?.Replace(sanitized, "<redacted>") ?? sanitized;
            if (smallPeerIdPattern != null)
            {
                sanitized = smallPeerIdPattern.Replace(sanitized, "<redacted>");
            }
            return Redact(sanitized);
        }
    }
}
