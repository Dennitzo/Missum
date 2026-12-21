using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>Recommends a fresh observation after a desktop action; the model decides (nothing is enforced).</summary>
internal static class ComputerObservationGuard
{
    internal const int MaxRetries = 3;
    private static readonly System.Text.Json.JsonSerializerOptions RelaxedJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    internal const string Instruction = "Die letzte Computeraktion ist abgeschlossen oder fehlgeschlagen. "
        + "Rufe computer.observe auf, wenn du den neuen Zustand des Desktops sehen oder prüfen willst.";

    /// <summary>Adds the observation request to a computer.act result (JSON object or plain text).</summary>
    internal static string WithInstruction(string result)
    {
        if (result.Contains(Instruction, StringComparison.Ordinal)) return result;
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(result) is System.Text.Json.Nodes.JsonObject json)
            {
                json["next"] = Instruction;
                return json.ToJsonString(RelaxedJson);
            }
        }
        catch (System.Text.Json.JsonException) { }
        return result + "\n" + Instruction;
    }

    /// <summary>
    /// False for a result that already shows the new state: a web page state (surface web) or an attached picture.
    /// Only a desktop action without either asks for a fresh observation.
    /// </summary>
    internal static bool NeedsInstruction(Missum.Ai.Contracts.ClientToolResult result) =>
        result.Result.ValueKind != System.Text.Json.JsonValueKind.Object
        || !(result.Result.TryGetProperty("observationTransferId", out _)
            || result.Result.TryGetProperty("surface", out var surface) && surface.ValueKind == System.Text.Json.JsonValueKind.String
                && surface.GetString() == "web");

    /// <summary>True when the newest message already carries the observation request.</summary>
    internal static bool InstructionPending(IReadOnlyList<LmChatMessage> messages) =>
        messages.Count > 0 && messages[^1] is { Role: "tool" } last
            && last.Content?.Contains(Instruction, StringComparison.Ordinal) == true;

    internal static bool IsRequiredObserveCall(IReadOnlyList<LmToolCall> calls) =>
        calls.Count == 1 && calls[0].Name == "computer.observe";

    internal static bool RequiresAfterResult(bool required, string name, bool succeeded) => name switch
    {
        "computer.act" => true,
        "computer.observe" when succeeded => false,
        _ => required,
    };

    internal static bool RequiresFromHistory(IReadOnlyList<LmChatMessage> messages, string runId)
    {
        var required = false;
        foreach (var message in messages)
        {
            if (message.ToolCalls?.Any(call => call.Name == "computer.act") == true) required = true;
            if (message.ComputerObservationId is not null && message.ComputerObservationRunId == runId) required = false;
        }
        return required;
    }
}
