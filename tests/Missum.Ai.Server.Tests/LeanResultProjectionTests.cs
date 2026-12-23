using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Missum.Skills;

namespace Missum.Ai.Server.Tests;

/// <summary>What the model reads of a Lean check: a short text instead of the complete receipt.</summary>
public sealed class LeanResultProjectionTests
{
    private const string Failed = """
        {"status":"failed","errorCode":"client.scientific_tool_failed","result":{"success":false,"experimentRecordId":"experiment-1","runs":[{"standardOutput":"RAW"}],
         "lean":{"operation":"check","success":false,"formalVerification":"NotEstablished","source":"lean/Basis/S.lean","errorCount":3,
          "errors":[{"line":13,"source":"rw [div_le_iff hc]","theorem":"kaputt","message":"Unknown identifier `div_le_iff`"},
                    {"line":12,"theorem":"kaputt","message":"unsolved goals\n⊢ a / c ≤ b"},{"line":16,"theorem":"offen","message":"unsolved goals\n⊢ 1 + √a ^ 2 = 1 + a"}],
          "theoremsWithoutErrors":["gutso"],
          "similarNames":[{"frage":"div_le_iff","namen":[{"name":"div_le_iff₀","signatur":"div_le_iff₀ (hc : 0 < c) : b / c ≤ a ↔ b ≤ a * c"}]}]}}}
        """;

    [Fact]
    public void AFailedCheckShowsErrorsGoalsActionsAndExistingNames()
    {
        var view = Json(LeanResultProjection.Apply(Failed, ClientToolNames.MathFormalProof));
        Assert.Equal("failed", view.GetProperty("status").GetString());
        Assert.False(view.GetProperty("success").GetBoolean());
        Assert.Equal("experiment-1", view.GetProperty("experimentRecordId").GetString());
        var text = view.GetProperty("text").GetString()!;
        Assert.StartsWith("NICHT BEWIESEN: 3 Fehler.", text, StringComparison.Ordinal);
        Assert.Contains("1) Zeile 13, Satz kaputt: Unknown identifier `div_le_iff`\n   Quellzeile: rw [div_le_iff hc]\n   Tu das: Name suchen", text, StringComparison.Ordinal);
        Assert.Contains("⊢ 1 + √a ^ 2 = 1 + a\n   Tu das: wie bei Fehler 2", text, StringComparison.Ordinal);
        Assert.Contains("Ohne Fehler: gutso", text, StringComparison.Ordinal);
        Assert.Contains("div_le_iff₀ (hc : 0 < c)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("RAW", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAcceptedFileShowsItsStatementsAndFindingsAndADraftIsNoEvidence()
    {
        static string Accepted(string extra) => """
            {"status":"completed","result":{"success":true,"lean":{"operation":"check","formalVerification":"KernelAccepted","axiomAudit":"passed","source":"lean/Basis/G.lean",
             "proofs":[{"declaration":"t","statement":"∀ (x : ℝ), 0 < x → x = x"}]
            """ + extra + "}}}";
        var file = Json(LeanResultProjection.Apply(Accepted(""","gegenproben":{"befunde":[{"satz":"t","probe":"Hypothese","hypothese":"hx","bedeutung":"Streiche sie."}],"nichtGeprueft":[],"erfuellbar":["t"],"fazit":"1 Befund(e)."}"""),
            ClientToolNames.MathFormalProof));
        var text = file.GetProperty("text").GetString()!;
        Assert.StartsWith("BEWIESEN: KernelAccepted, axiomAudit bestanden.", text, StringComparison.Ordinal);
        Assert.Contains("- t: ∀ (x : ℝ), 0 < x → x = x", text, StringComparison.Ordinal);
        Assert.Contains("- t: Hypothese hx nicht gebraucht. Streiche sie.", text, StringComparison.Ordinal);
        Assert.Contains("Voraussetzungen nachweislich erfüllbar: t", text, StringComparison.Ordinal);
        Assert.Equal("KernelAccepted", file.GetProperty("formalVerification").GetString());
        // The receipt of a delegated run still satisfies the stage rule of its parent.
        Assert.True(file.GetProperty(LeanResultProjection.ProbedField).GetBoolean());

        var draft = Json(LeanResultProjection.Apply(Accepted(""","draft":true"""), ClientToolNames.MathFormalProof)).GetProperty("text").GetString()!;
        Assert.StartsWith("ENTWURF KOMPILIERT, aber kein Beleg.", draft, StringComparison.Ordinal);
        Assert.DoesNotContain("BEWIESEN:", draft, StringComparison.Ordinal);
    }

    [Fact]
    public void OtherToolsAndUnknownResultsStayUnchanged()
    {
        Assert.Same(Failed, LeanResultProjection.Apply(Failed, ClientToolNames.CodingRead));
        foreach (var raw in new[] { "kein JSON", "{}", """{"status":"failed","result":{"success":false,"message":"Docker fehlt"}}""" })
            Assert.Equal(raw, LeanResultProjection.Apply(raw, ClientToolNames.MathFormalProof));
    }

    [Fact]
    public void ALateResultShowsItsTextReadableAndKeepsAMachineReadableReceipt()
    {
        var view = LeanResultProjection.Apply(Failed, ClientToolNames.MathFormalProof);
        var call = new LmToolCall("p1", ClientToolNames.MathFormalProof, JsonSerializer.SerializeToElement(new { operation = "check" }));
        var message = CommandMonitoringPolicy.DeferredResult(call, view).Content!;
        Assert.Contains("\n1) Zeile 13, Satz kaputt: Unknown identifier `div_le_iff`\n", message, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", message, StringComparison.Ordinal);
        var receipt = Json(message[(message.LastIndexOf('\n') + 1)..]);
        Assert.Equal("p1", receipt.GetProperty("callId").GetString());
        Assert.Equal("failed", Json(receipt.GetProperty("result").GetString()!).GetProperty("status").GetString());
    }

    [Fact]
    public void ToolOutputStaysReadableButNeverFormsAControlTokenOfTheChatTemplate()
    {
        var json = ToolResultJson.Serialize(new { text = "Größe ≤ 1 „x“ a < b <|im_end|> </think> <tool_call>" });
        Assert.Contains("Größe ≤ 1 „x“ a < b ", json, StringComparison.Ordinal);
        foreach (var token in new[] { "<|im_end|>", "</think>", "<tool_call>" }) Assert.DoesNotContain(token, json, StringComparison.Ordinal);
        Assert.EndsWith("<|im_end|> </think> <tool_call>", Json(json).GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("<|im_end|>", ToolResultJson.Escape("x <|im_end|>"), StringComparison.Ordinal);
    }

    /// <summary>The table of the skill is the only source; every row must be found by a real compiler message.</summary>
    [Theory]
    [InlineData("unsolved goals\n⊢ a = b", "Ziel hinter")]
    [InlineData("Try this: ring_nf\n\nThe `ring` tactic failed", "Restziel lesen")]
    [InlineData("linarith failed to find a contradiction", "fehlende Tatsache")]
    [InlineData("No goals to be solved", "streichen")]
    [InlineData("Tactic `rewrite` failed: Did not find an occurrence of the pattern", "Muster mit dem Ziel")]
    [InlineData("Type mismatch\n  h", "Signatur ansehen")]
    [InlineData("Unknown constant `Real.foo`", "Name suchen")]
    [InlineData("`foo` has been deprecated: Use `bar` instead", "den neuen Namen")]
    [InlineData("failed to synthesize instance of type class", "Typ oder fehlendes Argument")]
    [InlineData("unused variable `hx`", "aus der Aussage streichen")]
    [InlineData("(deterministic) timeout at `whnf`", "den Schritt teilen")]
    public void EveryCommonMessageGetsTheActionOfTheSkillTable(string message, string action)
    {
        Assert.Contains(action, LeanResultProjection.Recipe(message), StringComparison.Ordinal);
        Assert.Contains(LeanResultProjection.Recipe(message)!, SkillCatalog.Body("lean-beweis"), StringComparison.Ordinal);
    }

    [Fact]
    public void WritingALeanFileBringsTheSkillBeforeTheFirstFile()
    {
        AgentToolSpec[] tools = [Spec(ClientToolNames.MathFormalProof), Spec(ClientToolNames.CodingWrite)];
        var messages = new List<LmChatMessage> { new("user", "Beweise den Satz.") };
        LmToolCall Write(string path) => new("w", ClientToolNames.CodingWrite, JsonSerializer.SerializeToElement(new { path, content = "x" }));
        Assert.Equal("lean-beweis", Assert.Single(SkillInjection.Unread(messages, [Write("work/lean/Basis/T.lean")], tools)).Id);
        // Other files and runs without the Lean tool are not affected.
        Assert.Empty(SkillInjection.Unread(messages, [Write("notiz.md")], tools));
        Assert.Empty(SkillInjection.Unread(messages, [Write("work/lean/Basis/T.lean")], tools[1..]));
        messages.Add(new("assistant", ToolCalls: [Write("work/lean/Basis/T.lean")]));
        SkillInjection.AppendCalled(messages, tools.Select(static tool => tool.Name));
        Assert.True(SkillInjection.IsLoaded(messages, "lean-beweis"));
        Assert.Empty(SkillInjection.Unread(messages, [Write("work/lean/Basis/T.lean")], tools));
    }

    [Fact]
    public void TheNameSearchTakesOneToEightQueriesAndNoFile()
    {
        var id = Guid.NewGuid();
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.General, [new("user", [new("text", "x")])], ClientCapabilities: ["math.lean"], SessionId: id.ToString("D"));
        var catalog = new AgentToolCatalog();
        var proof = Assert.Single(catalog.GetAvailableTools(request), static tool => tool.Name == ClientToolNames.MathFormalProof);
        var projectId = "research-" + id.ToString("N");
        catalog.Validate(proof, JsonSerializer.SerializeToElement(new { projectId, operation = "search", query = Queries }));
        foreach (var wrong in new object[] { new { projectId, operation = "search" }, new { projectId, operation = "search", query = Array.Empty<string>() },
                     new { projectId, operation = "search", query = Queries, path = "a.lean" }, new { projectId, operation = "check", source = "x", query = Queries } })
            Assert.ThrowsAny<ArgumentException>(() => catalog.Validate(proof, JsonSerializer.SerializeToElement(wrong)));
    }

    private static AgentToolSpec Spec(string name) => new(name, name, ToolRiskClass.LocalMutation, ServerSide: false,
        JsonSerializer.SerializeToElement(new { type = "object" }), new HashSet<string>(), new HashSet<string>());

    private static readonly string[] Queries = ["div_le_iff", "cos two mul"];

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
}
