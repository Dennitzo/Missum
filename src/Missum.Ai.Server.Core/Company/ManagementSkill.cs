using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Company;

/// <summary>
/// Instructions of the mode „Unternehmensführung“. The planning runs of the company's management use the
/// workflow profile management-v1; task runs in Codex or Science carry only the client capability company and
/// get the shorter task block. Both are embedded markdown, injected once at run start and kept through
/// compaction by their markers.
/// </summary>
public static class ManagementSkill
{
    public const string Profile = CompanyToolNames.ManagementProfile;
    internal const string Marker = "MISSUM_MANAGEMENT_SKILL_V1\n";
    internal const string TaskMarker = "MISSUM_COMPANY_TASK_V1\n";

    private static readonly string Skill = Read("SKILL");
    private static readonly string Task = Read("AUFGABE");

    public static bool Enabled(RunRequest request) => string.Equals(request?.WorkflowProfile, Profile, StringComparison.Ordinal);

    internal static string Instructions => Marker + Skill;

    internal static string TaskInstructions => TaskMarker + Task;

    /// <summary>Current text of a stored management block, or null for other content.</summary>
    internal static string? CurrentInstruction(string canonical)
    {
        if (canonical.StartsWith(Marker, StringComparison.Ordinal)) return Instructions;
        if (canonical.StartsWith(TaskMarker, StringComparison.Ordinal)) return TaskInstructions;
        return null;
    }

    private static string Read(string name)
    {
        var assembly = typeof(ManagementSkill).Assembly;
        using var stream = assembly.GetManifestResourceStream("Missum.Management." + name + ".md")
            ?? throw new InvalidOperationException("Eingebettete Anweisung Missum.Management." + name + ".md fehlt.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }
}
