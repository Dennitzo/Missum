using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Missum.App.Services;

namespace Missum.App.Pages;

/// <summary>What kind of agent a subagent is, what it may do and where it works; and that the main agent waits for it.</summary>
public sealed partial class NativeAssistantPage
{
    private string? _subagentPlacementSignature;

    private SubagentActivity ActivityOf(NativeSubagentState child) => SubagentPresentation.Activity(child.Kind, child.IsRunning,
        S(child.Snapshot, "mode"), S(child.Snapshot, "generationState").Length > 0,
        child.IsRunning && S(child.Snapshot, "mode") == Missum.Ai.Contracts.SubagentPlacement.Sequential && MainAgentWaitsFor(child),
        _pausedSessions.Contains(child.SessionId));

    private bool MainAgentWaitsFor(NativeSubagentState child)
    {
        var message = _messages.Values.Where(message => S(message, "role") == "assistant" && S(message, "status") is "streaming" or "pending")
            .OrderBy(MessageCreatedAt).LastOrDefault();
        if (message.ValueKind != JsonValueKind.Object) return false;
        return SubagentPresentation.MainAgentWaits(_running,
            MessageSteps(message).Where(step => S(step, "status") == "running").Select(step => S(step, "tool")),
            _chatActivityStates.GetValueOrDefault(S(message, "id"))?.UpdatedAt,
            DateTimeOffset.TryParse(S(child.Snapshot, "generationUpdatedAt"), out var at) ? at : null);
    }

    private IReadOnlyList<string> SubagentBadges(NativeSubagentState child) => SubagentPresentation.Badges(child.Kind,
        S(child.Snapshot, "access") is { Length: > 0 } access ? access : null, ActivityOf(child));

    /// <summary>Follows the runs of the open session: the badges above a subagent's composer and the notice in the main chat.</summary>
    private void RefreshSubagentPlacement()
    {
        if (_disposed) return;
        var children = SessionSubagents();
        var active = ActiveSubagent;
        var paused = active is null && children.Any(child => ActivityOf(child) == SubagentActivity.MainAgentPaused);
        var signature = ConversationViewKey + paused + SubagentListSignature(children);
        if (_subagentPlacementSignature == signature) return;
        _subagentPlacementSignature = signature;
        SubagentPausedHint.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        SubagentBadgesHost.Children.Clear();
        SubagentBadgesHost.Visibility = active is null ? Visibility.Collapsed : Visibility.Visible;
        if (active is not null)
            foreach (var badge in SubagentBadges(active)) SubagentBadgesHost.Children.Add(SubagentBadge(badge));
        AutomationProperties.SetName(SubagentBadgesHost, active is null ? "" : string.Join(" · ", SubagentBadges(active)));
        foreach (var child in children) SetTabToolTip(child.Select, SubagentTabToolTip(child));
        if (_activeSubagentOverviewSession == _session) RenderSubagentOverviewContent();
    }

    private string SubagentTabToolTip(NativeSubagentState child) =>
        child.Title + "\n" + SubagentStatusLabel(child) + "\n" + string.Join(" · ", SubagentBadges(child));

    private static Border SubagentBadge(string text) => new()
    {
        Child = new TextBlock { Text = text, FontSize = 12, Foreground = ThemeBrush("MissumMutedTextBrush", 160) },
        Padding = new(9, 3, 9, 4), CornerRadius = new(9), BorderThickness = new(1), VerticalAlignment = VerticalAlignment.Center,
        BorderBrush = ThemeBrush("MissumStrokeBrush", 55), Background = ThemeBrush("MissumInputBrush", 44),
    };
}
