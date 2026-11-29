using System.Globalization;
using Microsoft.UI.Xaml;

namespace Missum.App;

/// <summary>Localizes Missum-owned UI text for the language selected at startup.</summary>
internal static partial class NativeText
{
    internal static bool IsEnglish { get; private set; }
    internal static CultureInfo FormatCulture => IsEnglish ? CultureInfo.GetCultureInfo("en-US") : CultureInfo.CurrentCulture;

    internal static void Initialize(ResourceDictionary resources, string language)
    {
        IsEnglish = UsesEnglish(language);
        foreach (var (key, german, english) in XamlStrings)
            resources[key] = IsEnglish ? english : german;
    }

    internal static bool UsesEnglish(string? language) =>
        string.Equals(language, "en-US", StringComparison.OrdinalIgnoreCase);

    internal static string Get(string text) => IsEnglish ? GetEnglish(text) : text;

    internal static string Select(string german, string english) => IsEnglish ? english : german;

    internal static string Format(string german, string english, params object?[] arguments) =>
        string.Format(FormatCulture, Select(german, english), arguments);

    // Run details follow the status after two spaces. Localize the status and
    // keep model names, paths, and gateway details as supplied.
    internal static string Status(string text)
    {
        if (!IsEnglish) return text;
        var detailStart = text.IndexOf("  ", StringComparison.Ordinal);
        return detailStart == -1 ? GetEnglish(text) : GetEnglish(text[..detailStart]) + text[detailStart..];
    }

    private static string GetEnglish(string text) =>
        AdditionalEnglishStrings.TryGetValue(text, out var english) ? english
            : XamlEnglishStrings.Value.TryGetValue(text, out english) ? english : text;

    private static readonly Lazy<Dictionary<string, string>> XamlEnglishStrings = new(CreateXamlEnglishStrings);

    private static Dictionary<string, string> CreateXamlEnglishStrings() =>
        XamlStrings.ToDictionary(item => item.German, item => item.English, StringComparer.Ordinal);
}
