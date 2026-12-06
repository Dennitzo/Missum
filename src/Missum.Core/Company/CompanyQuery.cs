using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.Core.Company;

public sealed record CompanyQueryFilter(string Field, string Op, JsonNode? Value);

/// <summary>
/// Declarative, read-only query over the company record. Modules and metrics use it instead of SQL.
/// Example: {"quelle":"aufgabe","filter":[{"feld":"status","op":"ist","wert":"offen"}],"gruppe":"rang","mass":"anzahl","sortierung":"-rang","limit":8}
/// </summary>
public sealed record CompanyQuery(
    string Source,
    IReadOnlyList<CompanyQueryFilter> Filters,
    string? Group,
    string Measure,
    string? MeasureField,
    string? Sort,
    bool Descending,
    int Limit,
    bool IncludeArchived,
    string? MetricId,
    int Days)
{
    public const string JournalSource = "journal";
    public const string MetricHistorySource = "kennzahl_verlauf";
    public const int MaximumLimit = 50;

    public static IReadOnlyList<string> SystemFields { get; } = ["id", "status", "titel", "erstellt", "geaendert", "erstellt_von"];
    public static IReadOnlyList<string> JournalFields { get; } = ["seq", "zeit", "akteur", "rolle", "objekt", "objektart", "operation", "begruendung"];
    public static IReadOnlyList<string> Operators { get; } = ["ist", "nicht", "enthaelt", "groesser", "kleiner", "in", "leer", "nicht_leer", "letzte_tage"];
    public static IReadOnlyList<string> Measures { get; } = ["liste", "anzahl", "summe", "mittel", "max", "min"];

    public bool IsAggregate => Measure != "liste";

    public static CompanyQuery Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json) is JsonObject value ? Parse(value) : throw new CompanyValidationException("Die Abfrage muss ein JSON-Objekt sein.");
        }
        catch (JsonException exception)
        {
            throw new CompanyValidationException("Die Abfrage ist kein gültiges JSON: " + exception.Message);
        }
    }

    public static CompanyQuery Parse(JsonObject json)
    {
        foreach (var key in json.Select(static item => item.Key))
        {
            if (key is not ("quelle" or "filter" or "gruppe" or "mass" or "mass_feld" or "sortierung" or "limit" or "archivierte" or "kennzahl" or "tage"))
                throw new CompanyValidationException($"Abfrage: unbekannter Schlüssel „{key}“. Erlaubt: quelle, filter, gruppe, mass, mass_feld, sortierung, limit, archivierte, kennzahl, tage.");
        }
        var source = Text(json, "quelle")?.Trim().ToLowerInvariant()
            ?? throw new CompanyValidationException("Abfrage: quelle fehlt (Objektart, journal oder kennzahl_verlauf).");
        var spec = source is JournalSource or MetricHistorySource ? null : CompanyKinds.Require(source);
        var fields = FieldsFor(source, spec);

        var filters = new List<CompanyQueryFilter>();
        if (json["filter"] is JsonArray array)
        {
            if (array.Count > 8) throw new CompanyValidationException("Abfrage: höchstens 8 Filter.");
            foreach (var node in array)
            {
                if (node is not JsonObject filter) throw new CompanyValidationException("Abfrage: jeder Filter ist ein Objekt mit feld, op und wert.");
                var field = Text(filter, "feld") ?? throw new CompanyValidationException("Filter: feld fehlt.");
                var op = Text(filter, "op") ?? "ist";
                if (!fields.Contains(field, StringComparer.Ordinal))
                    throw new CompanyValidationException($"Filter: Feld „{field}“ gibt es bei {source} nicht. Erlaubt: {string.Join(", ", fields)}.");
                if (!Operators.Contains(op, StringComparer.Ordinal))
                    throw new CompanyValidationException($"Filter: op „{op}“ unbekannt. Erlaubt: {string.Join(", ", Operators)}.");
                var value = filter["wert"]?.DeepClone();
                if (op is not ("leer" or "nicht_leer") && value is null)
                    throw new CompanyValidationException($"Filter auf {field}: wert fehlt.");
                if (op == "in" && value is not JsonArray)
                    throw new CompanyValidationException($"Filter auf {field}: op in braucht eine Liste als wert.");
                if (op == "letzte_tage" && (!CompanyValidation.TryGetNumber(value, out var count) || count is < 1 or > 3650))
                    throw new CompanyValidationException($"Filter auf {field}: op letzte_tage braucht eine Zahl 1–3650.");
                filters.Add(new CompanyQueryFilter(field, op, value));
            }
        }
        else if (json["filter"] is not null) throw new CompanyValidationException("Abfrage: filter muss eine Liste sein.");

        var group = Text(json, "gruppe");
        if (group is not null && !fields.Contains(group, StringComparer.Ordinal))
            throw new CompanyValidationException($"Abfrage: gruppe „{group}“ gibt es bei {source} nicht.");
        var measure = Text(json, "mass") ?? (group is null ? "liste" : "anzahl");
        if (!Measures.Contains(measure, StringComparer.Ordinal))
            throw new CompanyValidationException($"Abfrage: mass „{measure}“ unbekannt. Erlaubt: {string.Join(", ", Measures)}.");
        var measureField = Text(json, "mass_feld");
        if (measure is "summe" or "mittel" or "max" or "min")
        {
            if (measureField is null || !fields.Contains(measureField, StringComparer.Ordinal))
                throw new CompanyValidationException($"Abfrage: mass {measure} braucht ein gültiges mass_feld.");
            if (spec?.Field(measureField) is { } numeric && numeric.Type is not (CompanyFieldType.Number or CompanyFieldType.WholeNumber))
                throw new CompanyValidationException($"Abfrage: mass_feld {measureField} ist keine Zahl.");
        }
        if (group is not null && measure == "liste")
            throw new CompanyValidationException("Abfrage: gruppe braucht ein mass wie anzahl oder summe.");

        var sort = Text(json, "sortierung");
        var descending = false;
        if (sort is not null)
        {
            descending = sort.StartsWith('-');
            sort = sort.TrimStart('-', '+');
            var sortable = group is null ? fields : [group, "gruppe", "wert"];
            if (!sortable.Contains(sort, StringComparer.Ordinal))
                throw new CompanyValidationException($"Abfrage: sortierung „{sort}“ nicht möglich. Erlaubt: {string.Join(", ", sortable)}.");
        }
        var limit = Integer(json, "limit") ?? 10;
        if (limit is < 1 or > MaximumLimit) throw new CompanyValidationException($"Abfrage: limit muss zwischen 1 und {MaximumLimit} liegen.");
        var metric = Text(json, "kennzahl");
        var days = Integer(json, "tage") ?? 30;
        if (source == MetricHistorySource)
        {
            if (string.IsNullOrWhiteSpace(metric)) throw new CompanyValidationException("Abfrage kennzahl_verlauf braucht kennzahl (ID).");
            if (days is < 1 or > 3650) throw new CompanyValidationException("Abfrage kennzahl_verlauf: tage 1–3650.");
        }
        var archived = json["archivierte"] is JsonValue flag && flag.TryGetValue<bool>(out var include) && include;
        return new CompanyQuery(source, filters, group, measure, measureField, sort, descending, limit, archived, metric, days);
    }

    public static IReadOnlyList<string> FieldsFor(string source, CompanyKindSpec? spec) => source switch
    {
        JournalSource => JournalFields,
        MetricHistorySource => ["tag", "wert"],
        _ => [.. SystemFields, .. spec!.Fields.Select(static field => field.Name)],
    };

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["quelle"] = Source };
        if (Filters.Count > 0)
            json["filter"] = new JsonArray([.. Filters.Select(static filter => (JsonNode)new JsonObject { ["feld"] = filter.Field, ["op"] = filter.Op, ["wert"] = filter.Value?.DeepClone() })]);
        if (Group is not null) json["gruppe"] = Group;
        json["mass"] = Measure;
        if (MeasureField is not null) json["mass_feld"] = MeasureField;
        if (Sort is not null) json["sortierung"] = (Descending ? "-" : string.Empty) + Sort;
        json["limit"] = Limit;
        if (IncludeArchived) json["archivierte"] = true;
        if (MetricId is not null) { json["kennzahl"] = MetricId; json["tage"] = Days; }
        return json;
    }

    private static string? Text(JsonObject json, string name) =>
        json.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    private static int? Integer(JsonObject json, string name)
    {
        if (!json.TryGetPropertyValue(name, out var node) || node is not JsonValue value) return null;
        if (CompanyValidation.TryGetNumber(value, out var number)) return (int)number;
        return value.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }
}

public sealed record CompanyQueryResult(IReadOnlyList<string> Columns, IReadOnlyList<JsonObject> Rows, double? Value);
