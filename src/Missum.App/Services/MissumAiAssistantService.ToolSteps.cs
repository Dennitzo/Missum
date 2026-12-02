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

    internal static bool BlenderReviewHasVisionReceipt(JsonElement arguments,
        IReadOnlyList<AssistantToolStep> steps, DateTimeOffset runStartedAt) =>
        IntegrationReviewHasVisionReceipt(arguments, steps, runStartedAt, "blender.view.capture",
            ["blender.scene.edit", "blender.custom.run"]);

    internal static bool UnrealReviewHasVisionReceipt(JsonElement arguments,
        IReadOnlyList<AssistantToolStep> steps, DateTimeOffset runStartedAt) =>
        IntegrationReviewHasVisionReceipt(arguments, steps, runStartedAt, "unreal.view.capture",
            ["unreal.actor", "unreal.material", "unreal.level", "unreal.blueprint", "unreal.camera",
             "unreal.light", "unreal.sky", "unreal.asset", "unreal.python"]);

    private static bool IntegrationReviewHasVisionReceipt(JsonElement arguments,
        IReadOnlyList<AssistantToolStep> steps, DateTimeOffset runStartedAt, string captureTool,
        string[] mutationTools)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("visionReview", out var review)
            || review.ValueKind != JsonValueKind.Object)
            return true;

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
                    return !string.IsNullOrWhiteSpace(operationId);
            }
            return false;
        }
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(operationId)) return false;

        var analysisSeen = false;
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            var step = steps[i];
            if (step.AgentId is not null || step.Status != "completed"
                || (step.StartedAt ?? step.CompletedAt ?? DateTimeOffset.MinValue) < runStartedAt)
                continue;
            if (mutationTools.Contains(step.Tool)) return false;
            if (step.Tool == captureTool)
            {
                var capture = ReadToolOutputObject(step.OutputJson);
                return analysisSeen && capture.GetValueOrDefault("operationId").ValueKind == JsonValueKind.String
                    && capture["operationId"].GetString() == operationId
                    && capture.GetValueOrDefault("sha256").ValueKind == JsonValueKind.String
                    && string.Equals(capture["sha256"].GetString(), hash, StringComparison.OrdinalIgnoreCase);
            }
            if (step.Tool != "media.analyze") continue;

            var analysis = ReadToolOutputObject(step.OutputJson);
            var upload = analysis.GetValueOrDefault("primaryUpload");
            if (upload.ValueKind == JsonValueKind.Object
                && upload.TryGetProperty("exactRequestedUpload", out var exact) && exact.ValueKind == JsonValueKind.True
                && string.Equals(StringProperty(upload, "sha256"), hash, StringComparison.OrdinalIgnoreCase)
                && analysis.GetValueOrDefault("analysis") is { ValueKind: JsonValueKind.String } findings
                && !string.IsNullOrWhiteSpace(findings.GetString()))
                analysisSeen = true;
        }
        return false;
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
        "process.wait" => "Ich warte, bis ein Hintergrundprozess endet.",
        _ => "Ich führe " + tool + (target is null ? " aus." : " für „" + target + "“ aus."),
    };
}
