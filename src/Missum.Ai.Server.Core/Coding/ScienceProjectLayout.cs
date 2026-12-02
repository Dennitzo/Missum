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
/// Older task texts may still ask for source excerpt files, the project PDF script or lake; those
/// calls are answered with a receipt naming the Missum tool that replaces them.
/// </summary>
internal static partial class ScienceProjectLayout
{
    // inputs/ of older projects stays readable; new source files there are redirected to citations.
    internal static readonly IReadOnlyList<string> Folders = ["inputs", "work", "artifacts", "figures"];
    internal const string SourceFolder = "inputs";

    internal static bool Applies(RunRequest request) =>
        string.Equals(request.WorkflowProfile, ScienceSkill.Profile, StringComparison.Ordinal);

    /// <exception cref="ArgumentException">The call would break the shared layout or bypass a Science tool.</exception>
    internal static void Validate(string toolName, JsonElement arguments, bool leanToolAvailable = true,
        bool publicationToolAvailable = true)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return;
        if (toolName == ClientToolNames.CodingCommand)
        {
            ValidateCommand(arguments, leanToolAvailable, publicationToolAvailable);
            return;
        }
        if (toolName is not (ClientToolNames.CodingWrite or ClientToolNames.CodingEdit)
            || !arguments.TryGetProperty("path", out var value) || value.ValueKind != JsonValueKind.String) return;
        var path = value.GetString()!.Trim().Replace('\\', '/');
        // Absolute or drive paths are rejected by the regular path validation with its own message.
        if (path.Length == 0 || path.StartsWith('/') || path.Contains(':', StringComparison.Ordinal)) return;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(static segment => segment != ".").ToArray();
        if (segments.Length <= 1) return;
        var folder = segments[0];
        if (folder.Equals(SourceFolder, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                $"Quellen werden in Claude Science nicht als Dateien gespeichert; {path} wurde nicht geschrieben. "
                + "Zitiere die Quelle im Kapitel, in dem du sie verwendest, mit ihrem Zitierschlüssel, z. B. [Gowdy1971], "
                + "und führe denselben Schlüssel in Publikation.md unter ## Literatur und Daten → ### Fachliteratur genau einmal "
                + "mit vollständigem Beleg (Autoren, Titel, Zeitschrift Band, Seiten (Jahr), DOI oder arXiv-Kennung). "
                + "Kurze wörtliche Fundstellen gehören, falls nötig, als Zitat in den fachlichen Text.");
        if (toolName != ClientToolNames.CodingWrite) return;
        if (segments.Length >= 2 && folder.Equals("work", StringComparison.OrdinalIgnoreCase)
            && segments[1].Equals("lean", StringComparison.OrdinalIgnoreCase))
            ValidateLeanFile(path, segments, arguments);
        // Tool configuration folders such as .vscode are not part of the research layout.
        if (folder.StartsWith('.') || Folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) return;
        throw new ArgumentException(
            $"Claude-Science-Projekte haben eine feste Ordnerstruktur; {folder}/ gehört nicht dazu, {path} wurde nicht geschrieben. "
            + "Neue Dateien gehören nach work/ (Skripte; Lean unter work/lean/), "
            + "artifacts/ (Ergebnisdaten) oder figures/ (Abbildungen der Publikation); Publikation.md, Changes.md und README.md "
            + "liegen im Projektordner. Schreibe die Datei mit passendem Pfad erneut.");
    }

    internal const string LeanHeaderTemplate = "/-\nBeweis: <deutscher Titel des Satzes>\nKapitel: <Kapitelnummer>\n"
        + "Baut auf: <Ast/Beweisname der Grundlagen, mit ; getrennt, oder keine>\nAussage: <bewiesene Aussage in einem Satz>\n-/";

    // New Lean files form the project's proof web: a branch folder, a proof name and the header block.
    private static void ValidateLeanFile(string path, string[] segments, JsonElement arguments)
    {
        if (segments.Length >= 3 && segments[2].StartsWith('.'))
            throw new ArgumentException($"work/lean/{segments[2]}/ gehört Missum (Prüfbelege und Entwürfe); {path} wurde nicht geschrieben. "
                + "Lege Lean-Beweise unter work/lean/<Ast>/<Beweisname>.lean an.");
        if (!segments[^1].EndsWith(".lean", StringComparison.OrdinalIgnoreCase)) return;
        if (segments.Length == 3)
            throw new ArgumentException(
                $"Lean-Beweise liegen im Beweisnetz immer in einem Ast-Ordner; {path} wurde nicht geschrieben. "
                + "Schreibe die Datei als work/lean/<Ast>/<Beweisname>.lean oder work/lean/<Ast>/<Zweig>/<Beweisname>.lean, "
                + "z. B. work/lean/GeometrieFeld/Gowdy/GowdyKlammeralgebra.lean; der Grundbeweis gehört nach work/lean/Basis/.");
        var name = Path.GetFileNameWithoutExtension(segments[^1]);
        if (GenericLeanName(name))
            throw new ArgumentException(
                $"{segments[^1]} ist kein Beweisname; {path} wurde nicht geschrieben. Benenne die Datei nach dem Satz, den sie beweist, "
                + "in PascalCase ohne Umlaute, z. B. BohmFuehrungsgleichungErhaltung.lean.");
        if (!arguments.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String) return;
        var text = content.GetString()!;
        var head = text.TrimStart('﻿').TrimStart();
        var end = head.StartsWith("/-", StringComparison.Ordinal) ? head.IndexOf("-/", StringComparison.Ordinal) : -1;
        var block = end > 0 ? head[..end] : "";
        string[] fields = ["Beweis:", "Kapitel:", "Baut auf:", "Aussage:"];
        var missing = fields.Where(field => !block.Contains(field, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (missing.Length > 0)
            throw new ArgumentException(
                $"Jede Lean-Datei beginnt mit dem Kopfblock des Beweisnetzes; in {path} fehlt {string.Join(", ", missing)}. "
                + "Die Datei wurde nicht geschrieben. Setze diesen Block an den Anfang und schreibe sie erneut:\n" + LeanHeaderTemplate);
    }

    private static bool GenericLeanName(string name) =>
        name.Length < 4
        || GenericName().IsMatch(name) || HashName().IsMatch(name);

    [System.Text.RegularExpressions.GeneratedRegex("^(?:Proof|Beweis|Test|Lemma|Satz|Theorem|Main|Scratch|Temp|Tmp)[0-9a-fA-F_]*$")]
    private static partial System.Text.RegularExpressions.Regex GenericName();
    [System.Text.RegularExpressions.GeneratedRegex("[0-9a-f]{12,}")]
    private static partial System.Text.RegularExpressions.Regex HashName();

    private static void ValidateCommand(JsonElement arguments, bool leanToolAvailable, bool publicationToolAvailable)
    {
        var tokens = CodingCommandGuard.Tokens(arguments);
        if (publicationToolAvailable && tokens.Any(static token =>
                token.Contains("Publikation-erzeugen", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException(
                "Die Publikation wird in Claude Science ausschließlich mit dem Werkzeug science.buildPublication erzeugt; "
                + "dieser Befehl wurde nicht ausgeführt. Rufe science.buildPublication auf. Es läuft bei Bedarf im Hintergrund weiter, "
                + "meldet Fehler mit Zeile, Abschnitt und Ursache und liefert das Ergebnis automatisch.");
        if (leanToolAvailable && tokens.Any(static token => Path.GetFileName(token.Replace('\\', '/')).ToLowerInvariant()
                is "lake" or "lake.exe" or "lean" or "lean.exe"))
            throw new ArgumentException(
                "Lean-Beweise werden in Claude Science ausschließlich mit math.formalProof geprüft; dieser Befehl wurde nicht ausgeführt. "
                + "Rufe math.formalProof mit operation=check und path=work/lean/<Datei>.lean auf. Nur formalVerification=KernelAccepted "
                + "mit bestandenem axiomAudit ist ein gültiger Lean-Beweis.");
    }
}
