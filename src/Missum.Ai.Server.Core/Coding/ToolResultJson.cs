using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// JSON as a model reads it: umlauts, mathematical signs and quotes stay readable instead of becoming \u codes, which
/// a result inside another JSON text even doubled. A '&lt;' before a letter, '/' or '|' stays escaped, so tool output
/// can never form a control token of a chat template.
/// </summary>
internal static partial class ToolResultJson
{
    private static readonly JsonSerializerOptions Options = new(MissumAiProtocol.CreateJsonOptions())
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static string Serialize<T>(T value) => ControlToken().Replace(JsonSerializer.Serialize(value, Options), "\\u003C");

    /// <summary>The same protection for text outside JSON: a space keeps '&lt;' from starting a control token.</summary>
    internal static string Escape(string text) => ControlToken().Replace(text, "< ");

    // Within JSON a '<' occurs only inside strings, where the escape has the same meaning.
    [GeneratedRegex("<(?=[|/A-Za-z_])")]
    private static partial Regex ControlToken();
}
