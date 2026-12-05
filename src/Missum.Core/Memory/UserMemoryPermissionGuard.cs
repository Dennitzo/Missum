using System.Text.RegularExpressions;

namespace Missum.Core.Memory;

/// <summary>
/// The memory never grants rights. A statement that waives a confirmation or claims access
/// ("ohne nachzufragen", "Vollberechtigung", "without asking") is kept at most as a suggestion
/// and never reaches the profile, even when it came from an older chat or the archive review.
/// </summary>
public static partial class UserMemoryPermissionGuard
{
    public static bool SoundsLikePermission(string? content) =>
        !string.IsNullOrWhiteSpace(content) && PermissionPattern().IsMatch(content);

    [GeneratedRegex(
        @"\bohne\s+(?:vorher\s+|weitere\s+|jede\s+)?(?:zu\s+fragen|nachzufragen|r[üu]ckzufragen|r[üu]ckfrage\w*|nachfrage\w*|zu\s+best[äa]tigen|best[äa]tigung\w*|erlaubnis|freigabe|genehmigung|zustimmung)"
        + @"|\bvoll\w*\s*berechtigung\w*|\bvollzugriff\w*|\bvolle[nr]?\s+(?:rechte|zugriff\w*|kontrolle)|\balle\s+rechte\b|\badmin\w*rechte\b|\badministrator\w*"
        + @"|\bwithout\s+(?:asking|confirmation|permission|approval)|\bfull\s+(?:access|permissions?|control)\b|\bno\s+confirmation\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PermissionPattern();
}
