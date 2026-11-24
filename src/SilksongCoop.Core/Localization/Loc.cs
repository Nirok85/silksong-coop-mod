using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace SilksongCoop.Core.Localization
{
    /// <summary>
    /// UI language selected by the user. <see cref="Auto"/> follows the operating
    /// system language at startup.
    /// </summary>
    public enum CoopLanguage
    {
        Auto,
        English,
        Russian
    }

    /// <summary>
    /// Small English-to-Russian lookup used by the in-game UI. The English source
    /// string is the key, so a missing translation falls back to readable English
    /// instead of a placeholder or an exception. Lives in Core so the translation
    /// rules can be unit-tested without Unity or BepInEx.
    /// </summary>
    public static class Loc
    {
        /// <summary>
        /// The language currently used by <see cref="T(string)"/>. Set once at startup
        /// and when the user changes it from the settings tab.
        /// </summary>
        public static CoopLanguage Current { get; private set; } = CoopLanguage.English;

        /// <summary>
        /// Resolves <see cref="CoopLanguage.Auto"/> against the OS language.
        /// </summary>
        public static CoopLanguage Resolve(CoopLanguage requested, bool systemIsRussian)
        {
            if (requested != CoopLanguage.Auto) return requested;
            return systemIsRussian ? CoopLanguage.Russian : CoopLanguage.English;
        }

        /// <summary>
        /// Applies the selected language to the UI.
        /// </summary>
        public static void SetLanguage(CoopLanguage requested, bool systemIsRussian)
        {
            Current = Resolve(requested, systemIsRussian);
        }

        /// <summary>
        /// Returns the translation for <paramref name="english"/> in the current language.
        /// </summary>
        public static string T(string english) => Translate(Current, english);

        /// <summary>
        /// Returns the formatted translation for <paramref name="english"/>. The
        /// translation keeps the same <c>{0}</c>-style placeholders as the source text.
        /// </summary>
        public static string T(string english, params object[] args) => Translate(Current, english, args);

        /// <summary>
        /// Pure translation helper. Unknown keys and unsupported languages return the
        /// English source, so partially translated builds remain usable.
        /// </summary>
        public static string Translate(CoopLanguage language, string? english, params object[]? args)
        {
            if (string.IsNullOrEmpty(english)) return string.Empty;

            string template = english!;
            bool isTranslated = false;
            if (language == CoopLanguage.Russian && Russian.Value.TryGetValue(template, out string? translated))
            {
                template = translated;
                isTranslated = true;
            }

            return FormatWithFallback(template, english!, isTranslated, args);
        }

        /// <summary>
        /// Formats a template with arguments, falling back to formatting the English source
        /// if the translated template throws FormatException. If English formatting also fails,
        /// returns the raw unformatted English source.
        /// </summary>
        public static string FormatWithFallback(string template, string english, bool isTranslated, params object[]? args)
        {
            if (args == null || args.Length == 0) return template;

            try
            {
                return string.Format(CultureInfo.InvariantCulture, template, args);
            }
            catch (FormatException)
            {
                // On FormatException when formatting translated strings with args,
                // attempt to format the English template with args before falling back.
                if (isTranslated)
                {
                    try
                    {
                        return string.Format(CultureInfo.InvariantCulture, english, args);
                    }
                    catch (FormatException)
                    {
                        return english;
                    }
                }

                // A malformed English template returns unformatted English source
                return english;
            }
        }

        internal const string RussianResourceName = "SilksongCoop.Core.Localization.Strings.ru.xml";

        private static readonly Lazy<Dictionary<string, string>> Russian =
            new Lazy<Dictionary<string, string>>(LoadRussian);

        private static Dictionary<string, string> LoadRussian()
        {
            var translations = new Dictionary<string, string>(StringComparer.Ordinal);
            using var stream = typeof(Loc).Assembly.GetManifestResourceStream(RussianResourceName);
            if (stream == null) return translations;

            try
            {
                var document = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
                if (document.Root?.Name != "translations") return translations;

                foreach (var entry in document.Root.Elements("text"))
                {
                    var key = (string?)entry.Attribute("key");
                    if (!string.IsNullOrEmpty(key) && !string.IsNullOrWhiteSpace(entry.Value))
                        translations.TryAdd(key, entry.Value);
                }
            }
            catch (XmlException)
            {
                // A malformed catalog leaves the English source available.
                translations.Clear();
            }

            return translations;
        }
    }
}
