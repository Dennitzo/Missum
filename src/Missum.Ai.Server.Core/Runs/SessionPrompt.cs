using System.Security.Cryptography;
using System.Text;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// The fixed start of a chat's prompt: its rules and its tool definitions, which native chat templates render before every
/// message. One rule holds for every chat, old or new, and for every subagent: it works with the rules and tools a new one
/// would get now. While they stay the same, the evaluated start stays byte-identical and the saved KV cache valid, also
/// after a restart. When they change (another app or gateway version, other tools), the start is replaced once, the
/// conversation behind it stays, and the prompt is evaluated anew.
/// </summary>
internal static class SessionPrompt
{
    /// <summary>
    /// Identifies the rules and tools of a request. What belongs to a single prompt is no part of them: its text and
    /// documents, the date, the model, and the user's profile, which has an exchangeable section of its own.
    /// </summary>
    internal static string Signature(RunRequest request, string role, IReadOnlyList<AgentToolSpec> tools,
        string? contextProfileVersion, bool researchManagedByAgent = false)
    {
        var lasting = request with { Messages = [], UserProfile = null, DocumentContext = null, SessionContext = null };
        var rules = RunProcessor.CreateInitialMessages(lasting, role, tools.Select(static tool => tool.Name).ToArray(),
            contextProfileVersion, researchManagedByAgent, today: DateOnly.MinValue).TakeWhile(IsRule).Select(static message => message.Content);
        // The definitions as they are sent, so a changed compact text counts as well.
        var definitions = ToolContextProfiles.Signature(
            RunProcessor.CreateModelToolDefinitions(tools, null, directTools: true, contextProfileVersion));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            contextProfileVersion + "\n" + definitions + "\n" + string.Join("\n\n", rules)
                + (request.Mode == RunMode.Coding ? "\n\n" + CodingPlanMilestoneGuard.Instructions : ""))));
    }

    /// <summary>
    /// The checkpoint a chat continues with: the same one while its rules and tools are the present ones, otherwise its
    /// conversation behind the rules of a new chat. Without stored definitions the run uses the present tools, plan
    /// instructions of earlier runs give way to the ones each run adds itself, and calls of a former tool read as the
    /// present ones.
    /// </summary>
    internal static AgentRunCheckpoint Continue(AgentRunCheckpoint saved, string signature,
        IReadOnlyList<LmChatMessage> initial, string? contextProfileVersion) =>
        saved.PromptSignature == signature ? saved : saved with
        {
            Messages = [.. initial.TakeWhile(IsRule), .. saved.Messages.SkipWhile(IsRule).Where(static message => !CodingPlanFormat.IsSteering(message))
                .Select(MediaToolCalls.Present)],
            ContextTools = null,
            LastModelTools = null,
            ToolCatalogSignature = null,
            ContextProfileVersion = contextProfileVersion,
            PromptSignature = signature,
        };

    // Rules open the prompt; a later instruction keeps its place in the conversation, a compaction summary as well.
    private static bool IsRule(LmChatMessage message) => message.Role == "system";
}
