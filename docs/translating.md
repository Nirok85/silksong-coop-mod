# Translating the UI

The English text passed to `Loc.T` is the lookup key and the default language.
The Russian catalog is `src/SilksongCoop.Core/Localization/Strings.ru.xml`.
The build embeds it in `SilksongCoop.Core.dll`.

1. Copy the catalog for a new language and update its `language` attribute.
2. Keep each `key` exactly as written in the English UI. Use unique keys.
   Translate the element text. Retain format items such as `{0:F1}` and
   escape XML markup such as `<b>` as `&lt;b&gt;`.
3. Declare the catalog as an embedded resource with a fixed `LogicalName` and `WithCulture="false"` so it stays in Core.
   Add the language to `CoopLanguage`, `Loc` and the language selector.
4. Extend the catalog validation in `LocTests`, then check the F10 menu and
   HUD with the packaged DLLs.

An omitted translation uses the English text. Leave the entry out until its
translation is ready.
