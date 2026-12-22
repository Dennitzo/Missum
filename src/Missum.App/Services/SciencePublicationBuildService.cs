using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>
/// Claude Science "Publikation erzeugen" (science.buildPublication): the single way Publikation.pdf is built. It runs
/// the project's standalone renderer (.publication-renderer, the same one Publikation-erzeugen.ps1 starts), keeps one
/// receipt (publication-build.json) and reports success or every error with its location for the AI to fix.
/// While it runs, the "Publikation" tab shows the build progress instead of the previous PDF.
/// </summary>
public sealed class SciencePublicationBuildService(ScientificPresentationCoordinator presentation)
{
    private const int MaximumReportedErrors = 20;

    internal async Task<(bool Success, JsonElement Result)> BuildAsync(string workspace, Guid sessionId, bool checkOnly,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        var project = Path.GetFullPath(workspace);
        if (!File.Exists(Path.Combine(project, "Publikation.md")))
            return Report(false, "missing", 2, 0, checkOnly, [Error("content", "", "Publikation.md fehlt im Projektordner. Lege sie an und erzeuge die Publikation danach erneut.")]);
        // Installs or refreshes the project's renderer package, so a fixed renderer reaches existing projects.
        await SciencePublicationScaffold.EnsureAsync(ChatMode.ClaudeScience, project, cancellationToken).ConfigureAwait(false);
        var renderer = Path.Combine(project, ".publication-renderer", "Missum.Publication.Cli.exe");
        if (!File.Exists(renderer))
            return Report(false, "dependency", 3, 0, checkOnly, [Error("dependency", "", "Der Publikationsrenderer (.publication-renderer) fehlt im Projektordner.")]);

        var projectId = "research-" + sessionId.ToString("N");
        var clock = Stopwatch.StartNew();
        if (!checkOnly) presentation.BeginExternalBuild(projectId);
        int exitCode;
        string errorOutput;
        try
        {
            var start = new ProcessStartInfo(renderer)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = project,
            };
            start.ArgumentList.Add("--project");
            start.ArgumentList.Add(project);
            if (checkOnly) start.ArgumentList.Add("--check-only");
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Der Publikationsrenderer konnte nicht gestartet werden.");
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                throw;
            }
            await output.ConfigureAwait(false);
            errorOutput = await error.ConfigureAwait(false);
            exitCode = process.ExitCode;
        }
        finally
        {
            if (!checkOnly) presentation.EndExternalBuild(projectId);
        }
        return ReadReceipt(project, exitCode, errorOutput, clock.Elapsed.TotalSeconds, checkOnly);
    }

    /// <summary>The tool result from publication-build.json: status, PDF and the first errors with their locations.</summary>
    internal static (bool Success, JsonElement Result) ReadReceipt(string project, int exitCode, string errorOutput, double seconds, bool checkOnly)
    {
        var receiptPath = Path.Combine(project, "publication-build.json");
        JsonNode? receipt = null;
        try { if (File.Exists(receiptPath)) receipt = JsonNode.Parse(File.ReadAllText(receiptPath, Encoding.UTF8)); }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { }
        var status = receipt?["status"]?.GetValue<string>() ?? (exitCode == 0 ? "success" : "error");
        var errors = new List<JsonNode>();
        if (receipt?["errors"] is JsonArray reported)
            foreach (var item in reported.Take(MaximumReportedErrors))
                if (item is not null) errors.Add(CompactError(item));
        if (exitCode != 0 && errors.Count == 0)
            errors.Add(Error(exitCode == 2 ? "content" : "renderer", "", string.IsNullOrWhiteSpace(errorOutput)
                ? "Der Publikationsrenderer endete mit Exit-Code " + exitCode + "." : errorOutput.Trim()[..Math.Min(2000, errorOutput.Trim().Length)]));
        var total = receipt?["errors"] is JsonArray all ? all.Count : errors.Count;
        var reportedWarnings = receipt?["warnings"] as JsonArray;
        var warnings = (reportedWarnings ?? []).Take(MaximumReportedErrors).OfType<JsonNode>().Select(CompactError).ToArray();
        return Report(exitCode == 0, status, exitCode, seconds, checkOnly, errors, total, receipt?["counts"]?.DeepClone(), warnings, reportedWarnings?.Count ?? 0);
    }

    private static JsonObject CompactError(JsonNode item)
    {
        var compact = new JsonObject
        {
            ["kind"] = item["kind"]?.DeepClone(),
            ["section"] = item["section"]?.DeepClone(),
            ["source"] = item["source"]?.DeepClone(),
            ["reason"] = item["reason"]?.DeepClone(),
        };
        // Line and column in Publikation.md, first occurrences only.
        if (item["sourceLocations"] is JsonArray source && source.Count > 0) compact["locations"] = new JsonArray(source.Take(3).Select(static node => node?.DeepClone()).ToArray());
        else if (item["headingLocations"] is JsonArray heading && heading.Count > 0) compact["locations"] = new JsonArray(heading.Take(3).Select(static node => node?.DeepClone()).ToArray());
        return compact;
    }

    private static JsonObject Error(string kind, string section, string reason) =>
        new() { ["kind"] = kind, ["section"] = section, ["reason"] = reason };

    private static (bool, JsonElement) Report(bool success, string status, int exitCode, double seconds, bool checkOnly,
        List<JsonNode> errors, int? totalErrors = null, JsonNode? counts = null, JsonObject[]? warnings = null, int totalWarnings = 0)
    {
        var result = new JsonObject
        {
            ["success"] = success,
            ["status"] = status,
            ["exitCode"] = exitCode,
            ["checkOnly"] = checkOnly,
            ["seconds"] = Math.Round(seconds, 1),
            ["pdf"] = success && !checkOnly ? "Publikation.pdf" : null,
            ["counts"] = counts,
            ["errorCount"] = totalErrors ?? errors.Count,
            ["errors"] = new JsonArray(errors.Select(static error => error.DeepClone()).ToArray()),
            ["warningCount"] = totalWarnings,
            ["warnings"] = new JsonArray(warnings ?? []),
            ["next"] = success
                ? (checkOnly ? "Prüfung erfolgreich." : "Publikation.pdf ist aktuell.") + (totalWarnings == 0 ? "" : " Sieh dir die Warnungen an: "
                    + "Auszeichnungsreste (*, $, `, LaTeX) stehen sichtbar in der PDF; korrigiere sie in Publikation.md, wenn sie nicht gewollt sind. "
                    + "Bei kind=numbering weicht nur die geschriebene Kapitelnummer von der PDF ab.")
                : "Behebe jede gemeldete Stelle direkt in Publikation.md (Zeile/Spalte, Abschnitt, Ursache) und rufe science.buildPublication erneut auf, bis der Bau erfolgreich ist. Die bisherige PDF bleibt bis dahin erhalten.",
        };
        return (success, JsonSerializer.SerializeToElement(result));
    }
}
