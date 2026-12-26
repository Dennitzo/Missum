using Missum.Ai.Contracts;
using Missum.Core.Chat;
using Missum.Core.Coding;
using Missum.Core.Models;
using System.Text.Json;

namespace Missum.App.Services;

public sealed partial class MissumAiAssistantService
{
    private static readonly string[] GitProgressOnlyProperties =
        ["stdout", "stderr", "elapsedMilliseconds", "truncated", "phase", "partial", "diffTruncated"];
    private static readonly string[] ProcessProgressOnlyProperties =
        ["stdout", "stderr", "elapsedMilliseconds", "truncated", "phase", "partial", "processId", "cpuMilliseconds",
            "workingSetBytes", "lastOutputElapsedMilliseconds", "outputCharacters"];

    internal static DateTimeOffset NextToolStepUpdate(AssistantToolStep? previous)
    {
        var now = DateTimeOffset.UtcNow;
        return previous?.UpdatedAt is { } last && now <= last.AddMilliseconds(1) ? last.AddMilliseconds(1) : now;
    }

    internal static string NormalizeCodingNarration(string content) =>
        ChatContentSanitizer.Sanitize(content);

    internal static int RebaseToolContentOffset(string source, int offset, string visibleContent)
    {
        var prefix = NormalizeCodingNarration(source[..Math.Clamp(offset, 0, source.Length)]);
        if (visibleContent.StartsWith(prefix, StringComparison.Ordinal)) return prefix.Length;
        // Removing a metadata line can also trim leading/trailing whitespace.
        var trimmed = prefix.Trim();
        if (visibleContent.StartsWith(trimmed, StringComparison.Ordinal)) return trimmed.Length;
        var common = 0;
        while (common < prefix.Length && common < visibleContent.Length && prefix[common] == visibleContent[common]) common++;
        return common;
    }

    internal static string SerializeToolProgress(CodingCommandProgress progress) => progress.OutputJson
        ?? JsonSerializer.Serialize(new
        {
            stdout = progress.Stdout, stderr = progress.Stderr, elapsedMilliseconds = progress.ElapsedMilliseconds,
            truncated = progress.Truncated, phase = "running", partial = true,
            processId = progress.ProcessId, cpuMilliseconds = progress.CpuMilliseconds,
            workingSetBytes = progress.WorkingSetBytes, lastOutputElapsedMilliseconds = progress.LastOutputElapsedMilliseconds,
            outputCharacters = progress.OutputCharacters,
        }, JsonOptions);

    internal static string SerializeClientToolOutput(ClientToolResult result, string? previousOutputJson = null,
        CodingCommandProgress? finalProgress = null)
    {
        // The callback captures progress before attempting persistence. Its applied diff
        // remains authoritative even when that intermediate database write failed.
        var merged = ReadToolOutputObject(finalProgress is null ? previousOutputJson : SerializeToolProgress(finalProgress));
        var priorDiff = merged.GetValueOrDefault("diff");
        var priorPhase = merged.GetValueOrDefault("phase");
        var priorTruncated = merged.GetValueOrDefault("diffTruncated");
        if (result.Result.ValueKind == JsonValueKind.Object
            && result.Result.TryGetProperty("status", out var gitStatus) && gitStatus.ValueKind == JsonValueKind.Object
            && result.Result.TryGetProperty("diff", out var gitDiff) && gitDiff.ValueKind == JsonValueKind.Object)
        {
            // A finished Git receipt contains all process outputs in status/diff/stagedDiff.
            // Flat fields belonged to one earlier subprocess and can include a recovered HEAD error.
            foreach (var propertyName in GitProgressOnlyProperties) merged.Remove(propertyName);
        }
        if (result.Result.ValueKind == JsonValueKind.Object
            && result.Result.TryGetProperty("runs", out var processRuns) && processRuns.ValueKind == JsonValueKind.Array)
        {
            // Multi-process receipts (math.*, research.code.*) carry every complete run. The live tail
            // of the last observed process is no longer the tool's output and would be misread as such.
            foreach (var propertyName in ProcessProgressOnlyProperties) merged.Remove(propertyName);
        }
        if (result.Result.ValueKind == JsonValueKind.Object)
            foreach (var property in result.Result.EnumerateObject()) merged[property.Name] = property.Value.Clone();
        else if (result.Result.ValueKind != JsonValueKind.Undefined) merged["result"] = result.Result.Clone();
        var clippedDiff = result.Result.ValueKind == JsonValueKind.Object
            && result.Result.TryGetProperty("diffTruncated", out var clipped) && clipped.ValueKind == JsonValueKind.True;
        if (clippedDiff && priorDiff.ValueKind == JsonValueKind.String
            && priorPhase.ValueKind == JsonValueKind.String && priorPhase.GetString() is "applied" or "git-diff")
        {
            merged["diff"] = priorDiff;
            merged["diffTruncated"] = priorTruncated.ValueKind == JsonValueKind.Undefined ? JsonSerializer.SerializeToElement(false) : priorTruncated;
        }
        merged["toolStatus"] = JsonSerializer.SerializeToElement(GetToolResultStatus(result));
        if (result.ErrorCode is not null) merged["errorCode"] = JsonSerializer.SerializeToElement(result.ErrorCode);
        if (result.Message is not null) merged["message"] = JsonSerializer.SerializeToElement(result.Message);
        if (merged.TryGetValue("exitCode", out _) || GetToolResultStatus(result) == "completed")
            merged["partial"] = JsonSerializer.SerializeToElement(false);
        else if (merged.TryGetValue("phase", out var phase) && phase.ValueKind == JsonValueKind.String && phase.GetString() == "running")
            merged["phase"] = JsonSerializer.SerializeToElement("interrupted");
        return JsonSerializer.Serialize(merged, JsonOptions);
    }

    private static readonly string[] BlenderReviewMutations = ["blender.scene.edit", "blender.custom.run", "blender.skill"];
    private static readonly string[] UnrealReviewMutations =
        ["unreal.actor", "unreal.material", "unreal.level", "unreal.blueprint", "unreal.camera",
         "unreal.light", "unreal.asset", "unreal.python", "unreal.toolset", "unreal.landscape", "unreal.ui"];

    internal static bool BlenderReviewHasVisionReceipt(JsonElement arguments,
        IReadOnlyList<AssistantToolStep> steps, DateTimeOffset runStartedAt) =>
        BlenderReviewReceiptProblem(arguments, steps, runStartedAt) is null;

    internal static bool UnrealReviewHasVisionReceipt(JsonElement arguments,
        IReadOnlyList<AssistantToolStep> steps, DateTimeOffset runStartedAt) =>
        UnrealReviewReceiptProblem(arguments, steps, runStartedAt) is null;

    internal static string? BlenderReviewReceiptProblem(JsonElement arguments,
        IReadOnlyList<AssistantToolStep> steps, DateTimeOffset runStartedAt) =>
        IntegrationReviewReceiptProblem(arguments, steps, runStartedAt, "blender.view.capture", BlenderReviewMutations);

    internal static string? UnrealReviewReceiptProblem(JsonElement arguments,
        IReadOnlyList<AssistantToolStep> steps, DateTimeOffset runStartedAt) =>
        IntegrationReviewReceiptProblem(arguments, steps, runStartedAt, "unreal.view.capture", UnrealReviewMutations);

    // Lesende, prüfende und speichernde Teiloperationen der Unreal-Werkzeuge ändern das Bild nicht;
    // dieselbe Einteilung trifft der Unreal-Adapter (IsVisualMutation).
    private static readonly Dictionary<string, string[]> UnrealViewNeutralOperations = new(StringComparer.Ordinal)
    {
        ["unreal.level"] = ["list", "read", "save"],
        ["unreal.asset"] = ["overview", "search", "list", "read", "preview"],
        // Der Editor-Viewport gehört nicht zur Karte; ihn zu bewegen ändert kein Bild der Szene.
        ["unreal.camera"] = ["view"],
        ["unreal.material"] = ["read"],
        ["unreal.actor"] = ["read", "verify"],
        ["unreal.light"] = ["read", "skyRead"],
        ["unreal.blueprint"] = ["read", "compile", "save", "classes"],
        ["unreal.toolset"] = ["list", "describe"],
        ["unreal.landscape"] = ["read", "generate", "pcgRead"],
        // Projekt, Plugins und Fab ändern die Karte nicht; Neustart und Installation zeigt erst die nächste Aufnahme.
        ["unreal.project"] = ["read", "plugin", "restart", "launcher", "fabSearch", "fabLibrary", "fabDetails",
            "fabSignin", "fabInstall", "fabStatus"],
        // Widgets und Editorbedienung prüft ui.preview/look im Bild; nur attach setzt etwas in die Karte.
        ["unreal.ui"] = ["create", "read", "preview", "snapshot", "act", "look"],
    };

    private static readonly string[] UnrealViewNeutralBlueprintEdits = ["node.types", "dsl.read", "dsl.docs"];

    // Nur Exportieren oder Speichern in einer scene.edit-Gruppe ändert das Bild nicht.
    private static readonly string[] BlenderViewNeutralEditSteps = ["project.export", "project.saveAs"];

    internal static bool ChangesTheView(AssistantToolStep step)
    {
        if (step.Tool is "blender.skill" or "blender.scene.edit") return BlenderStepChangesTheView(step);
        if (!UnrealViewNeutralOperations.TryGetValue(step.Tool, out var neutral)) return true;
        Dictionary<string, JsonElement> input;
        try { input = ReadToolOutputObject(step.InputJson); }
        catch (JsonException) { return true; }
        var operation = input.GetValueOrDefault("operation") is { ValueKind: JsonValueKind.String } op ? op.GetString() : null;
        if (operation is null) return true;
        if (step.Tool == "unreal.blueprint" && operation == "edit")
            return !(input.GetValueOrDefault("edit") is { ValueKind: JsonValueKind.String } edit
                && UnrealViewNeutralBlueprintEdits.Contains(edit.GetString()));
        return !neutral.Contains(operation);
    }

    /// <summary>
    /// blender.skill ändert das Bild nur bei run mit changedScene (qa_check, mesh_stats, export_asset,
    /// review_shots melden false); scene.edit nur, wenn mehr als Export oder Speichern darin steht.
    /// </summary>
    private static bool BlenderStepChangesTheView(AssistantToolStep step)
    {
        Dictionary<string, JsonElement> input, output;
        try
        {
            input = ReadToolOutputObject(step.InputJson);
            output = ReadToolOutputObject(step.OutputJson);
        }
        catch (JsonException) { return true; }
        if (step.Tool == "blender.skill")
        {
            var operation = input.GetValueOrDefault("operation") is { ValueKind: JsonValueKind.String } op ? op.GetString() : null;
            if (operation is "list" or "guide" or "describe" or "job") return false;
            return !(output.GetValueOrDefault("changedScene") is { ValueKind: JsonValueKind.False });
        }
        if (input.GetValueOrDefault("operations") is not { ValueKind: JsonValueKind.Array } steps) return true;
        foreach (var item in steps.EnumerateArray())
        {
            var name = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("op", out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (!BlenderViewNeutralEditSteps.Contains(name)) return true;
        }
        return false;
    }

    /// <summary>
    /// Fehlt analyzedSha256 im Sichtbefund, trägt Missum den Hash der Aufnahme mit dieser operationId nach,
    /// sofern sie die letzte seit der letzten sichtbaren Änderung ist. Danach prüfen Missum und der Adapter
    /// den vollständigen Befund wie gewohnt (das Bild muss genau so mit media.analyze ausgewertet sein).
    /// </summary>
    internal static JsonElement CompleteReviewHash(string tool, JsonElement arguments,
        IReadOnlyList<AssistantToolStep> steps, DateTimeOffset runStartedAt)
    {
        var (captureTool, mutationTools) = tool switch
        {
            "unreal.status" => ("unreal.view.capture", UnrealReviewMutations),
            "blender.status" => ("blender.view.capture", BlenderReviewMutations),
            _ => (null, Array.Empty<string>()),
        };
        if (captureTool is null || arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("visionReview", out var review) || review.ValueKind != JsonValueKind.Object
            || StringProperty(review, "verdict") == "unavailable"
            || !string.IsNullOrWhiteSpace(StringProperty(review, "analyzedSha256"))
            || StringProperty(review, "operationId") is not { Length: > 0 } operationId)
            return arguments;
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            var step = steps[i];
            if (step.AgentId is not null || step.Status != "completed"
                || (step.StartedAt ?? step.CompletedAt ?? DateTimeOffset.MinValue) < runStartedAt)
                continue;
            if (mutationTools.Contains(step.Tool) && ChangesTheView(step)) return arguments;
            if (step.Tool != captureTool) continue;
            var capture = ReadToolOutputObject(step.OutputJson);
            if (capture.GetValueOrDefault("operationId") is not { ValueKind: JsonValueKind.String } op || op.GetString() != operationId
                || capture.GetValueOrDefault("sha256") is not { ValueKind: JsonValueKind.String } sha
                || string.IsNullOrWhiteSpace(sha.GetString()))
                return arguments;
            var completed = System.Text.Json.Nodes.JsonNode.Parse(arguments.GetRawText())!.AsObject();
            completed["visionReview"]!["analyzedSha256"] = sha.GetString();
            return JsonSerializer.SerializeToElement(completed);
        }
        return arguments;
    }

    /// <summary>
    /// Null when the vision review rests on a media.analyze of exactly the latest capture after the last
    /// change; otherwise the concrete reason, so the model can repair its report. analyzedSha256 may be
    /// omitted: the capture named by operationId supplies it, and the analysis must still match that image.
    /// </summary>
    private static string? IntegrationReviewReceiptProblem(JsonElement arguments,
        IReadOnlyList<AssistantToolStep> steps, DateTimeOffset runStartedAt, string captureTool,
        string[] mutationTools)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("visionReview", out var review)
            || review.ValueKind != JsonValueKind.Object)
            return null;

        var hash = StringProperty(review, "analyzedSha256");
        var operationId = StringProperty(review, "operationId");
        if (StringProperty(review, "verdict") == "unavailable")
        {
            for (var i = steps.Count - 1; i >= 0; i--)
            {
                var step = steps[i];
                if (step.AgentId is not null || (step.StartedAt ?? step.CompletedAt ?? DateTimeOffset.MinValue) < runStartedAt)
                    continue;
                if (mutationTools.Contains(step.Tool)) break;
                if ((step.Tool == "media.analyze" || step.Tool == captureTool) && step.Status is ("failed" or "denied" or "interrupted"))
                    return string.IsNullOrWhiteSpace(operationId) ? "visionReview.operationId fehlt." : null;
            }
            return $"verdict unavailable gilt nur, wenn {captureTool} oder media.analyze seit der letzten Änderung scheiterte.";
        }
        if (string.IsNullOrWhiteSpace(operationId))
            return $"visionReview.operationId fehlt: die operationId der letzten {captureTool}-Aufnahme angeben.";

        var analyzed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            var step = steps[i];
            if (step.AgentId is not null || step.Status != "completed"
                || (step.StartedAt ?? step.CompletedAt ?? DateTimeOffset.MinValue) < runStartedAt)
                continue;
            if (mutationTools.Contains(step.Tool) && ChangesTheView(step))
                return $"Nach der letzten Aufnahme wurde mit {step.Tool} geändert: erneut mit {captureTool} aufnehmen, "
                    + "das Bild mit media.analyze prüfen.";
            if (step.Tool == captureTool)
            {
                var capture = ReadToolOutputObject(step.OutputJson);
                var captureOperation = capture.GetValueOrDefault("operationId") is { ValueKind: JsonValueKind.String } op ? op.GetString() : null;
                var captureHash = capture.GetValueOrDefault("sha256") is { ValueKind: JsonValueKind.String } sha ? sha.GetString() : null;
                if (captureOperation != operationId)
                    return $"Die letzte Aufnahme hat operationId {captureOperation ?? "(keine)"}; deren Kennung angeben.";
                if (string.IsNullOrWhiteSpace(captureHash))
                    return "Die letzte Aufnahme meldet keinen Bild-Hash; erneut aufnehmen.";
                if (!string.IsNullOrWhiteSpace(hash) && !string.Equals(hash, captureHash, StringComparison.OrdinalIgnoreCase))
                    return $"analyzedSha256 gehört nicht zur letzten Aufnahme (sha256 {captureHash}).";
                return analyzed.Contains(captureHash) ? null
                    : "Die letzte Aufnahme wurde noch nicht ausgewertet: das Bild mit media.analyze prüfen.";
            }
            if (step.Tool != "media.analyze") continue;

            var analysis = ReadToolOutputObject(step.OutputJson);
            // The gateway analysed the views of a capture itself and names the capture it belongs to.
            if (analysis.GetValueOrDefault("captureSha256") is { ValueKind: JsonValueKind.String } reviewedCapture
                && reviewedCapture.GetString() is { Length: > 0 } reviewedHash
                && analysis.GetValueOrDefault("analysis") is { ValueKind: JsonValueKind.String } reviewedFindings
                && !string.IsNullOrWhiteSpace(reviewedFindings.GetString()))
                analyzed.Add(reviewedHash);
            var upload = analysis.GetValueOrDefault("primaryUpload");
            if (upload.ValueKind == JsonValueKind.Object
                && upload.TryGetProperty("exactRequestedUpload", out var exact) && exact.ValueKind == JsonValueKind.True
                && StringProperty(upload, "sha256") is { Length: > 0 } uploadHash
                && analysis.GetValueOrDefault("analysis") is { ValueKind: JsonValueKind.String } findings
                && !string.IsNullOrWhiteSpace(findings.GetString()))
                analyzed.Add(uploadHash);
            // Several files in one call: each one that was looked at, by the content it had.
            if (analysis.GetValueOrDefault("files") is { ValueKind: JsonValueKind.Array } files)
                foreach (var file in files.EnumerateArray())
                    if (StringProperty(file, "status") == "completed" && StringProperty(file, "sha256") is { Length: > 0 } fileHash)
                        analyzed.Add(fileHash);
        }
        return $"Keine Aufnahme seit Laufbeginn: mit {captureTool} aufnehmen, das Bild mit media.analyze prüfen.";
    }

    private static string? CompleteToolOutput(AssistantToolStep step, string status, CodingCommandProgress? progress)
    {
        if (step.Tool == ReasoningStepTool) return step.OutputJson;
        var json = progress is null ? step.OutputJson : SerializeToolProgress(progress);
        if (json is null) return null;
        var values = ReadToolOutputObject(json);
        values["toolStatus"] = JsonSerializer.SerializeToElement(status);
        if (!values.ContainsKey("exitCode") && !values.ContainsKey("applied"))
        {
            values["partial"] = JsonSerializer.SerializeToElement(true);
            values["phase"] = JsonSerializer.SerializeToElement("interrupted");
        }
        return JsonSerializer.Serialize(values, JsonOptions);
    }

    private static string FormatStoredToolInput(AssistantToolStep step)
    {
        using var document = JsonDocument.Parse(step.InputJson!);
        return FormatToolInputDetail(new(step.Id, "stored", step.Tool, document.RootElement,
            ToolRiskClass.ReadOnly, step.Explanation ?? "", DateTimeOffset.MaxValue));
    }

    private static string FormatProgressOutputDetail(CodingCommandProgress progress)
    {
        if (progress.OutputJson is null) return FormatCommandProgressDetail(progress);
        using var document = JsonDocument.Parse(progress.OutputJson);
        return FormatToolResultDetail(document.RootElement);
    }

    private static Dictionary<string, JsonElement> ReadToolOutputObject(string? json)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (json is null) return values;
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind == JsonValueKind.Object)
            foreach (var property in document.RootElement.EnumerateObject()) values[property.Name] = property.Value.Clone();
        return values;
    }

    internal static string DescribeServerTool(string tool, string? target) => tool switch
    {
        "web.search" => "Ich suche passende Quellen" + (target is null ? "." : ": " + target),
        "web.fetch" => "Ich lese die Quelle" + (target is null ? "." : ": " + target),
        "web.deepResearch" => "Ich recherchiere mehrere Quellen und prüfe ihre Belege.",
        Missum.Ai.Contracts.MediaFiles.ToolName => "Ich sehe und höre mir die Dateien an" + (target is null ? "." : ": " + target),
        BackgroundProcessTools.ImageTool => "Ich erstelle ein Bild.",
        BackgroundProcessTools.VideoTool => "Ich erstelle ein Video.",
        "process.wait" => "Ich warte, bis ein Hintergrundprozess endet.",
        _ => "Ich führe " + tool + (target is null ? " aus." : " für „" + target + "“ aus."),
    };
}
