namespace Missum.Core.Models;

/// <summary>
/// Compact display index; contains no transcript or model context. A page is used when it was opened or an answer links
/// it. A mere search hit is not: it only lends its title to the page when that is opened, and is never shown as a source.
/// </summary>
public sealed record ConversationSource(string Id, string Tool, string Title, string Url, DateTimeOffset Time, bool Used = true)
{
    public const string SearchTool = "web.search";
}
