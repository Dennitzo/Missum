using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// Keeps every Claude Science project in the same layout (see the research standard module):
/// scripts in work/ (Lean in work/lean/), result data in artifacts/ and
/// publication figures in figures/. A new file written elsewhere in a subfolder is rejected with a
/// receipt that names the right folder, so the model retries there instead of inventing analysis/,
/// plots/, proofs/ and similar folders. Root files (Publikation.md, Changes.md, README.md) and
/// edits of existing files in older folders stay possible.
/// </summary>
internal static class ScienceProjectLayout
{
    // inputs/ of older projects stays writable (no lock), but no rule or message points there any more:
    // Claude Science cites literature in the publication instead of storing it.
    internal static readonly IReadOnlyList<string> Folders = ["inputs", "work", "artifacts", "figures"];

    internal static bool Applies(RunRequest request) =>
        string.Equals(request.WorkflowProfile, ScienceSkill.Profile, StringComparison.Ordinal);

    /// <exception cref="ArgumentException">The call would create a file outside the shared layout.</exception>
    internal static void Validate(string toolName, JsonElement arguments)
    {
        if (toolName != ClientToolNames.CodingWrite || arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("path", out var value) || value.ValueKind != JsonValueKind.String) return;
        var path = value.GetString()!.Trim().Replace('\\', '/');
        // Absolute or drive paths are rejected by the regular path validation with its own message.
        if (path.Length == 0 || path.StartsWith('/') || path.Contains(':', StringComparison.Ordinal)) return;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(static segment => segment != ".").ToArray();
        if (segments.Length <= 1) return;
        var folder = segments[0];
        // Tool configuration folders such as .vscode are not part of the research layout.
        if (folder.StartsWith('.') || Folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) return;
        throw new ArgumentException(
            $"Claude-Science-Projekte haben eine feste Ordnerstruktur; {folder}/ gehört nicht dazu, {path} wurde nicht geschrieben. "
            + "Neue Dateien gehören nach work/ (Skripte; Lean unter work/lean/), "
            + "artifacts/ (Ergebnisdaten) oder figures/ (Abbildungen der Publikation); Publikation.md, Changes.md und README.md "
            + "liegen im Projektordner. Schreibe die Datei mit passendem Pfad erneut.");
    }
}
