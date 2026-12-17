using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

public sealed class UnrealVisionReviewTests
{
    [Fact]
    public async Task CompletionRequiresReviewOfTheLatestVisualChange()
    {
        using var context = new TestServerContext();
        var repository = new RunRepository(context.Database, new RunEventNotifier());
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.Coding,
            [new RunMessage("user", [new ContentPart("text", "Prüfe die Szene.")])])
        {
            CodingOptions = new CodingRunOptions(WorkspacePath: "C:/project"),
        };
        var runId = (await repository.CreateAsync(request, null)).Snapshot.RunId;
        async Task RecordAsync(string name, object receipt)
        {
            var id = Guid.NewGuid().ToString("N");
            await repository.SaveToolProposalAsync(new ToolProposal(id, runId, name, JsonSerializer.SerializeToElement(new { }),
                ToolRiskClass.LocalMutation, name, DateTimeOffset.UtcNow.AddMinutes(1)));
            Assert.True(await repository.SaveClientToolResultAsync(runId,
                new ClientToolResult(id, "completed", JsonSerializer.SerializeToElement(receipt))));
        }
        Task EditAsync(string id, bool requiresReview) => RecordAsync("unreal.blueprint",
            new { operationId = id, visualCheck = new { required = requiresReview } });
        Task ReviewAsync(string id, string verdict) => RecordAsync("unreal.status",
            new { visionReview = new { operationId = id, verdict, matchesCapture = true } });
        Task<string?> RepairAsync() => repository.GetUnrealCompletionRepairAsync(runId, CancellationToken.None);

        await EditAsync("logic", false);
        Assert.Null(await RepairAsync());
        await EditAsync("first", true);
        await ReviewAsync("old", "verified");
        Assert.Contains("fehlt", await RepairAsync());
        await ReviewAsync("first", "deviation");
        Assert.Contains("nach", await RepairAsync());
        await EditAsync("second", true);
        Assert.Contains("fehlt", await RepairAsync());
        await ReviewAsync("second", "verified");
        Assert.Null(await RepairAsync());
        await RecordAsync("unreal.camera", new { operationId = "camera", visualCheck = new { required = true } });
        Assert.Contains("fehlt", await RepairAsync());
        await ReviewAsync("camera", "verified");
        Assert.Null(await RepairAsync());

        // A capture whose views the gateway analysed itself carries the finding; no separate report is needed.
        Task CaptureAsync(string? verdict) => RecordAsync("unreal.view.capture",
            verdict is null ? new { operationId = "shot" } : new { operationId = "shot", review = new { verdict } });
        await EditAsync("third", true);
        await CaptureAsync(null);
        Assert.Contains("fehlt", await RepairAsync());
        await CaptureAsync("unclear");
        Assert.Contains("andere Blickwinkel", await RepairAsync());
        await CaptureAsync("verified");
        Assert.Null(await RepairAsync());
        await EditAsync("fourth", true);
        Assert.Contains("fehlt", await RepairAsync());
        await CaptureAsync("seen");
        Assert.Null(await RepairAsync());
        await EditAsync("fifth", true);
        await CaptureAsync("deviation");
        // Third inconclusive or deviating review of this run: the model reports the open finding instead of looping.
        Assert.Null(await RepairAsync());
        // The model's own report after looking at the same pictures overrides the automatic finding.
        await EditAsync("sixth", true);
        await CaptureAsync("verified");
        await ReviewAsync("sixth", "deviation");
        Assert.Null(await RepairAsync());
    }

    [Fact]
    public void CaptureWithUploadedViewsAsksForOneAnalysisOfAllViews()
    {
        string Id(char fill) => new(fill, 39);
        var capture = new ClientToolResult("p", "completed", JsonSerializer.SerializeToElement(new
        {
            operationId = "op", sha256 = "abc",
            images = new object[] { new { index = 1, uploadId = Id('a') }, new { index = 2, uploadId = Id('b') }, new { index = 3 } },
            sight = new { analyze = true, prompt = "Karte Lichtung, 3 Ansichten.", expect = "Drei Eichen stehen auf dem Boden.", question = "" },
        }));
        var request = SightReview.Request(capture);
        Assert.NotNull(request);
        Assert.Equal([Id('a'), Id('b')], request!.UploadIds);
        var prompt = SightReview.Prompt(request);
        Assert.Contains("Drei Eichen", prompt, StringComparison.Ordinal);
        Assert.Contains("Karte Lichtung", prompt, StringComparison.Ordinal);
        Assert.Contains("URTEIL: PASST", prompt, StringComparison.Ordinal);

        Assert.Equal("verified", SightReview.Verdict("Bild 1 zeigt drei Eichen.\nURTEIL: PASST", expected: true));
        Assert.Equal("deviation", SightReview.Verdict("Eine Eiche schwebt.\n**URTEIL: WEICHT AB**", expected: true));
        Assert.Equal("unclear", SightReview.Verdict("Zu dunkel.\nUrteil: unklar.", expected: true));
        Assert.Equal("unclear", SightReview.Verdict("Kein Schlusssatz.", expected: true));
        Assert.Equal("seen", SightReview.Verdict("Nichts Auffälliges.\nURTEIL: UNAUFFÄLLIG", expected: false));
        Assert.Equal("deviation", SightReview.Verdict("Würfel ohne Material.\nURTEIL: MANGEL", expected: false));

        // Asset previews are described, not judged like a scene: no floor, no light, no verdict line.
        var catalog = SightReview.Request(new ClientToolResult("p", "completed", JsonSerializer.SerializeToElement(new
        {
            uploadId = Id('c'),
            sight = new { analyze = true, prompt = "6 Assets.", expect = "", question = "Welcher Fels ist der größte?", kind = "catalog" },
        })));
        Assert.True(catalog!.Catalog);
        var catalogPrompt = SightReview.Prompt(catalog);
        Assert.Contains("Welcher Fels", catalogPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("URTEIL", catalogPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("schweben", catalogPrompt, StringComparison.Ordinal);
        Assert.Equal("seen", SightReview.Receipt(catalog, "SM_Rock_A: grauer Fels.", "m")["verdict"]!.GetValue<string>());
        Assert.False(request.Catalog);
        // Screenshots of an interface and generated pictures get their own checklist, not the 3D-scene one.
        var menu = SightReview.Request(new ClientToolResult("p", "completed", JsonSerializer.SerializeToElement(new
        {
            uploadId = Id('d'),
            sight = new { analyze = true, prompt = "Spielmenü.", expect = "Drei Buttons: Spielen, Optionen, Beenden.", question = "", kind = "ui" },
        })));
        Assert.Equal("ui", menu!.Kind);
        var menuPrompt = SightReview.Prompt(menu);
        Assert.Contains("Bedienelemente", menuPrompt, StringComparison.Ordinal);
        Assert.Contains("Drei Buttons", menuPrompt, StringComparison.Ordinal);
        Assert.Contains("URTEIL: PASST", menuPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("schweben", menuPrompt, StringComparison.Ordinal);
        var height = SightReview.Request(new ClientToolResult("p", "completed", JsonSerializer.SerializeToElement(new
        {
            uploadId = Id('e'), sight = new { analyze = true, prompt = "Höhenkarte.", kind = "image" },
        })));
        Assert.Contains("Treppen", SightReview.Prompt(height!), StringComparison.Ordinal);
        Assert.Equal("scene", SightReview.KindOf("unbekannt"));
        // Nothing to do: analysis switched off, a finding already present, or a failed capture.
        Assert.Null(SightReview.Request(new ClientToolResult("p", "completed",
            JsonSerializer.SerializeToElement(new { sight = new { analyze = false } }))));
        Assert.Null(SightReview.Request(new ClientToolResult("p", "completed",
            JsonSerializer.SerializeToElement(new { sight = new { analyze = true }, review = new { verdict = "seen" } }))));
        Assert.Null(SightReview.Request(new ClientToolResult("p", "failed",
            JsonSerializer.SerializeToElement(new { sight = new { analyze = true } }))));
        // Without uploads the request still exists, so the result says why no finding came back.
        Assert.Empty(SightReview.Request(new ClientToolResult("p", "completed",
            JsonSerializer.SerializeToElement(new { sight = new { analyze = true, uploadError = "Gateway nicht erreichbar." } })))!.UploadIds);
    }
}
