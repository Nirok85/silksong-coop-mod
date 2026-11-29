using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SilksongCoop.Core.Localization;
using Xunit;

namespace SilksongCoop.Tests.Localization
{
    public class LocTests
    {
        [Fact]
        public void Translate_English_ReturnsSource()
        {
            Assert.Equal("HOST", Loc.Translate(CoopLanguage.English, "HOST"));
        }

        [Fact]
        public void Translate_Russian_ReturnsTranslation()
        {
            Assert.Equal("ХОСТ", Loc.Translate(CoopLanguage.Russian, "HOST"));
        }

        [Fact]
        public void Translate_UnknownKey_FallsBackToEnglish()
        {
            const string key = "This key does not exist";

            Assert.Equal(key, Loc.Translate(CoopLanguage.Russian, key));
        }

        [Fact]
        public void Translate_FormatsPlaceholdersInBothLanguages()
        {
            Assert.Equal(
                "<b>Role:</b>  Host",
                Loc.Translate(CoopLanguage.English, "<b>Role:</b>  {0}", "Host"));
            Assert.Equal(
                "<b>Роль:</b>  Хост",
                Loc.Translate(CoopLanguage.Russian, "<b>Role:</b>  {0}", "Хост"));
        }

        [Fact]
        public void Translate_UsesInvariantCultureForNumbers()
        {
            // The UI passes formatted values (ms, Hz); a comma decimal separator from
            // the OS locale would make the diagnostics line harder to read.
            Assert.Equal(
                "Interp 50.0 ms",
                Loc.Translate(CoopLanguage.English, "Interp {0:F1} ms", 50.0));
        }

        [Fact]
        public void Translate_ExtraArguments_AreIgnored()
        {
            // A translation without placeholders must tolerate a caller that passes
            // formatting arguments; string.Format ignores extras instead of throwing.
            Assert.Equal(
                "ХОСТ",
                Loc.Translate(CoopLanguage.Russian, "HOST", 1));
        }

        [Fact]
        public void Translate_NullOrEmpty_ReturnsEmpty()
        {
            Assert.Equal(string.Empty, Loc.Translate(CoopLanguage.English, null));
            Assert.Equal(string.Empty, Loc.Translate(CoopLanguage.Russian, string.Empty));
        }

        [Fact]
        public void Resolve_Auto_UsesSystemLanguage()
        {
            Assert.Equal(CoopLanguage.Russian, Loc.Resolve(CoopLanguage.Auto, systemIsRussian: true));
            Assert.Equal(CoopLanguage.English, Loc.Resolve(CoopLanguage.Auto, systemIsRussian: false));
        }

        [Fact]
        public void Resolve_ExplicitChoice_OverridesSystemLanguage()
        {
            Assert.Equal(CoopLanguage.English, Loc.Resolve(CoopLanguage.English, systemIsRussian: true));
            Assert.Equal(CoopLanguage.Russian, Loc.Resolve(CoopLanguage.Russian, systemIsRussian: false));
        }

        [Fact]
        public void EmbeddedCatalog_HasUniqueKeysAndCompatiblePlaceholders()
        {
            using var stream = typeof(Loc).Assembly.GetManifestResourceStream(Loc.RussianResourceName);
            Assert.NotNull(stream);
            var entries = XDocument.Load(stream!).Root!.Elements("text").ToArray();
            Assert.NotEmpty(entries);
            var keys = entries.Select(entry => (string?)entry.Attribute("key")).ToArray();
            Assert.Equal(keys.Length, keys.Distinct().Count());

            foreach (var entry in entries)
            {
                var key = (string?)entry.Attribute("key");
                Assert.False(string.IsNullOrWhiteSpace(key));
                Assert.False(string.IsNullOrWhiteSpace(entry.Value));
                Assert.Equal(entry.Value, Loc.Translate(CoopLanguage.Russian, key));
                Assert.Equal(CompositeFormat.Parse(key!).MinimumArgumentCount,
                    CompositeFormat.Parse(entry.Value).MinimumArgumentCount);

                var expected = FormatItems(key!);
                // This previously shipped translation intentionally shows fractional seconds.
                if (key == "Disconnected. Reconnecting in {0}s...")
                    expected = new[] { "0:0.#" };
                Assert.Equal(expected, FormatItems(entry.Value));
            }
        }

        private static string[] FormatItems(string template) =>
            Regex.Matches(template, @"(?<!\{)\{\s*(\d+)(?:\s*,\s*-?\d+)?(?::([^}]*))?\}(?!\})")
                .Select(match => match.Groups[1].Value + ":" + match.Groups[2].Value)
                .OrderBy(item => item, System.StringComparer.Ordinal)
                .ToArray();

        [Fact]
        public void InvalidTranslationFormat_UsesFormattedEnglish()
        {
            Assert.Equal("Connected to Partner",
                Loc.FormatWithFallback("Подключение {1}", "Connected to {0}", true, "Partner"));
        }

        [Fact]
        public void SetLanguage_ChangesCurrentTranslation()
        {
            Loc.SetLanguage(CoopLanguage.Russian, systemIsRussian: false);
            Assert.Equal("СТАТУС", Loc.T("STATUS"));

            Loc.SetLanguage(CoopLanguage.English, systemIsRussian: true);
            Assert.Equal("STATUS", Loc.T("STATUS"));
        }

        [Fact]
        public void Translate_RussianUdpRoomLabels_AreTranslated()
        {
            Assert.Equal("СОЗДАТЬ КОМНАТУ UDP", Loc.Translate(CoopLanguage.Russian, "HOST  UDP  (Room Code)"));
            Assert.Equal(
                "Лучше всего работает через Radmin VPN или локальную сеть. Передайте напарнику полный код комнаты.",
                Loc.Translate(CoopLanguage.Russian, "Best with Radmin VPN or LAN. Share the full room code with your partner."));
            Assert.Equal("Код комнаты", Loc.Translate(CoopLanguage.Russian, "Room Code"));
        }
    }
}
