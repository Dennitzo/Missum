using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    private static readonly JsonSerializerOptions SightJson = MissumAiProtocol.CreateJsonOptions();

    /// <summary>
    /// A client tool that hands back pictures of its own work (a multi-view capture of a 3D scene) asks
    /// for them to be looked at by adding <c>sight</c> to its result; Missum has already uploaded the
    /// pictures. The gateway analyses them right here and returns the finding with the capture, so the
    /// model spends one step on a visual check instead of four (capture, image.input, media.analyze,
    /// report). The analysis is journaled as a media.analyze step and written back to the stored result:
    /// a restart reads the finding instead of analysing again, and the completion check can rely on it.
    /// </summary>
    private async Task<ClientToolResult> ReviewSightAsync(string runId, ClientToolResult clientResult, string operationId,
        string? modelId, string? reasoningEffort, IReadOnlyList<string>? currentUploadIds, string? runtimeInstanceId,
        CancellationToken cancellationToken)
    {
        if (SightReview.Request(clientResult) is not { } sight) return clientResult;
        var node = JsonNode.Parse(clientResult.Result.GetRawText())!.AsObject();
        node.Remove("sight");
        if (sight.UploadIds.Count == 0)
        {
            node["review"] = SightReview.Unavailable(sight.UploadError ?? "Die Bilder wurden nicht hochgeladen.");
        }
        else
        {
            var request = new JsonObject { ["uploadId"] = sight.UploadIds[0], ["prompt"] = SightReview.Prompt(sight) };
            if (sight.UploadIds.Count > 1)
                request["additionalUploadIds"] = new JsonArray(sight.UploadIds.Skip(1).Select(static id => (JsonNode)id).ToArray());
            var arguments = JsonSerializer.SerializeToElement(request, SightJson);
            var target = CreateServerToolTarget("media.analyze", arguments);
            await _repository.AppendEventAsync(runId, RunEventTypes.ServerToolStarted,
                new { tool = "media.analyze", toolCallId = operationId, callId = operationId, target, arguments },
                cancellationToken).ConfigureAwait(false);
            var analysis = await _toolExecutor.ExecuteAsync("media.analyze", arguments, runId, modelId, reasoningEffort,
                currentUploadIds, runtimeInstanceId, cancellationToken).ConfigureAwait(false);
            var text = analysis.Succeeded && analysis.Result.ValueKind == JsonValueKind.Object
                && analysis.Result.TryGetProperty("analysis", out var found) && found.ValueKind == JsonValueKind.String
                ? found.GetString()!.Trim() : string.Empty;
            var journal = analysis.Result;
            if (text.Length > 0 && journal.ValueKind == JsonValueKind.Object)
            {
                // Names the capture this analysis belongs to, so Missum accepts it as that capture's review.
                var receipt = JsonNode.Parse(journal.GetRawText())!.AsObject();
                receipt["captureSha256"] = sight.CaptureSha256;
                receipt["captureOperationId"] = sight.OperationId;
                journal = JsonSerializer.SerializeToElement(receipt, SightJson);
            }
            foreach (var artifact in analysis.Artifacts)
                await _repository.AppendEventAsync(runId, RunEventTypes.ArtifactCreated,
                    artifact with { StepId = operationId }, cancellationToken).ConfigureAwait(false);
            await _repository.AppendEventAsync(runId, RunEventTypes.ServerToolCompleted,
                new
                {
                    tool = "media.analyze", toolCallId = operationId, callId = operationId, target,
                    success = analysis.Succeeded, errorCode = analysis.ErrorCode, errorMessage = analysis.ErrorMessage,
                    result = journal,
                }, cancellationToken).ConfigureAwait(false);
            if (text.Length == 0)
            {
                node["review"] = SightReview.Unavailable(analysis.ErrorMessage ?? "Die Bildauswertung lieferte keinen Befund.");
            }
            else
            {
                node["analysis"] = text;
                node["review"] = SightReview.Receipt(sight, text, analysis.ModelId);
            }
        }
        var reviewed = clientResult with { Result = JsonSerializer.SerializeToElement(node, SightJson) };
        await _repository.ReplaceClientToolResultAsync(runId, reviewed, cancellationToken).ConfigureAwait(false);
        return reviewed;
    }
}

/// <summary>The contract between a capturing client tool, Missum and the gateway's visual check.</summary>
internal static class SightReview
{
    internal sealed record SightRequest(IReadOnlyList<string> UploadIds, string Prompt, string Expect, string Question,
        string? UploadError, string CaptureSha256, string OperationId, string Kind = "scene")
    {
        /// <summary>Asset previews: described, never judged as a scene.</summary>
        internal bool Catalog => Kind == "catalog";
    }

    /// <summary>scene (3D views), catalog (asset previews), ui (a screenshot of an interface) or image (a generated picture).</summary>
    internal static string KindOf(string? kind) => kind is "catalog" or "ui" or "image" ? kind : "scene";

    /// <summary>The pictures to analyse, or null when the result does not ask for it or already carries a finding.</summary>
    internal static SightRequest? Request(ClientToolResult result)
    {
        if (result.Status != "completed" || result.Result.ValueKind != JsonValueKind.Object
            || result.Result.TryGetProperty("review", out _)
            || !result.Result.TryGetProperty("sight", out var sight) || sight.ValueKind != JsonValueKind.Object
            || !sight.TryGetProperty("analyze", out var analyze) || analyze.ValueKind != JsonValueKind.True)
            return null;
        var uploads = new List<string>();
        if (result.Result.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
            foreach (var image in images.EnumerateArray())
                if (Text(image, "uploadId") is { Length: 39 } id && !uploads.Contains(id) && uploads.Count < 6) uploads.Add(id);
        if (uploads.Count == 0 && Text(result.Result, "uploadId") is { Length: 39 } single) uploads.Add(single);
        return new(uploads, Text(sight, "prompt") ?? string.Empty, Text(sight, "expect") ?? string.Empty,
            Text(sight, "question") ?? string.Empty, Text(sight, "uploadError"),
            Text(result.Result, "sha256") ?? string.Empty, Text(result.Result, "operationId") ?? string.Empty,
            KindOf(Text(sight, "kind")));
    }

    internal const string VerdictLine = "URTEIL:";

    internal static string Prompt(SightRequest sight)
    {
        var prompt = new StringBuilder();
        if (sight.Catalog)
        {
            // Preview pictures of assets: there is no scene to judge, only things to tell apart and choose from.
            prompt.AppendLine("Durchsicht von Vorschaubildern einzelner Assets, keine Szene. Beschreibe nur, was sichtbar ist.");
            // The tool's own text already says what the sheet holds and what to describe per tile.
            if (sight.Prompt.Length > 0) prompt.AppendLine().AppendLine(sight.Prompt.Trim());
            else prompt.AppendLine().AppendLine("Nenne zu jedem Asset in einer Zeile seinen Namen, was es darstellt, Form und Farbe, und wofür es sich in einer Szene eignet.");
            prompt.AppendLine().AppendLine("Sage ausdrücklich, wenn eine Vorschau leer, schwarz oder ohne Material ist.");
            if (sight.Expect.Length > 0) prompt.AppendLine().AppendLine("Gesucht wird: " + sight.Expect + " Nenne die Assets, die dazu passen.");
            if (sight.Question.Length > 0) prompt.AppendLine().AppendLine("Beantworte außerdem: " + sight.Question);
            return prompt.ToString();
        }
        if (sight.Kind is "ui" or "image")
        {
            prompt.AppendLine(sight.Kind == "ui"
                ? "Sichtprüfung einer Bildschirmaufnahme einer Benutzeroberfläche (Editorfenster, Menü oder Spiel-UI). Beschreibe nur, was sichtbar ist."
                : "Sichtprüfung eines erzeugten Bildes (etwa einer Höhenkarte mit Schummerung, einer Textur oder einer Maske). Beschreibe nur, was sichtbar ist.");
            if (sight.Prompt.Length > 0) prompt.AppendLine().AppendLine(sight.Prompt.Trim());
            prompt.AppendLine().AppendLine(sight.Kind == "ui"
                ? "Prüfe: Sind alle Bedienelemente vollständig sichtbar, lesbar und nicht abgeschnitten oder überlappend? Stimmen Beschriftungen, Reihenfolge und Ausrichtung? Gibt es Fehlermeldungen, leere Flächen oder offene Dialoge, die nicht dahin gehören? Nenne Elemente mit ihrer Beschriftung und ungefähren Lage."
                : "Nenne die erkennbaren Formen mit ungefährer Lage im Bild (oben = Norden/vorn, links/rechts), ihre Größe im Verhältnis zum Bild und auffällige Fehler wie Kanten, Treppen, Streifen, Rauschen oder abgeschnittene Bereiche.");
            if (sight.Expect.Length > 0)
                prompt.AppendLine().AppendLine("Erwartet wird: " + sight.Expect).AppendLine("Gehe die Erwartung Punkt für Punkt durch.");
            if (sight.Question.Length > 0) prompt.AppendLine().AppendLine("Beantworte außerdem: " + sight.Question);
            prompt.AppendLine().Append(sight.Expect.Length > 0
                ? $"Antworte knapp. Schließe mit genau einer Zeile: {VerdictLine} PASST, {VerdictLine} WEICHT AB oder {VerdictLine} UNKLAR."
                : $"Antworte knapp. Schließe mit genau einer Zeile: {VerdictLine} UNAUFFÄLLIG, {VerdictLine} MANGEL oder {VerdictLine} UNKLAR.");
            return prompt.ToString();
        }
        prompt.AppendLine("Sichtprüfung einer 3D-Szene. Du siehst echte Aufnahmen aus dem Editor; beschreibe nur, was sichtbar ist, und trenne Beobachtung von Vermutung.");
        if (sight.Prompt.Length > 0) prompt.AppendLine().AppendLine(sight.Prompt.Trim());
        prompt.AppendLine().AppendLine("Prüfe in jedem Bild: Stehen die Objekte auf dem Boden oder schweben, versinken oder durchdringen sie einander? "
            + "Stimmen Größenverhältnisse, Ausrichtung und Abstände? Fehlen Materialien (graues Schachbrett, einfarbig weiß oder schwarz, magenta)? "
            + "Ist die Szene ausreichend beleuchtet? Ist etwas abgeschnitten, verdeckt oder leer, was gezeigt werden sollte?");
        if (sight.Expect.Length > 0)
            prompt.AppendLine().AppendLine("Erwartet wird: " + sight.Expect).AppendLine("Gehe die Erwartung Punkt für Punkt durch und nenne jeweils das Bild, das sie belegt oder widerlegt.");
        if (sight.Question.Length > 0) prompt.AppendLine().AppendLine("Beantworte außerdem: " + sight.Question);
        prompt.AppendLine().AppendLine("Nenne Mängel als konkrete Änderung (welches Objekt, welche Richtung, ungefährer Betrag). Antworte knapp.");
        prompt.Append(sight.Expect.Length > 0
            ? $"Schließe mit genau einer Zeile: {VerdictLine} PASST (die Erwartung ist sichtbar erfüllt), {VerdictLine} WEICHT AB (etwas Erwartetes fehlt oder ist falsch) oder {VerdictLine} UNKLAR (aus diesen Bildern nicht entscheidbar)."
            : $"Schließe mit genau einer Zeile: {VerdictLine} UNAUFFÄLLIG (kein sichtbarer Mangel), {VerdictLine} MANGEL (ein sichtbarer Fehler) oder {VerdictLine} UNKLAR (aus diesen Bildern nicht beurteilbar).");
        return prompt.ToString();
    }

    /// <summary>
    /// verified/deviation judge against a stated expectation. Without one the pictures were only looked
    /// at: seen (nothing wrong visible) or deviation (a visible defect). unclear asks for other views.
    /// </summary>
    internal static string Verdict(string analysis, bool expected)
    {
        var line = analysis.Split('\n').LastOrDefault(static item => item.Contains(VerdictLine, StringComparison.OrdinalIgnoreCase));
        var verdict = line is null ? string.Empty
            : line[(line.IndexOf(VerdictLine, StringComparison.OrdinalIgnoreCase) + VerdictLine.Length)..].Trim(' ', '*', '.', '_', '`').ToUpperInvariant();
        if (verdict.StartsWith("PASST", StringComparison.Ordinal)) return expected ? "verified" : "seen";
        if (verdict.StartsWith("UNAUFF", StringComparison.Ordinal)) return expected ? "unclear" : "seen";
        if (verdict.StartsWith("WEICHT", StringComparison.Ordinal) || verdict.StartsWith("MANGEL", StringComparison.Ordinal)) return "deviation";
        return "unclear";
    }

    internal static JsonObject Receipt(SightRequest sight, string analysis, string? modelId)
    {
        if (sight.Catalog)
            return new JsonObject
            {
                ["verdict"] = "seen",
                ["images"] = sight.UploadIds.Count,
                ["modelId"] = modelId,
                ["next"] = "Das war eine Durchsicht der Assets, keine Prüfung der Karte. Passende Assets mit unreal.actor setzen.",
            };
        var verdict = Verdict(analysis, sight.Expect.Length > 0);
        return new JsonObject
        {
            ["verdict"] = verdict,
            ["images"] = sight.UploadIds.Count,
            ["modelId"] = modelId,
            ["expect"] = sight.Expect.Length > 0 ? sight.Expect : null,
            ["next"] = verdict switch
            {
                "verified" => "Die Erwartung ist sichtbar erfüllt.",
                "seen" => "Kein sichtbarer Mangel. Ohne expect ist das nur eine Durchsicht: ob das Ergebnis dem Auftrag entspricht, entscheidest du anhand von analysis.",
                "deviation" => "Den Befund in analysis nacharbeiten und danach neu aufnehmen.",
                _ when sight.Kind == "ui" => "Nicht entscheidbar: das betroffene Fenster oder Element gezielt aufnehmen oder expect konkreter fassen.",
                _ when sight.Kind == "image" => "Nicht entscheidbar: expect konkreter fassen oder eine Frage (question) stellen.",
                _ => "Nicht entscheidbar: andere Blickwinkel (views), näher heran (actorName) oder expect konkreter fassen.",
            },
        };
    }

    internal static JsonObject Unavailable(string reason) => new()
    {
        ["verdict"] = "unavailable",
        ["reason"] = reason,
        ["next"] = "Ersatzweg: imagePath mit image.input laden und mit media.analyze prüfen.",
    };

    private static string? Text(JsonElement source, string name) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
