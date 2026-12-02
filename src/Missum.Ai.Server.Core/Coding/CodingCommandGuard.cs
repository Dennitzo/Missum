using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// Recognises coding.command calls that only wait or print text. Local models tend to "wait" for a
/// background process with commands such as <c>powershell -Command "Write-Host 'waiting'"</c> or
/// <c>Start-Sleep</c>; while a background process runs, such a call is answered with a receipt that
/// points to process.wait instead of starting a pointless process.
/// </summary>
internal static class CodingCommandGuard
{
    internal const string IdleCommandMessage = "Dieser Befehl wartet nur oder gibt nur Text aus und wurde nicht ausgeführt. "
        + "Um auf laufende Hintergrundprozesse zu warten, rufe " + BackgroundProcessPolicy.WaitTool + " auf; Missum setzt automatisch "
        + "mit dem Ergebnis fort, sobald ein Prozess endet. Mitteilungen an den Nutzer gehören in den normalen Antworttext.";

    private static readonly HashSet<string> IdleCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "start-sleep", "sleep", "timeout", "write-host", "write-output", "echo", "get-date", "date", "rem", "pause", "out-host",
    };

    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "pwsh", "cmd", "bash", "sh",
    };

    private static readonly char[] StatementSeparators = [';', '\n', '\r', '&'];
    private static readonly char[] TokenSeparators = [' ', '\t', '\r', '\n', ';', '&', '|', '(', ')', '"', '\'', '`', ','];

    /// <exception cref="ArgumentException">The command only waits or prints while background processes run.</exception>
    internal static void ThrowIfIdleWhileBackgroundRuns(string toolName, JsonElement arguments, bool backgroundRunning)
    {
        if (backgroundRunning && toolName == ClientToolNames.CodingCommand && IsIdleCommand(arguments))
            throw new ArgumentException(IdleCommandMessage);
    }

    /// <summary>True when every statement of the command only sleeps, prints or reads the clock.</summary>
    internal static bool IsIdleCommand(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return false;
        var executable = Executable(arguments);
        if (executable.Length == 0) return false;
        var name = ProgramName(executable);
        string script;
        if (Shells.Contains(name))
        {
            var shellScript = ShellScript(arguments, name);
            if (shellScript is null) return false;
            script = shellScript;
        }
        else script = string.Join(' ', [name, .. Arguments(arguments)]);
        var statements = script.Split(StatementSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (statements.Length == 0) return false;
        // A pipeline or redirection may do real work (Get-Content … | Select-String, > file).
        if (statements.Any(static statement => statement.Contains('|') || statement.Contains('>'))) return false;
        return statements.All(static statement =>
        {
            var first = statement.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries)[0].Trim('@');
            return first.Length == 0 || first.StartsWith('#') || IdleCommands.Contains(ProgramName(first));
        });
    }

    /// <summary>Executable, arguments and the words of an inline shell script, for name matching.</summary>
    internal static IReadOnlyList<string> Tokens(JsonElement arguments)
    {
        var tokens = new List<string>();
        if (arguments.ValueKind != JsonValueKind.Object) return tokens;
        var executable = Executable(arguments);
        if (executable.Length > 0) tokens.Add(executable);
        foreach (var argument in Arguments(arguments))
        {
            tokens.Add(argument);
            tokens.AddRange(argument.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries));
        }
        return tokens;
    }

    private static string? ShellScript(JsonElement arguments, string shell)
    {
        var values = Arguments(arguments);
        if (shell.Equals("cmd", StringComparison.OrdinalIgnoreCase))
        {
            var index = values.FindIndex(static value => value.Equals("/c", StringComparison.OrdinalIgnoreCase)
                || value.Equals("/k", StringComparison.OrdinalIgnoreCase));
            return index < 0 ? null : string.Join(' ', values.Skip(index + 1));
        }
        if (shell is "bash" or "sh")
        {
            var index = values.FindIndex(static value => value == "-c");
            return index < 0 ? null : string.Join(' ', values.Skip(index + 1));
        }
        // PowerShell: -Command/-c script, otherwise the positional script after the switches. -File runs a script file.
        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            if (value.Equals("-File", StringComparison.OrdinalIgnoreCase) || value.Equals("-f", StringComparison.OrdinalIgnoreCase)
                || value.Equals("-EncodedCommand", StringComparison.OrdinalIgnoreCase) || value.Equals("-e", StringComparison.OrdinalIgnoreCase))
                return null;
            if (value.Equals("-Command", StringComparison.OrdinalIgnoreCase) || value.Equals("-c", StringComparison.OrdinalIgnoreCase))
                return string.Join(' ', values.Skip(index + 1));
            if (value.Equals("-ExecutionPolicy", StringComparison.OrdinalIgnoreCase) || value.Equals("-ep", StringComparison.OrdinalIgnoreCase))
            {
                index++;
                continue;
            }
            if (!value.StartsWith('-')) return string.Join(' ', values.Skip(index));
        }
        return null;
    }

    private static string Executable(JsonElement arguments) =>
        arguments.TryGetProperty("executable", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim() : string.Empty;

    private static List<string> Arguments(JsonElement arguments) =>
        arguments.TryGetProperty("arguments", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(static value => value.ValueKind == JsonValueKind.String)
                .Select(static value => value.GetString()!).ToList()
            : [];

    private static string ProgramName(string executable)
    {
        var file = Path.GetFileName(executable.Trim().Trim('"', '\'').Replace('\\', '/'));
        return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
    }
}
