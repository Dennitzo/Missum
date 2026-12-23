using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Missum.Ai.Contracts;
using Missum.Skills;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// What the model reads of a math.formalProof result: verdict, errors with goal and the matching instruction, proved
/// statements and counter checks as plain text. The complete receipt (hashes, runs, preparation) stays in the
/// database, in the app and in the evidence; for the model it was about 14,700 characters around 1,200 useful ones.
/// The instruction beside an error comes from the table „Meldung | Tu das“ of the skill „Lean-Beweis“ (one source).
/// </summary>
internal static partial class LeanResultProjection
{
    internal const string TextField = "text";
    private const string SkillId = "lean-beweis";
    private static readonly Lazy<IReadOnlyList<(string[] Keys, string Action)>> Recipes = new(ReadRecipes);
    private static readonly string[] Flags = ["honestyBlocked", "counterCheck"];
    internal const string ProbedField = "gegenprobenGeprueft";
    private static readonly string[] Identifiers = ["experimentId", "experimentRecordId", "verificationRecordId"];

    internal static string Apply(string rawResult, string toolName)
    {
        if (toolName != ClientToolNames.MathFormalProof) return rawResult;
        try
        {
            using var document = JsonDocument.Parse(rawResult);
            var outer = document.RootElement;
            if (outer.ValueKind != JsonValueKind.Object || !outer.TryGetProperty("result", out var result)
                || result.ValueKind != JsonValueKind.Object || Describe(result) is not { Length: > 0 } text) return rawResult;
            var lean = Child(result, "lean") ?? result;
            var view = new Dictionary<string, object?>
            {
                ["status"] = Text(outer, "status"),
                ["success"] = True(result, "success"),
            };
            if (Text(outer, "errorCode") is { } code) view["errorCode"] = code;
            if (Text(lean, "formalVerification") is { } verification) view["formalVerification"] = verification;
            if (Text(lean, "axiomAudit") is { } audit) view["axiomAudit"] = audit;
            if (Text(lean, "source") is { } source) view["source"] = source;
            // Flags the working state reads when a delegated run hands over its messages as evidence.
            foreach (var flag in Flags)
                if (True(result, flag)) view[flag] = true;
            if (Child(lean, "gegenproben") is not null) view[ProbedField] = true;
            if (Child(result, "evidence") is { } evidence && Text(evidence, "evidenceId") is { } evidenceId) view["evidenceId"] = evidenceId;
            foreach (var name in Identifiers)
                if (Text(result, name) is { } id) view[name] = id;
            view[TextField] = text;
            return ToolResultJson.Serialize(view);
        }
        catch (JsonException) { return rawResult; }
    }

    /// <summary>The readable text of a projected result and the receipt without it; an ordinary result stays whole.</summary>
    internal static (string? Readable, string Receipt) Separate(string result)
    {
        if (!result.StartsWith("{\"status\"", StringComparison.Ordinal)
            || !result.Contains("\"" + TextField + "\":", StringComparison.Ordinal)) return (null, result);
        try
        {
            if (JsonNode.Parse(result) is not JsonObject receipt || receipt.ContainsKey("result")
                || receipt[TextField] is not JsonValue value || !value.TryGetValue<string>(out var text)) return (null, result);
            receipt[TextField] = "steht oben";
            return (ToolResultJson.Escape(text), ToolResultJson.Serialize(receipt));
        }
        catch (JsonException) { return (null, result); }
    }

    /// <summary>Null when the result is none of the known Lean results; the model then gets the receipt unchanged.</summary>
    private static string? Describe(JsonElement result)
    {
        if (True(result, "honestyBlocked")) return Honesty(result, blocked: true);
        if (True(result, "counterCheck")) return CounterCheck(result);
        if (result.TryGetProperty("treffer", out var hits) && hits.ValueKind == JsonValueKind.Array)
            return "Mathlib-Suche. Übernimm nur Namen, die hier stehen.\n" + Names(hits)
                + (Text(result, "fehler") is { } problem ? "\nFehler der Suche: " + problem : string.Empty);
        return Child(result, "lean") is { } lean && Text(lean, "operation") == "check" ? Check(result, lean) : null;
    }

    private static string Check(JsonElement result, JsonElement lean)
    {
        var text = new StringBuilder();
        var errors = Items(lean, "errors").ToList();
        if (Text(lean, "formalVerification") == "KernelAccepted")
        {
            text.Append(True(lean, "draft")
                ? "ENTWURF KOMPILIERT, aber kein Beleg. Den endgültigen Satz schreibst du in eine Datei und prüfst ihn über path."
                : "BEWIESEN: KernelAccepted, axiomAudit bestanden.");
            text.Append("\nBewiesen ist genau das (vergleiche mit deiner Aussage):");
            foreach (var proof in Items(lean, "proofs"))
                text.Append("\n- ").Append(Text(proof, "declaration")).Append(": ").Append(Text(proof, "statement"))
                    .Append(True(proof, "statementTruncated") ? " […] (gekürzt; vollständig in der Datei)" : string.Empty);
            if (True(lean, "proofsTruncated"))
                text.Append("\n(insgesamt ").Append(Number(lean, "proofCount")).Append(" Sätze; der Beleg enthält alle)");
        }
        else if (errors.Count > 0)
        {
            var count = Number(lean, "errorCount") ?? errors.Count;
            text.Append("NICHT BEWIESEN: ").Append(count).Append(count == 1 ? " Fehler." : " Fehler. Behebe zuerst den ersten; spätere sind oft Folgefehler.");
            var used = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var index = 0; index < errors.Count; index++)
            {
                var message = Clean(Text(errors[index], "message") ?? string.Empty);
                text.Append('\n').Append(index + 1).Append(") Zeile ").Append(Number(errors[index], "line"));
                if (Text(errors[index], "theorem") is { } theorem) text.Append(", Satz ").Append(theorem);
                text.Append(": ").Append(message);
                if (Text(errors[index], "source") is { Length: > 0 } line) text.Append("\n   Quellzeile: ").Append(line);
                if (Recipe(message) is not { } action) continue;
                text.Append("\n   Tu das: ").Append(used.TryGetValue(action, out var earlier) ? "wie bei Fehler " + earlier : action);
                used.TryAdd(action, index + 1);
            }
            if (count > errors.Count) text.Append("\n(").Append(count - errors.Count).Append(" weitere Fehler nicht gezeigt)");
            if (Strings(lean, "theoremsWithoutErrors") is { Length: > 0 } fine) text.Append("\nOhne Fehler: ").Append(fine);
        }
        else
        {
            text.Append(True(lean, "timedOut") ? "NICHT BEWIESEN: Das Zeitlimit ist abgelaufen. Teile den Beweis oder setze timeoutSeconds höher." : "NICHT BEWIESEN.");
            if (Text(lean, "message") is { } message) text.Append(' ').Append(message);
            foreach (var line in Items(lean, "diagnostics").Take(6)) text.Append('\n').Append(line.ToString());
        }
        foreach (var suggestion in Items(lean, "suggestions")) text.Append("\nVorschlag von Lean, ").Append(suggestion.ToString().Replace("line ", "Zeile ", StringComparison.Ordinal));
        if (lean.TryGetProperty("similarNames", out var similar) && similar.ValueKind == JsonValueKind.Array)
            text.Append("\nDiese Namen gibt es in Mathlib:\n").Append(Names(similar));
        if (Child(lean, "gegenproben") is { } probes) text.Append('\n').Append(Probes(probes));
        if (Honesty(result, blocked: false) is { Length: > 0 } honesty) text.Append('\n').Append(honesty);
        var hints = Items(lean, "styleHints").Count();
        if (hints > 0) text.Append("\nStilhinweise: ").Append(hints).Append(" (verhindern nichts)");
        return text.ToString();
    }

    private static string Probes(JsonElement probes)
    {
        var text = new StringBuilder("Gegenproben: ").Append(Text(probes, "fazit"));
        foreach (var finding in Items(probes, "befunde")) text.Append("\n- ").Append(Finding(finding));
        var unclear = Items(probes, "nichtGeprueft").Select(static item => Text(item, "satz") + " (" + Text(item, "probe")
            + (Text(item, "hypothese") is { } h ? " " + h : string.Empty) + ")").ToArray();
        if (unclear.Length > 0) text.Append("\nNicht geprüft: ").Append(string.Join(", ", unclear));
        if (Strings(probes, "erfuellbar") is { Length: > 0 } satisfiable) text.Append("\nVoraussetzungen nachweislich erfüllbar: ").Append(satisfiable);
        return text.ToString();
    }

    private static string Finding(JsonElement finding) => Text(finding, "satz") + ": " + Text(finding, "probe")
        + (Text(finding, "hypothese") is { } hypothesis ? " " + hypothesis + " nicht gebraucht" : string.Empty)
        + (Text(finding, "bedeutung") is { } meaning ? ". " + meaning : string.Empty);

    private static string CounterCheck(JsonElement result)
    {
        var text = new StringBuilder(Text(result, "verdict") ?? Text(result, "message") ?? "Die Gegenproben lieferten kein Ergebnis.");
        foreach (var item in Items(result, "counterChecks"))
            if (Text(item, "ergebnis") == "befund") text.Append("\n- ").Append(Finding(item));
            else if (Text(item, "ergebnis") is "nicht geprüft" or "besteht nicht")
                text.Append("\n- ").Append(Text(item, "satz")).Append(": ").Append(Text(item, "probe")).Append(' ').Append(Text(item, "ergebnis"))
                    .Append(Text(item, "grund") is { } reason ? " – " + reason.Split('\n')[0] : string.Empty);
        return text.ToString();
    }

    private static string? Honesty(JsonElement result, bool blocked)
    {
        var findings = Child(result, "leanEhrlichkeit") is { } check ? Items(check, "funde").ToList() : [];
        var text = new StringBuilder();
        if (blocked) text.Append("NICHT GEPRÜFT. Die Ehrlichkeitsprüfung meldet Fehler; Lean lief deshalb nicht. Beheben und die Datei erneut prüfen.");
        else if (findings.Count > 0) text.Append("Ehrlichkeitsprüfung:");
        foreach (var finding in findings.Take(20))
            text.Append("\n- Zeile ").Append(Number(finding, "zeile")).Append(", ").Append(Text(finding, "stufe")).Append(' ')
                .Append(Text(finding, "regel")).Append(": ").Append(Text(finding, "text"));
        return text.ToString();
    }

    private static string Names(JsonElement hits)
    {
        var text = new StringBuilder();
        foreach (var hit in hits.EnumerateArray())
        {
            if (text.Length > 0) text.Append('\n');
            text.Append(Text(hit, "frage")).Append(" →");
            var any = false;
            foreach (var name in Items(hit, "namen"))
            {
                any = true;
                text.Append("\n  ").Append(Text(name, "signatur"));
                if (Text(name, "veraltet") is { } old) text.Append("   [veraltet, ").Append(old).Append(']');
            }
            if (!any) text.Append(" nichts gefunden. Suche mit anderen englischen Stichworten.");
        }
        return text.ToString();
    }

    /// <summary>The action of the first table row whose message text occurs in the compiler message.</summary>
    internal static string? Recipe(string message)
    {
        var normalized = Normalize(message);
        foreach (var (keys, action) in Recipes.Value)
            if (keys.Any(key => normalized.Contains(key, StringComparison.Ordinal))) return action;
        return null;
    }

    private static List<(string[] Keys, string Action)> ReadRecipes()
    {
        var recipes = new List<(string[], string)>();
        var inside = false;
        foreach (var line in SkillCatalog.Body(SkillId).ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("| Meldung | Tu das |", StringComparison.Ordinal)) { inside = true; continue; }
            if (!inside) continue;
            if (!line.StartsWith('|')) break;
            var split = line.IndexOf(" | ", 2, StringComparison.Ordinal);
            if (split < 0) continue;
            var keys = Quoted().Matches(line[..split]).Select(static match => Normalize(match.Groups[1].Value)).ToArray();
            if (keys.Length > 0) recipes.Add((keys, line[(split + 3)..].TrimEnd(' ', '|')));
        }
        return recipes;
    }

    /// <summary>Lean's note how to switch a linter off is no help here: the option is not accepted in proof files.</summary>
    private static string Clean(string message) => LinterNote().Replace(message, string.Empty).Trim();

    private static string Normalize(string text) => text.Replace("`", string.Empty, StringComparison.Ordinal)
        .Replace("'", string.Empty, StringComparison.Ordinal).Replace("’", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private static JsonElement.ArrayEnumerator Items(JsonElement value, string name) =>
        value.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray() : default;
    private static string Strings(JsonElement value, string name) => string.Join(", ", Items(value, name).Select(static item => item.ToString()));
    private static JsonElement? Child(JsonElement value, string name) =>
        value.TryGetProperty(name, out var child) && child.ValueKind == JsonValueKind.Object ? child : null;
    private static string? Text(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
    private static int? Number(JsonElement value, string name) =>
        value.TryGetProperty(name, out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var parsed) ? parsed : null;
    private static bool True(JsonElement value, string name) => value.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.True;

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex Quoted();
    [GeneratedRegex(@"\n\s*Note: This linter can be disabled with[^\n]*")]
    private static partial Regex LinterNote();
}
