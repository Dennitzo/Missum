using System.Text.Json.Nodes;

namespace Missum.Core.Company;

/// <summary>
/// The only fixed part of the cockpit: generic primitives, symbols and semantic colors. Which views,
/// modules, sidebar areas and metrics exist is data in the company record, maintained by the model.
/// </summary>
public static class CompanyLayout
{
    public static IReadOnlyList<string> Primitives { get; } =
        ["kennzahl", "kennzahlreihe", "liste", "tabelle", "karten", "fortschritt", "status", "zeitleiste", "diagramm", "herkunft", "text", "aktionen"];

    public static IReadOnlyList<string> Colors { get; } = ["neutral", "gut", "warnung", "fehler", "vorschlag"];

    /// <summary>Symbol names map to Segoe Fluent glyphs in the native UI.</summary>
    public static IReadOnlyDictionary<string, string> Symbols { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ordner"] = "", ["globus"] = "", ["labor"] = "", ["schloss"] = "", ["buch"] = "",
        ["kette"] = "", ["diagramm"] = "", ["stern"] = "", ["rakete"] = "", ["werkzeug"] = "",
        ["dokument"] = "", ["person"] = "", ["idee"] = "", ["warenkorb"] = "", ["flagge"] = "",
        ["uhr"] = "", ["blitz"] = "", ["herz"] = "", ["code"] = "", ["bild"] = "",
        ["puzzle"] = "", ["tacho"] = "", ["posteingang"] = "", ["liste"] = "", ["raster"] = "",
        ["forschung"] = "", ["atom"] = "", ["paket"] = "", ["kamera"] = "", ["welle"] = "",
        ["ziel"] = "", ["entscheidung"] = "", ["warnung"] = "", ["haken"] = "", ["kalender"] = "",
    };

    public static IReadOnlyList<string> SafeActions { get; } = ["objekt_oeffnen", "sitzung_oeffnen", "herkunft", "ansicht_oeffnen", "webseite_oeffnen"];

    private static readonly string[] PresentationKeys =
        ["farbe", "symbol", "felder", "titel_feld", "untertitel_feld", "wert_feld", "chip_feld", "fortschritt_feld", "max_feld", "ziel", "einheit", "leer_text", "aktionen", "art"];

    /// <summary>Validates the merged module data. Throws a precise German message on the first problem.</summary>
    public static void ValidateModule(JsonObject data)
    {
        var type = Text(data, "typ") ?? throw new CompanyValidationException("Modul: typ fehlt.");
        if (!Primitives.Contains(type, StringComparer.Ordinal))
            throw new CompanyValidationException($"Modul: unbekannter typ „{type}“. Erlaubt: {string.Join(", ", Primitives)}.");
        var hasQuery = data["datenquelle"] is JsonObject;
        var hasMetric = !string.IsNullOrWhiteSpace(Text(data, "kennzahl"));
        switch (type)
        {
            case "text":
                if (string.IsNullOrWhiteSpace(Text(data, "inhalt")))
                    throw new CompanyValidationException("Modul vom typ text braucht das Feld inhalt.");
                break;
            case "herkunft":
                if (string.IsNullOrWhiteSpace(Text(data, "objekt")))
                    throw new CompanyValidationException("Modul vom typ herkunft braucht das Feld objekt (ID).");
                break;
            case "aktionen":
                break;
            case "diagramm":
            case "kennzahl":
            case "kennzahlreihe":
                if (!hasQuery && !hasMetric)
                    throw new CompanyValidationException($"Modul vom typ {type} braucht datenquelle oder kennzahl.");
                break;
            default:
                if (!hasQuery)
                    throw new CompanyValidationException($"Modul vom typ {type} braucht eine datenquelle.");
                break;
        }
        if (data["datenquelle"] is JsonObject query) CompanyQuery.Parse(query);
        if (data["darstellung"] is JsonObject presentation) ValidatePresentation(presentation);
        else if (data["darstellung"] is not null) throw new CompanyValidationException("Modul: darstellung muss ein JSON-Objekt sein.");
    }

    public static void ValidatePresentation(JsonObject presentation)
    {
        foreach (var (key, value) in presentation)
        {
            if (!PresentationKeys.Contains(key, StringComparer.Ordinal))
                throw new CompanyValidationException($"darstellung: unbekannter Schlüssel „{key}“. Erlaubt: {string.Join(", ", PresentationKeys)}.");
            if (key == "farbe" && (value is not JsonValue color || !color.TryGetValue<string>(out var colorText) || !Colors.Contains(colorText, StringComparer.Ordinal)))
                throw new CompanyValidationException($"darstellung.farbe muss eine Bedeutung sein: {string.Join(", ", Colors)}.");
            if (key == "symbol" && !IsSymbol(value))
                throw new CompanyValidationException($"darstellung.symbol unbekannt. Erlaubt: {string.Join(", ", Symbols.Keys)}.");
            if (key == "aktionen")
            {
                if (value is not JsonArray actions) throw new CompanyValidationException("darstellung.aktionen muss eine Liste sein.");
                foreach (var action in actions)
                {
                    if (action is not JsonValue item || !item.TryGetValue<string>(out var name) || !SafeActions.Contains(name, StringComparer.Ordinal))
                        throw new CompanyValidationException($"darstellung.aktionen erlaubt nur: {string.Join(", ", SafeActions)}.");
                }
            }
        }
    }

    public static bool IsSymbol(JsonNode? value) =>
        value is JsonValue symbol && symbol.TryGetValue<string>(out var name) && Symbols.ContainsKey(name);

    public static string Glyph(string? symbol, string fallback = "") =>
        symbol is not null && Symbols.TryGetValue(symbol, out var glyph) ? glyph : fallback;

    private static string? Text(JsonObject data, string name) =>
        data.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
