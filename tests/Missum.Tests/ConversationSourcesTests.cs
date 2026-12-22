using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class ConversationSourcesTests
{
    [Fact]
    public async Task SourceIndexFindsOlderNestedReceiptsWithoutReturningToolBodiesOrChangingHistory()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var snapshots = environment.Get<IConversationSnapshotRepository>();
        var session = await chats.CreateSessionAsync("Sources");
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, "Original answer", MessageStatus.Completed);
        var nested = JsonSerializer.Serialize(new { results = new[] { new { title = "Primary source", url = "https://example.org/paper", thumbnailUrl = "https://example.org/thumbnail" } }, body = new string('x', 400_000) });
        await chats.SaveToolStepAsync(message.Id, new("web-1", "web.search", "completed",
            InputJson: "{\"url\":\"https://example.org/paper\"}", OutputJson: JsonSerializer.Serialize(new { result = nested })));
        for (var i = 0; i < 30; i++) await chats.AddMessageAsync(session.Id, ChatRole.User, "Later " + i, MessageStatus.Completed);
        var before = JsonSerializer.Serialize(await chats.ListMessagesAsync(session.Id));
        var revision = (await chats.GetSessionAsync(session.Id))!.ConversationRevision;
        Assert.DoesNotContain((await snapshots.GetPageAsync(session.Id))!.Conversation.Messages, item => item.Id == message.Id);

        var source = Assert.Single(await snapshots.GetSourcesAsync(session.Id));

        Assert.Equal("https://example.org/paper", source.Url);
        Assert.Equal("Primary source", source.Title);
        Assert.Equal("web-1", source.Id);
        Assert.False(source.Used);
        Assert.True(JsonSerializer.Serialize(source).Length < 1024);
        Assert.Empty(await snapshots.GetSourcesAsync(Guid.NewGuid()));
        Assert.Equal(before, JsonSerializer.Serialize(await chats.ListMessagesAsync(session.Id)));
        Assert.Equal(revision, (await chats.GetSessionAsync(session.Id))!.ConversationRevision);
    }

    [Fact]
    public async Task ExternalChildSourcesRemainAvailableWithoutLoadingTheChildTab()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("External sources");
        var parent = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, "Parent", MessageStatus.Completed);
        var at = DateTimeOffset.UtcNow;
        var child = SubagentChatState.Create(new("parent-run", "child-run", "agent", "Read original", "model", RunState.Running), session.Id, at);
        child = child with { AssistantMessage = child.AssistantMessage with
        {
            Content = new string('x', 2_097_152 + 4096),
            ToolSteps = [new("child-web", "web.fetch", "completed", OutputJson: "{\"title\":\"Child source\",\"url\":\"https://example.org/child\"}")],
        } };
        await chats.SaveToolStepAsync(parent.Id, new(child.ReceiptId, "subagent", "completed", OutputJson: await child.PersistAsync(environment.Directory)));

        var source = Assert.Single(await environment.Get<IConversationSnapshotRepository>().GetSourcesAsync(session.Id));

        Assert.True(source.Used);
        Assert.Equal("Child source", source.Title);
        Assert.Equal("https://example.org/child", source.Url);
        Assert.True(JsonSerializer.Serialize(source).Length < 1024);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASearchHitIsUsedOnlyWhenTheAnswerLinksIt(bool searchedByASubagent)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Search hits");
        var answer = await chats.AddMessageAsync(session.Id, ChatRole.Assistant,
            "Siehe [Plan](https://example.org/plan) und ![Bild](https://images.example.org/a.jpg).", MessageStatus.Completed);
        await chats.AddMessageAsync(session.Id, ChatRole.User, "Was ist mit https://hotel.example/?", MessageStatus.Completed);
        AssistantToolStep search = new("search", "web.search", "completed", OutputJson: JsonSerializer.Serialize(new { results = new[]
        {
            new { title = "Linked", url = "https://example.org/plan", thumbnailUrl = "" },
            new { title = "Shown image", url = "https://example.org/gallery", thumbnailUrl = "https://images.example.org/a.jpg" },
            new { title = "Hotel", url = "https://hotel.example/", thumbnailUrl = "" },
            new { title = "Parent of the linked page", url = "https://example.org/", thumbnailUrl = "" },
        } }));
        if (searchedByASubagent)
        {
            var child = SubagentChatState.Create(new("parent-run", "child-run", "agent", "Search", "model", RunState.Running), session.Id, DateTimeOffset.UtcNow);
            child = child with { AssistantMessage = child.AssistantMessage with { ToolSteps = [search] } };
            search = new(child.ReceiptId, "subagent", "completed", OutputJson: await child.PersistAsync(environment.Directory));
        }
        await chats.SaveToolStepAsync(answer.Id, search);

        var sources = await environment.Get<IConversationSnapshotRepository>().GetSourcesAsync(session.Id);

        Assert.All(sources, static source => Assert.Equal(("search", "web.search"), (source.Id, source.Tool)));
        Assert.Equal(["Linked", "Shown image"], sources.Where(static source => source.Used).Select(static source => source.Title).Order());
        Assert.Equal(["Hotel", "Parent of the linked page"], sources.Where(static source => !source.Used).Select(static source => source.Title).Order());
    }

    [Theory]
    [InlineData("https://a.example/wiki/Ring_(Algebra)", "https://a.example/wiki/Ring_(Algebra)", true)]
    [InlineData("(https://a.example/x).", "https://a.example/x/", true)]
    [InlineData("https://a.example/x#teil", "https://a.example/x", true)]
    [InlineData("https://a.example/größe", "https://a.example/gr%C3%B6%C3%9Fe", true)]
    [InlineData("https://a.example.org", "https://a.example/", false)]
    [InlineData("https://a.example/x/y", "https://a.example/x", false)]
    [InlineData("https://a.example/x?id=2", "https://a.example/x", false)]
    [InlineData("a.example/x", "https://a.example/x", false)]
    public void AnAnswerCitesExactlyThePageItLinks(string answer, string url, bool cited) =>
        Assert.Equal(cited, new SourceCitations([answer]).Contains(url));
}
