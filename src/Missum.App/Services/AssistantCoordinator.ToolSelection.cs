using Missum.Core.Extensions;
using Missum.Core.Models;
using System.Text.Json;

namespace Missum.App.Services;

/// <summary>
/// Several tools at once: every tool the user switches on in the „+“ menu stays with the session until switched off
/// (stored, restored after a restart). One of them decides what kind of run a prompt becomes; the others add their
/// tools and hints to that same run.
/// </summary>
public sealed partial class AssistantCoordinator
{
    /// <summary>
    /// Which selected tool decides the run, most decisive first. Plan mode and Deep Research shape the whole run;
    /// a program integration and desktop control need the agent run their tools are checked against. Analysing media and
    /// creating images or videos never decide: the model of the run reads the prompt and calls media.analyze,
    /// image.generate or video.generate.
    /// </summary>
    private static int PrimaryRank(string actionId) => actionId switch
    {
        BuiltInActionIds.PlanMode => 1,
        BuiltInActionIds.DeepResearch => 2,
        BuiltInActionIds.ComputerUse => 3,
        _ when !actionId.StartsWith("builtin.", StringComparison.Ordinal) => 3,
        BuiltInActionIds.SelfImprovement => 4,
        BuiltInActionIds.Lean => 6,
        BuiltInActionIds.CreateDocument => 7,
        BuiltInActionIds.WebSearch => 8,
        BuiltInActionIds.MediaAnalysis or BuiltInActionIds.GenerateImage or BuiltInActionIds.GenerateVideo => 10,
        _ => 9,
    };

    internal static (string Primary, IReadOnlyList<string> Additional) SplitSelection(IReadOnlyList<string> selected)
    {
        var primary = selected.Select((id, index) => (id, index)).OrderBy(item => PrimaryRank(item.id)).ThenBy(item => item.index).First().id;
        return (primary, selected.Where(id => !string.Equals(id, primary, StringComparison.Ordinal)).ToArray());
    }

    /// <summary>The session's tools its chat mode still offers (an older chat may hold one its mode lost; it stays stored).</summary>
    private string[] ActiveSelection(ChatSession session) =>
        session.SelectedActionIds.Where(actionId =>
            !_extensionActions.TryGetAction(actionId, out var descriptor) || descriptor is null
            || descriptor.SupportedChatModes.Contains(ToExtensionChatMode(session.ChatMode))).ToArray();

    /// <summary>Every tool a prompt names: the list „extensionActionIds“, else the single legacy field; null when it names none.</summary>
    private static List<string>? GetExplicitExtensionActionIds(JsonElement payload)
    {
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("extensionActionIds", out var list)
            && list.ValueKind == JsonValueKind.Array)
        {
            var ids = new List<string>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } named) continue;
                var id = ToolSelectionIds.Current(PromptActionExtensionIds.EnsureValid(named));
                if (!ids.Contains(id, StringComparer.Ordinal)) ids.Add(id);
            }
            if (ids.Count > ToolSelectionIds.MaximumCount)
                throw new InvalidOperationException($"Es können höchstens {ToolSelectionIds.MaximumCount} Werkzeuge gleichzeitig ausgewählt werden.");
            return ids;
        }
        return GetExplicitExtensionActionId(payload) is { } single ? [single] : null;
    }

    /// <summary>Why a selected tool cannot run in this session right now; null when it can.</summary>
    private async Task<string?> ToolUnavailableReasonAsync(ChatSession session, string actionId, CancellationToken cancellationToken)
    {
        if (!_extensionActions.TryGetAction(actionId, out var descriptor) || descriptor is null
            || descriptor.ActionKind != ExtensionActionKind.SelectableTool)
            return "Die ausgewählte Erweiterungsaktion ist nicht als Modellwerkzeug verfügbar.";
        if (!descriptor.SupportedChatModes.Contains(ToExtensionChatMode(session.ChatMode)))
            return "Die ausgewählte Erweiterungsaktion unterstützt diesen Chatmodus nicht.";
        if (session.ChatMode == ChatMode.General && !actionId.StartsWith("builtin.", StringComparison.Ordinal))
            return ChatGptExtensionToolsUnavailable;
        if (!string.IsNullOrWhiteSpace(descriptor.DisabledReason)) return descriptor.DisabledReason;
        if (actionId.StartsWith("builtin.", StringComparison.Ordinal)) return null;
        if (extensionRuntime is null) return "Der ExtensionHost ist für das ausgewählte Modellwerkzeug nicht verfügbar.";
        var groups = await chats.ListSessionGroupsAsync(session.ChatMode, cancellationToken).ConfigureAwait(false);
        return extensionRuntime.GetDisabledReason(actionId, ResolveSessionWorkspaceRoot(session, groups));
    }

    /// <summary>The run one decisive tool makes of a prompt (before the other selected tools join it).</summary>
    private static PromptTriggerMatch CreatePrimaryMatch(ChatSession session, string actionId, string prompt)
    {
        var match = CreateExtensionMatch(actionId, prompt);
        if (actionId == BuiltInActionIds.DeepResearch)
            return match with
            {
                Trigger = match.Trigger with
                {
                    Action = session.ChatMode == ChatMode.General ? PromptTriggerAction.WebSearch : PromptTriggerAction.Coding,
                },
                DeepResearch = true,
                DeepResearchProfile = DeepResearchProfiles.Auto,
            };
        var computerUse = string.Equals(actionId, BuiltInActionIds.ComputerUse, StringComparison.Ordinal);
        // Computer-Use runs as a Codex run (the gateway's desktop loop) in Codex and Claude Science; in ChatGPT it is an
        // ordinary chat run that additionally offers computer.observe and computer.act, without a project folder.
        if ((session.ChatMode is ChatMode.Coding || computerUse && session.ChatMode != ChatMode.General)
            && match.Trigger.Action == PromptTriggerAction.Extension)
            match = match with { Trigger = match.Trigger with { Action = PromptTriggerAction.Coding } };
        return match;
    }

    internal Task<PromptTriggerMatch?> ResolvePromptMatchAsync(ChatSession session, string prompt, string? explicitExtensionActionId,
        CancellationToken cancellationToken) =>
        ResolvePromptMatchAsync(session, prompt,
            string.IsNullOrWhiteSpace(explicitExtensionActionId) ? null : [explicitExtensionActionId], cancellationToken);

    internal async Task<PromptTriggerMatch?> ResolvePromptMatchAsync(ChatSession session, string prompt,
        IReadOnlyList<string>? explicitActionIds, CancellationToken cancellationToken)
    {
        // A prompt that names no tool (a continuation, a prompt of another client, the first one after a restart)
        // uses the tools switched on for this session. A stored tool that cannot run right now is left out without
        // an error: nobody chose it for this very prompt. A tool named with the prompt must be usable.
        List<string> selected = [];
        if (explicitActionIds is null)
        {
            foreach (var actionId in ActiveSelection(session))
                if (await ToolUnavailableReasonAsync(session, actionId, cancellationToken).ConfigureAwait(false) is null)
                    selected.Add(actionId);
        }
        else
        {
            foreach (var actionId in explicitActionIds.Distinct(StringComparer.Ordinal))
            {
                if (await ToolUnavailableReasonAsync(session, actionId, cancellationToken).ConfigureAwait(false) is { } reason)
                    throw new InvalidOperationException(reason);
                selected.Add(actionId);
            }
        }
        // Tools never exclude each other: every selected tool takes part in the same run.
        if (selected.Count == 0)
            return IsCodingAgentSession(session.ChatMode) ? CreateToolMatch("coding", prompt) : null;

        var (primary, additional) = SplitSelection(selected);
        var match = CreatePrimaryMatch(session, primary, prompt);
        // In Codex every selected tool joins the Codex run instead of replacing it: a lone web search, document,
        // analysis or Lean chip would otherwise become a plain run without project, code, desktop and browser
        // tools. Only plan mode keeps its own run. "Medien analysieren", "Bild erstellen" and "Video erstellen" join in
        // Claude Science as well: the model passes the settings named in the prompt on to its tool call.
        if (primary is BuiltInActionIds.GenerateImage or BuiltInActionIds.GenerateVideo
            || primary == BuiltInActionIds.MediaAnalysis && IsCodingAgentSession(session.ChatMode) || session.ChatMode == ChatMode.Coding
            && match.Trigger.Action is not (PromptTriggerAction.Coding or PromptTriggerAction.PlanMode or PromptTriggerAction.Extension))
        {
            match = CreateToolMatch("coding", prompt);
            additional = selected;
        }
        if (additional.Count == 0) return match;
        // Deep Research joins a run that is ordinary research or agent work anyway.
        if (additional.Contains(BuiltInActionIds.DeepResearch, StringComparer.Ordinal)
            && match.Trigger.Action is PromptTriggerAction.Coding or PromptTriggerAction.WebSearch)
            match = match with { DeepResearch = true, DeepResearchProfile = DeepResearchProfiles.Auto };
        // A program integration's tools and desktop control are checked against an agent run, so they turn the run
        // into one (Plan mode keeps planning).
        if (IsCodingAgentSession(session.ChatMode) && (match.Trigger.Action == PromptTriggerAction.Extension
            || match.Trigger.Action is not (PromptTriggerAction.Coding or PromptTriggerAction.PlanMode)
                && additional.Any(id => id == BuiltInActionIds.ComputerUse || !id.StartsWith("builtin.", StringComparison.Ordinal))))
            match = match with { Trigger = match.Trigger with { Action = PromptTriggerAction.Coding } };
        return match with { AdditionalActionIds = additional.Where(id => id != BuiltInActionIds.DeepResearch || !match.DeepResearch).ToArray() };
    }

    /// <summary>Switches one tool of the session on or off and stores the whole selection.</summary>
    private async Task<IReadOnlyList<string>> ToggleSessionToolAsync(ChatSession session, string actionId, bool enabled,
        CancellationToken cancellationToken)
    {
        var current = session.SelectedActionIds;
        var next = ToolSelectionIds.Toggle(current, actionId, enabled);
        if (!next.SequenceEqual(current, StringComparer.Ordinal))
            await chats.SetToolSelectionAsync(session.Id, next, cancellationToken).ConfigureAwait(false);
        return next;
    }
}
