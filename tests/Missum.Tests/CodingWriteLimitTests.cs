using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Missum.Core.Coding;

namespace Missum.Tests;

public sealed class CodingWriteLimitTests
{
    [Theory]
    [InlineData(17_440)]
    [InlineData(500_000)]
    public async Task CompleteScriptsAreSavedWithExactContent(int characters)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var content = new string('ä', characters);
        var result = await new LocalCodingToolExecutor(environment.Directory).ExecuteAsync("coding.write",
            JsonSerializer.SerializeToElement(new { path = "scene.py", content }));

        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Equal(content, await File.ReadAllTextAsync(Path.Combine(environment.Directory, "scene.py")));
        Assert.False(result.TryGetProperty("sha256", out _));
    }

    [Fact]
    public async Task ContentBeyondTheFileSizeIsRejectedBeforeWriting()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var executor = new LocalCodingToolExecutor(environment.Directory);
        await Assert.ThrowsAsync<InvalidDataException>(() => executor.ExecuteAsync("coding.write",
            JsonSerializer.SerializeToElement(new { path = "too-large.py", content = new string('x', 2 * 1024 * 1024 + 1) })));
        Assert.False(File.Exists(Path.Combine(environment.Directory, "too-large.py")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingFileCanBeOverwrittenWithoutReadingOrSupplyingAHash(bool staleHash)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var path = Path.Combine(environment.Directory, "scene.py");
        const string original = "Existing user scene must survive a conflicting write.";
        await File.WriteAllTextAsync(path, original);
        var executor = new LocalCodingToolExecutor(environment.Directory);
        var arguments = new Dictionary<string, object> { ["path"] = "scene.py", ["content"] = new string('x', 64_000) };
        if (staleHash) arguments["expectedSha256"] = new string('a', 64);
        var saved = await executor.ExecuteAsync("coding.write", JsonSerializer.SerializeToElement(arguments));
        Assert.True(saved.GetProperty("success").GetBoolean());
        Assert.Equal((string)arguments["content"], await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ExpandedWritesKeepWorkspacePathProtection()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var executor = new LocalCodingToolExecutor(environment.Directory);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => executor.ExecuteAsync("coding.write",
            JsonSerializer.SerializeToElement(new { path = "../outside.py", content = new string('x', 64_000) })));
    }

    [Fact]
    public async Task EditsHaveNoLengthOrCountLimit()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var path = Path.Combine(environment.Directory, "scene.py");
        var large = new string('x', 100_000);
        await File.WriteAllTextAsync(path, large + "\n" + string.Concat(Enumerable.Range(0, 300).Select(static index => $"<{index}>\n")));
        var edits = Enumerable.Range(0, 300).Select(static index => new { oldText = $"<{index}>", newText = $"[{index}]" })
            .Append(new { oldText = large, newText = new string('y', 120_000) }).ToArray();
        await new LocalCodingToolExecutor(environment.Directory).ExecuteAsync("coding.edit",
            JsonSerializer.SerializeToElement(new { path = "scene.py", edits }));
        Assert.Equal(new string('y', 120_000) + "\n" + string.Concat(Enumerable.Range(0, 300).Select(static index => $"[{index}]\n")),
            await File.ReadAllTextAsync(path));
    }
}
