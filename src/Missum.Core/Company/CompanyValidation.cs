using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.Core.Company;

public static class CompanyHashing
{
    private static readonly JsonWriterOptions WriterOptions = new() { Indented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Canonical JSON: object keys sorted ordinally, no whitespace. Used for every journal hash.</summary>
    public static string Canonical(JsonNode? node)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions)) Write(writer, node);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void Write(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var (key, value) in obj.OrderBy(static item => item.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(key);
                    Write(writer, value);
                }
                writer.WriteEndObject();
                break;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var item in array) Write(writer, item);
                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }
}

/// <summary>Validates writes against <see cref="CompanyKinds"/>. Pure: references are resolved through a callback.</summary>
public static class CompanyValidation
{
    public const int MaximumTitleLength = 200;
    public const int MaximumDataCharacters = 64_000;

    /// <summary>Reads a JSON number regardless of the CLR type behind an in-memory <see cref="JsonValue"/>.</summary>
    public static bool TryGetNumber(JsonNode? node, out double number)
    {
        number = 0;
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number) return false;
        return double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    private static readonly Dictionary<string, string> ReferenceKinds = new(StringComparer.Ordinal)
    {
        ["vorhaben"] = CompanyKinds.Vorhaben, ["weisung"] = CompanyKinds.Weisung, ["entscheidung"] = CompanyKinds.Entscheidung,
        ["bereich"] = CompanyKinds.Bereich, ["sparte"] = CompanyKinds.Sparte, ["ansicht"] = CompanyKinds.Ansicht, ["fortsetzung_von"] = CompanyKinds.Aufgabe,
        ["kennzahl"] = CompanyKinds.Kennzahl, ["aufgabe"] = CompanyKinds.Aufgabe, ["inhalt"] = CompanyKinds.Inhalt, ["quelle"] = CompanyKinds.Quelle,
    };

    private static readonly string[] OwnerControlledLayoutFields = ["ansicht", "position", "spalten", "reihenfolge", "gruppe"];

    public static string ValidateTitle(string? title)
    {
        var value = title?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > MaximumTitleLength || value.Any(char.IsControl))
            throw new CompanyValidationException($"Titel muss 1–{MaximumTitleLength} Zeichen ohne Steuerzeichen haben.");
        return value;
    }

    /// <summary>Validates a create request and returns the normalized data and status.</summary>
    public static (JsonObject Data, string Status, string Title) ValidateCreate(
        CompanyCreateRequest request, CompanyActor actor, Func<string, CompanyObject?> resolve)
    {
        var spec = CompanyKinds.Require(request.Kind);
        if ((spec.CreateWriters & actor.AsWriter) == 0)
        {
            var hint = actor.Class == CompanyActorClass.Model ? " Das Modell kann sie über company.ask als Vorschlag einreichen." : string.Empty;
            throw new CompanyValidationException($"{spec.Title} darf nicht von {actor.Display} angelegt werden.{hint}");
        }
        var title = ValidateTitle(request.Title);
        var status = request.Status?.Trim() ?? spec.InitialStatus;
        if (!spec.Transitions.ContainsKey(status))
            throw new CompanyValidationException($"{spec.Title}: Status „{status}“ unbekannt. Erlaubt: {string.Join(", ", spec.Statuses)}.");
        if (actor.Class == CompanyActorClass.Model && status != spec.InitialStatus
            && !(spec.Kind == CompanyKinds.Vorhaben && status == "einspruchsfrist"))
            throw new CompanyValidationException($"{spec.Title}: Das Modell legt Objekte im Status „{spec.InitialStatus}“ an.");

        var data = new JsonObject();
        if (request.Data is not null) ApplyPatch(spec, data, request.Data, actor, null, resolve);
        foreach (var field in spec.Fields.Where(static field => field.Required))
        {
            if (!HasValue(data, field.Name))
                throw new CompanyValidationException($"{spec.Title}: Pflichtfeld „{field.Name}“ fehlt ({field.Description}).");
        }
        ValidateKindRules(spec, data, actor, isCreate: true, resolve);
        CheckSize(data);
        return (data, status, title);
    }

    /// <summary>Validates an update and returns the merged data, status and title.</summary>
    public static (JsonObject Data, string Status, string Title) ValidateUpdate(
        CompanyUpdateRequest request, CompanyObject current, CompanyActor actor, Func<string, CompanyObject?> resolve)
    {
        var spec = CompanyKinds.Require(current.Kind);
        if ((spec.UpdateWriters & actor.AsWriter) == 0)
            throw new CompanyValidationException($"{spec.Title} {current.Id} darf nicht von {actor.Display} geändert werden.");
        if (current.Archived && !request.Archive && actor.Class == CompanyActorClass.Model)
            throw new CompanyValidationException($"{current.Id} ist archiviert und kann vom Modell nicht mehr geändert werden.");

        var ownerLocked = current.Flag("inhaber_angeheftet") || current.Flag("inhaber_ausgeblendet");
        if (actor.Class == CompanyActorClass.Model && ownerLocked)
        {
            if (request.Archive) throw new CompanyValidationException($"{current.Id} wurde vom Inhaber angeheftet oder ausgeblendet; das Modell darf es nicht archivieren.");
            if (request.Title is not null && request.Title.Trim() != current.Title)
                throw new CompanyValidationException($"{current.Id} wurde vom Inhaber angepasst; Titel und Position bleiben, nur die Daten darf das Modell pflegen.");
            var locked = request.Data?.Select(static item => item.Key).FirstOrDefault(static key => OwnerControlledLayoutFields.Contains(key, StringComparer.Ordinal));
            if (locked is not null)
                throw new CompanyValidationException($"{current.Id} wurde vom Inhaber angepasst; das Feld „{locked}“ bleibt so, wie der Inhaber es gesetzt hat.");
        }

        var title = request.Title is null ? current.Title : ValidateTitle(request.Title);
        var status = current.Status;
        if (request.Status is not null && request.Status.Trim() != current.Status)
        {
            var next = request.Status.Trim();
            if (!spec.Transitions.ContainsKey(next))
                throw new CompanyValidationException($"{spec.Title}: Status „{next}“ unbekannt. Erlaubt: {string.Join(", ", spec.Statuses)}.");
            if (!spec.Transitions.TryGetValue(current.Status, out var allowed) || !allowed.Contains(next, StringComparer.Ordinal))
            {
                var options = spec.Transitions.TryGetValue(current.Status, out var list) && list.Count > 0 ? string.Join(", ", list) : "keiner (Endstatus)";
                throw new CompanyValidationException($"{current.Id}: Übergang {current.Status} → {next} ist nicht erlaubt. Möglich: {options}.");
            }
            status = next;
        }
        var data = (JsonObject)current.Data.DeepClone();
        if (request.Data is not null) ApplyPatch(spec, data, request.Data, actor, current, resolve);
        foreach (var field in spec.Fields.Where(static field => field.Required))
        {
            if (!HasValue(data, field.Name))
                throw new CompanyValidationException($"{spec.Title}: Pflichtfeld „{field.Name}“ darf nicht entfernt werden.");
        }
        ValidateKindRules(spec, data, actor, isCreate: false, resolve);
        CheckSize(data);
        return (data, status, title);
    }

    public static void ValidateRelation(string relation)
    {
        if (!CompanyKinds.Relations.Contains(relation, StringComparer.Ordinal))
            throw new CompanyValidationException($"Unbekannte Beziehung „{relation}“. Erlaubt: {string.Join(", ", CompanyKinds.Relations)}.");
    }

    private static void ApplyPatch(CompanyKindSpec spec, JsonObject target, JsonObject patch, CompanyActor actor, CompanyObject? current, Func<string, CompanyObject?> resolve)
    {
        foreach (var (name, value) in patch)
        {
            var field = spec.Field(name) ?? throw new CompanyValidationException(
                $"{spec.Title}: unbekanntes Feld „{name}“. Erlaubt: {string.Join(", ", spec.Fields.Select(static item => item.Name))}.");
            if ((field.Writers & actor.AsWriter) == 0)
                throw new CompanyValidationException($"{spec.Title}: Feld „{name}“ darf nur {Writers(field.Writers)} setzen.");
            if (value is null)
            {
                target.Remove(name);
                continue;
            }
            target[name] = NormalizeValue(spec, field, value, resolve, current?.Id);
        }
    }

    private static JsonNode NormalizeValue(CompanyKindSpec spec, CompanyFieldSpec field, JsonNode value, Func<string, CompanyObject?> resolve, string? selfId)
    {
        var label = $"{spec.Title}.{field.Name}";
        switch (field.Type)
        {
            case CompanyFieldType.Text:
            case CompanyFieldType.LongText:
            {
                var text = RequireString(value, label).Trim();
                if (text.Length == 0 || text.Length > field.MaxLength)
                    throw new CompanyValidationException($"{label} muss 1–{field.MaxLength} Zeichen haben (hier {text.Length}).");
                if (field.Type == CompanyFieldType.Text && text.Contains('\n', StringComparison.Ordinal))
                    throw new CompanyValidationException($"{label} ist einzeilig.");
                if (field.Allowed is { } allowed && !allowed.Contains(text, StringComparer.Ordinal))
                    throw new CompanyValidationException($"{label}: „{text}“ ist nicht erlaubt. Erlaubt: {string.Join(", ", allowed)}.");
                return JsonValue.Create(text);
            }
            case CompanyFieldType.Number:
            case CompanyFieldType.WholeNumber:
            {
                double number;
                if (TryGetNumber(value, out var parsed)) number = parsed;
                else if (value is JsonValue textual && textual.TryGetValue<string>(out var raw)
                    && double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var fromText)) number = fromText;
                else throw new CompanyValidationException($"{label} muss eine Zahl sein.");
                if (double.IsNaN(number) || double.IsInfinity(number)) throw new CompanyValidationException($"{label} muss endlich sein.");
                if (field.Type == CompanyFieldType.WholeNumber && Math.Abs(number - Math.Round(number)) > 1e-9)
                    throw new CompanyValidationException($"{label} muss eine ganze Zahl sein.");
                if (field.Minimum is { } min && number < min || field.Maximum is { } max && number > max)
                    throw new CompanyValidationException($"{label} muss zwischen {field.Minimum?.ToString(CultureInfo.InvariantCulture) ?? "-∞"} und {field.Maximum?.ToString(CultureInfo.InvariantCulture) ?? "∞"} liegen.");
                return field.Type == CompanyFieldType.WholeNumber ? JsonValue.Create((long)Math.Round(number)) : JsonValue.Create(number);
            }
            case CompanyFieldType.Boolean:
                if (value is JsonValue flag && flag.TryGetValue<bool>(out var boolean)) return JsonValue.Create(boolean);
                if (value is JsonValue flagText && flagText.TryGetValue<string>(out var flagRaw) && bool.TryParse(flagRaw, out var parsedFlag)) return JsonValue.Create(parsedFlag);
                throw new CompanyValidationException($"{label} muss true oder false sein.");
            case CompanyFieldType.Date:
            {
                var text = RequireString(value, label).Trim();
                // ISO only: "05.12.2026" would otherwise be read as 12 May by the invariant culture.
                var iso = text.Length >= 10 && text[4] == '-' && text[7] == '-' && text[..4].All(char.IsAsciiDigit) && text[5..7].All(char.IsAsciiDigit) && text[8..10].All(char.IsAsciiDigit);
                if (!iso || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                    throw new CompanyValidationException($"{label} muss ein Datum im Format JJJJ-MM-TT oder ISO-8601 sein.");
                return JsonValue.Create(text.Length <= 10 ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : date.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            }
            case CompanyFieldType.TextList:
            {
                var items = value is JsonArray array ? array.Select(item => RequireString(item, label).Trim()).ToList()
                    : RequireString(value, label).Split(['\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                items = items.Where(static item => item.Length > 0).ToList();
                if (items.Count > 40) throw new CompanyValidationException($"{label}: höchstens 40 Einträge.");
                if (items.Any(item => item.Length > field.MaxLength)) throw new CompanyValidationException($"{label}: Einträge höchstens {field.MaxLength} Zeichen.");
                return new JsonArray([.. items.Select(static item => (JsonNode)JsonValue.Create(item))]);
            }
            case CompanyFieldType.Reference:
            {
                var id = RequireString(value, label).Trim();
                CheckReference(label, field.Name, id, resolve, selfId);
                return JsonValue.Create(id);
            }
            case CompanyFieldType.ReferenceList:
            {
                var ids = value is JsonArray array ? array.Select(item => RequireString(item, label).Trim()).ToList()
                    : RequireString(value, label).Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                foreach (var id in ids) CheckReference(label, field.Name, id, resolve, selfId);
                return new JsonArray([.. ids.Distinct(StringComparer.Ordinal).Select(static item => (JsonNode)JsonValue.Create(item))]);
            }
            case CompanyFieldType.Json:
            {
                var node = value;
                if (value is JsonValue jsonText && jsonText.TryGetValue<string>(out var raw))
                {
                    try { node = JsonNode.Parse(raw) ?? throw new CompanyValidationException($"{label} ist leer."); }
                    catch (JsonException exception) { throw new CompanyValidationException($"{label} ist kein gültiges JSON: {exception.Message}"); }
                }
                if (node is not JsonObject) throw new CompanyValidationException($"{label} muss ein JSON-Objekt sein.");
                if (CompanyHashing.Canonical(node).Length > field.MaxLength) throw new CompanyValidationException($"{label} ist zu groß.");
                return node.DeepClone();
            }
            default:
                throw new CompanyValidationException($"{label}: Feldtyp nicht unterstützt.");
        }
    }

    private static void CheckReference(string label, string fieldName, string id, Func<string, CompanyObject?> resolve, string? selfId)
    {
        if (id.Length is 0 or > 40) throw new CompanyValidationException($"{label}: ungültige ID.");
        if (id == selfId) throw new CompanyValidationException($"{label}: ein Objekt kann nicht auf sich selbst verweisen.");
        var target = resolve(id) ?? throw new CompanyValidationException($"{label}: Objekt {id} gibt es nicht. Nutze company.find, um die richtige ID zu finden.");
        if (ReferenceKinds.TryGetValue(fieldName, out var expected) && target.Kind != expected)
            throw new CompanyValidationException($"{label}: {id} ist ein Objekt der Art {target.Kind}, erwartet wird {expected}.");
    }

    private static void ValidateKindRules(CompanyKindSpec spec, JsonObject data, CompanyActor actor, bool isCreate, Func<string, CompanyObject?> resolve)
    {
        switch (spec.Kind)
        {
            case CompanyKinds.Modul:
                CompanyLayout.ValidateModule(data);
                break;
            case CompanyKinds.Kennzahl:
                var query = CompanyQuery.Parse((JsonObject)data["abfrage"]!);
                if (!query.IsAggregate || query.Group is not null)
                    throw new CompanyValidationException("Kennzahl: die abfrage braucht ein mass wie anzahl oder summe und keine gruppe.");
                break;
            case CompanyKinds.Entscheidung:
                if (data["optionen"] is JsonArray { Count: < 2 })
                    throw new CompanyValidationException("Entscheidung: mindestens zwei Optionen. Gibt es keine Alternative, nenne „Nichts tun“ als zweite Option.");
                break;
            case CompanyKinds.Erkenntnis:
                if (actor.Class == CompanyActorClass.Model && Text(data, "unterart") == "fakt")
                {
                    var evidence = data["belege"] as JsonArray;
                    if (evidence is null || evidence.Count == 0)
                        throw new CompanyValidationException("Erkenntnis: ein Fakt braucht Belege (BEL-/QUE-IDs oder Dateipfade). Ohne Beleg melde sie als behauptung.");
                    foreach (var item in evidence.Select(static node => node?.GetValue<string>() ?? string.Empty))
                    {
                        if (CompanyKinds.FromId(item) is { } kind && resolve(item) is null)
                            throw new CompanyValidationException($"Erkenntnis: Beleg {item} ({kind.Title}) gibt es nicht.");
                    }
                }
                break;
            case CompanyKinds.Aufgabe:
                if (isCreate && actor.Class == CompanyActorClass.Model
                    && !HasValue(data, "vorhaben") && !HasValue(data, "weisung") && !HasValue(data, "entscheidung"))
                    throw new CompanyValidationException("Aufgabe: verweise auf ein vorhaben, eine weisung oder eine entscheidung, damit sie nachvollziehbar bleibt.");
                break;
            case CompanyKinds.Bereich:
                if (HasValue(data, "pfad") && !HasValue(data, "rechte")) data["rechte"] = "voll";
                break;
        }
    }

    private static void CheckSize(JsonObject data)
    {
        if (CompanyHashing.Canonical(data).Length > MaximumDataCharacters)
            throw new CompanyValidationException($"Die Daten sind größer als {MaximumDataCharacters} Zeichen.");
    }

    private static bool HasValue(JsonObject data, string name) =>
        data.TryGetPropertyValue(name, out var node) && node is not null
        && !(node is JsonValue value && value.TryGetValue<string>(out var text) && string.IsNullOrWhiteSpace(text))
        && !(node is JsonArray { Count: 0 });

    private static string? Text(JsonObject data, string name) =>
        data.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string RequireString(JsonNode? node, string label)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text)) return text;
            if (TryGetNumber(value, out var number)) return number.ToString(CultureInfo.InvariantCulture);
            if (value.TryGetValue<bool>(out var flag)) return flag ? "true" : "false";
        }
        throw new CompanyValidationException($"{label} muss Text sein.");
    }

    private static string Writers(CompanyWriters writers)
    {
        var names = new List<string>();
        if (writers.HasFlag(CompanyWriters.Owner)) names.Add("der Inhaber");
        if (writers.HasFlag(CompanyWriters.Model)) names.Add("das Modell");
        if (writers.HasFlag(CompanyWriters.Host)) names.Add("Missum");
        return string.Join(" oder ", names);
    }
}
