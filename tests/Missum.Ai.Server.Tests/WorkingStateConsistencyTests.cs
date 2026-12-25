using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using System.Text.Json;

namespace Missum.Ai.Server.Tests;

public sealed class WorkingStateConsistencyTests
{
    private static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void NewRunStartsWithAnEmptyPlanAndStoresUnknownIdsWithAPlaceholder()
    {
        var previous = CodingWorkingStateReducer.ApplyPlanUpdate(CodingWorkingState.Create("Old task"), Args(new
        {
            steps = new[] { new { id = "policies", title = "Policies", status = "pending" } },
        }));
        var checkpoint = new AgentRunCheckpoint([new LmChatMessage("user", "Old task")], 1, 1, 0, 0,
            WorkingState: previous, PreserveSessionPromptPrefix: true);
        var state = CodingSessionContext.ContinueWorkingState(checkpoint, "Continue")!;
        var messages = CodingSessionContext.Continue(checkpoint, [new("system", "Policy"), new("user", "Continue")]);
        Assert.Contains(messages, m => m.Content?.Contains("steps und acceptanceCriteria starten leer", StringComparison.Ordinal) == true);
        Assert.Equal("Continue", messages[^1].Content);
        Assert.Empty(state.Plan);
        var untitled = CodingWorkingStateReducer.UpdatePlan(state, Args(new { steps = new[] { new { id = "policies", status = "in_progress" } } }));
        Assert.Equal(new CodingPlanItem("policies", "policies", "in_progress"), Assert.Single(untitled.State.Plan));
        Assert.Contains("Ohne Titel gespeichert: policies", Assert.Single(untitled.Notes), StringComparison.Ordinal);
        var updated = CodingWorkingStateReducer.ApplyPlanUpdate(previous,
            Args(new { steps = new[] { new { id = "policies", status = "in_progress" } } }));
        Assert.Equal("Policies", Assert.Single(updated.Plan).Title);
    }

    [Fact]
    public void AnEntryInTheWrongListIsAppliedWhereItIsStored()
    {
        var state = CodingWorkingStateReducer.ApplyPlanUpdate(CodingWorkingState.Create("Task"), Args(new
        {
            steps = new[] { new { id = "known", title = "Known", status = "pending" } },
        }));
        var update = CodingWorkingStateReducer.UpdatePlan(state, Args(new
        {
            acceptanceCriteria = new[] { new { id = "known", status = "completed" } },
        }));
        Assert.Equal("completed", Assert.Single(update.State.Plan).Status);
        Assert.Empty(update.State.AcceptanceCriteria);
        Assert.Contains("gehört zu steps", Assert.Single(update.Notes), StringComparison.Ordinal);
        // With a title of its own it is a criterion that only shares the id.
        var criterion = CodingWorkingStateReducer.UpdatePlan(state, Args(new
        {
            acceptanceCriteria = new[] { new { id = "known", title = "Known result is correct" } },
        }));
        Assert.Equal("Known result is correct", Assert.Single(criterion.State.AcceptanceCriteria).Title);
        Assert.Equal(state.Plan, criterion.State.Plan);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnEmptyTitleKeepsTheStoredOne(string? title)
    {
        var state = CodingWorkingStateReducer.ApplyPlanUpdate(CodingWorkingState.Create("Task"), Args(new
        {
            steps = new[] { new { id = "work", title = "Work", status = "pending" } },
        }));
        var update = CodingWorkingStateReducer.UpdatePlan(state, Args(new { steps = new[] { new { id = "work", title, status = "in_progress" } } }));
        Assert.Equal(new CodingPlanItem("work", "Work", "in_progress"), Assert.Single(update.State.Plan));
        Assert.Empty(update.Notes);
    }

    [Fact]
    public void ReceiptListsTheStoredPlanAndAnEmptyOrStrangeCallChangesNothing()
    {
        var args = Args(new { steps = new[] { new { id = "work", title = "Work", status = "pending" } } });
        var update = CodingWorkingStateReducer.UpdatePlan(CodingWorkingState.Create("Task"), args);
        var receipt = CodingWorkingStateTools.CreatePlanReceipt(update);
        Assert.Equal("work", receipt.GetProperty("storedSteps")[0].GetProperty("id").GetString());
        Assert.Empty(receipt.GetProperty("storedAcceptanceCriteria").EnumerateArray());
        Assert.False(receipt.TryGetProperty("notes", out _));
        var empty = CodingWorkingStateReducer.UpdatePlan(update.State, Args(new { }));
        Assert.False(empty.Changed);
        Assert.Equal(update.State.Plan, empty.State.Plan);
        var strange = CodingWorkingStateReducer.UpdatePlan(update.State, Args(new { steps = new[] { new { id = "work", unexpected = true } } }));
        Assert.False(strange.Changed);
        Assert.Contains("unexpected", Assert.Single(strange.Notes), StringComparison.Ordinal);
    }
}
