using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class ManagementModeTests
{
    [Fact]
    public async Task ManagementModeHasItsOwnSessionsAndProjectGroups()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var coding = await chats.CreateSessionAsync("Codex", ChatMode.Coding);
        var management = await chats.CreateSessionAsync("Planung mit der Geschäftsführung", ChatMode.Management);

        Assert.Equal([coding.Id], (await chats.ListSessionsAsync(ChatMode.Coding)).Select(item => item.Id));
        Assert.Equal([management.Id], (await chats.ListSessionsAsync(ChatMode.Management)).Select(item => item.Id));
        await chats.SetCodingWorkspacePathAsync(management.Id, environment.Directory);
        var saved = await chats.GetSessionAsync(management.Id);
        Assert.Equal(ChatMode.Management, saved?.ChatMode);
        var group = Assert.Single(await chats.ListSessionGroupsAsync(ChatMode.Management));
        Assert.Equal(ChatMode.Management, group.ChatMode);
        Assert.Equal(environment.Directory, group.WorkspacePath);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(environment.Directory, "DatabaseBackups"), "*.pre-v65-*.bak"));
        Assert.True(await environment.Get<IMissumDatabase>().CheckIntegrityAsync());
    }

    [Theory]
    [InlineData("management")]
    [InlineData("Unternehmensfuehrung")]
    [InlineData("company")]
    public void WireNamesParseToManagementMode(string value) =>
        Assert.Equal(ChatMode.Management, AssistantCoordinator.ParseChatMode(value));

    [Fact]
    public void ManagementIsAProjectBoundCodingAgentMode()
    {
        Assert.True(AssistantCoordinator.IsCodingAgentSession(ChatMode.Management));
        Assert.True(AssistantCoordinator.IsManagementSession(ChatMode.Management));
        Assert.False(AssistantCoordinator.IsManagementSession(ChatMode.Coding));
    }
}
