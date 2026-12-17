using System.Text.Json;
using Missum.App.Services;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class UnrealVisionReviewTests
{
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public void ReviewRequiresAnalysisOfTheExactCurrentCapture(
        bool hasAnalysis, bool exactUpload, bool currentOperation, bool expected)
    {
        const string hash = "7871b8af2781b51837e046f95b05a2a14fdd1341f481d6389c28c9d1849482a5";
        var now = DateTimeOffset.UtcNow;
        var arguments = JsonSerializer.SerializeToElement(new
        {
            visionReview = new { verdict = "verified", operationId = "edit-1", analyzedSha256 = hash },
        });
        var steps = new List<AssistantToolStep>
        {
            new("capture", "unreal.view.capture", "completed", StartedAt: now,
                OutputJson: JsonSerializer.Serialize(new { operationId = currentOperation ? "edit-1" : "old", sha256 = hash })),
        };
        if (hasAnalysis)
        {
            steps.Add(new("analysis", "media.analyze", "completed", StartedAt: now.AddSeconds(1),
                OutputJson: JsonSerializer.Serialize(new
                {
                    analysis = "Die Szene zeigt die angeforderte Kamera.",
                    primaryUpload = new { sha256 = hash, exactRequestedUpload = exactUpload },
                })));
        }
        Assert.Equal(expected, MissumAiAssistantService.UnrealReviewHasVisionReceipt(arguments, steps, now));
    }

    [Theory]
    [InlineData("unreal.blueprint")]
    [InlineData("unreal.camera")]
    public void LaterChangeInvalidatesAnEarlierCapture(string mutation)
    {
        const string hash = "7871b8af2781b51837e046f95b05a2a14fdd1341f481d6389c28c9d1849482a5";
        var now = DateTimeOffset.UtcNow;
        var arguments = JsonSerializer.SerializeToElement(new
        {
            visionReview = new { verdict = "verified", operationId = "edit-1", analyzedSha256 = hash },
        });
        var steps = new[]
        {
            new AssistantToolStep("capture", "unreal.view.capture", "completed", StartedAt: now,
                OutputJson: JsonSerializer.Serialize(new { operationId = "edit-1", sha256 = hash })),
            new AssistantToolStep("analysis", "media.analyze", "completed", StartedAt: now.AddSeconds(1),
                OutputJson: JsonSerializer.Serialize(new
                {
                    analysis = "Sichtprüfung abgeschlossen.",
                    primaryUpload = new { sha256 = hash, exactRequestedUpload = true },
                })),
            new AssistantToolStep("edit", mutation, "completed", StartedAt: now.AddSeconds(2)),
        };

        Assert.False(MissumAiAssistantService.UnrealReviewHasVisionReceipt(arguments, steps, now));
    }

    [Fact]
    public void SavingOrReadingAfterTheCaptureKeepsTheReviewValidAndTheHashMayBeOmitted()
    {
        // E2E-Lauf vom 07.12.2026: Qwen4 speicherte die Karte nach der Aufnahme und ließ beim ersten
        // Bericht analyzedSha256 weg; beides darf die Prüfung des genau analysierten Bildes nicht kippen.
        const string hash = "0dccadf94f7c70a8f188593aa207fb3bcb17a819b55ba6b426520a4036dd5539";
        var now = DateTimeOffset.UtcNow;
        var steps = new[]
        {
            new AssistantToolStep("capture", "unreal.view.capture", "completed", StartedAt: now,
                OutputJson: JsonSerializer.Serialize(new { operationId = "shot-2", sha256 = hash })),
            new AssistantToolStep("analysis", "media.analyze", "completed", StartedAt: now.AddSeconds(1),
                OutputJson: JsonSerializer.Serialize(new
                {
                    analysis = "Würfel mit orangem Lichtschimmer auf dem Boden.",
                    primaryUpload = new { sha256 = hash, exactRequestedUpload = true },
                })),
            new AssistantToolStep("save", "unreal.level", "completed", StartedAt: now.AddSeconds(2),
                InputJson: JsonSerializer.Serialize(new { operation = "save", assetPath = "/Game/Maps/Szene" })),
            new AssistantToolStep("verify", "unreal.actor", "completed", StartedAt: now.AddSeconds(3),
                InputJson: JsonSerializer.Serialize(new { operation = "verify", actorName = "BP_Lichtschalter_C_0" })),
            new AssistantToolStep("types", "unreal.blueprint", "completed", StartedAt: now.AddSeconds(4),
                InputJson: JsonSerializer.Serialize(new { operation = "edit", edit = "node.types", assetPath = "/Game/BP" })),
        };
        var withoutHash = JsonSerializer.SerializeToElement(new
        {
            visionReview = new { verdict = "verified", operationId = "shot-2", summary = "ok" },
        });
        var wrongHash = JsonSerializer.SerializeToElement(new
        {
            visionReview = new { verdict = "verified", operationId = "shot-2", analyzedSha256 = new string('a', 64) },
        });

        Assert.Null(MissumAiAssistantService.UnrealReviewReceiptProblem(withoutHash, steps, now));
        // Der Adapter vergleicht selbst den Hash: Missum trägt ihn vor dem Weiterreichen nach.
        var completed = MissumAiAssistantService.CompleteReviewHash("unreal.status", withoutHash, steps, now);
        Assert.Equal(hash, completed.GetProperty("visionReview").GetProperty("analyzedSha256").GetString());
        Assert.Equal("ok", completed.GetProperty("visionReview").GetProperty("summary").GetString());
        Assert.Null(MissumAiAssistantService.UnrealReviewReceiptProblem(completed, steps, now));
        var otherShot = JsonSerializer.SerializeToElement(new
        {
            visionReview = new { verdict = "verified", operationId = "shot-1", summary = "ok" },
        });
        Assert.False(MissumAiAssistantService.CompleteReviewHash("unreal.status", otherShot, steps, now)
            .GetProperty("visionReview").TryGetProperty("analyzedSha256", out _));
        Assert.Contains("gehört nicht zur letzten Aufnahme",
            MissumAiAssistantService.UnrealReviewReceiptProblem(wrongHash, steps, now), StringComparison.Ordinal);

        var moved = steps.Append(new AssistantToolStep("place", "unreal.actor", "completed", StartedAt: now.AddSeconds(5),
            InputJson: JsonSerializer.Serialize(new { operation = "place", primitive = "cube" }))).ToArray();
        Assert.Contains("unreal.actor", MissumAiAssistantService.UnrealReviewReceiptProblem(withoutHash, moved, now),
            StringComparison.Ordinal);

        // The gateway analysed the views of the capture itself: its journaled step names the capture.
        var reviewedByGateway = new[]
        {
            steps[0],
            new AssistantToolStep("sight", "media.analyze", "completed", StartedAt: now.AddSeconds(1),
                OutputJson: JsonSerializer.Serialize(new
                {
                    analysis = "Vier Ansichten: Würfel steht auf dem Boden.",
                    primaryUpload = new { sha256 = new string('b', 64), exactRequestedUpload = true },
                    captureSha256 = hash,
                })),
        };
        Assert.Null(MissumAiAssistantService.UnrealReviewReceiptProblem(withoutHash, reviewedByGateway, now));
        // Looking through the viewport or the asset catalogue after the capture changes nothing in the picture.
        var looked = reviewedByGateway.Append(new AssistantToolStep("look", "unreal.camera", "completed", StartedAt: now.AddSeconds(2),
            InputJson: JsonSerializer.Serialize(new { operation = "view", orbit = new { yaw = 90 } })))
            .Append(new AssistantToolStep("find", "unreal.asset", "completed", StartedAt: now.AddSeconds(3),
            InputJson: JsonSerializer.Serialize(new { operation = "search", query = "eiche" }))).ToArray();
        Assert.Null(MissumAiAssistantService.UnrealReviewReceiptProblem(withoutHash, looked, now));

        var unanalyzed = new[] { steps[0] };
        Assert.Contains("noch nicht ausgewertet",
            MissumAiAssistantService.UnrealReviewReceiptProblem(withoutHash, unanalyzed, now), StringComparison.Ordinal);
    }
}
