using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

/// <summary>File, code and proof text has no limit of its own; only the streamed call and the file size are bounded.</summary>
public sealed class CodingWriteLimitTests
{
    [Fact]
    public void FileCodeAndProofTextHasNoLengthLimit()
    {
        var text = new string('ä', 100_000);
        foreach (var (name, arguments) in new (string, object)[]
        {
            (ClientToolNames.CodingWrite, new { path = "scene.py", content = text }),
            (ClientToolNames.CodingEdit, new { path = "scene.py", oldText = text, newText = text }),
            (ClientToolNames.CodingEdit, new { path = "scene.py", edits = new[] { new { oldText = text, newText = text }, new { oldText = "x", newText = "y" } } }),
            (ClientToolNames.MathFormalProof, new { projectId = "p", source = text }),
            (ClientToolNames.MathSmt, new { projectId = "p", source = text }),
            (ClientToolNames.MathNumeric, new { projectId = "p", expression = text }),
        })
        {
            var tool = CodingToolCatalog.CreateTools().Single(item => item.Name == name);
            new AgentToolCatalog().Validate(tool, JsonSerializer.SerializeToElement(arguments));
            foreach (var number in new[] { "16000", "32000", "64000" })
                Assert.DoesNotContain(number, tool.Description + tool.Schema.GetRawText(), StringComparison.Ordinal);
        }
    }
}
