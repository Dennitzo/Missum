using System.Text.RegularExpressions;

namespace Missum.Core.Models;

/// <summary>The web addresses that appear in the answers of a conversation.</summary>
public sealed class SourceCitations(IEnumerable<string> answers)
{
    private static readonly Regex Addresses = new(@"https?://[^\s<>""`]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
    private readonly string[] _addresses = answers.SelectMany(static answer => Addresses.Matches(answer))
        .Select(static match => Uri.UnescapeDataString(match.Value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Whether an answer links exactly this page, not merely another page below it.</summary>
    public bool Contains(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || _addresses.Length == 0) return false;
        var page = Uri.UnescapeDataString(url).TrimEnd('/');
        return _addresses.Any(address => address.StartsWith(page, StringComparison.OrdinalIgnoreCase) && EndsHere(address.AsSpan(page.Length)));
    }

    // Markdown and sentence punctuation follow an address without a space.
    private static bool EndsHere(ReadOnlySpan<char> rest)
    {
        if (rest.Length > 0 && rest[0] == '/') rest = rest[1..];
        if (rest.Length == 0 || rest[0] == '#') return true;
        if (rest[0] is '.' or ',' or ':' or ';' or '!' or '?') return rest.Length == 1 || !char.IsLetterOrDigit(rest[1]);
        return !char.IsLetterOrDigit(rest[0]) && rest[0] is not ('/' or '-' or '_' or '=' or '&' or '%' or '~' or '+');
    }
}
