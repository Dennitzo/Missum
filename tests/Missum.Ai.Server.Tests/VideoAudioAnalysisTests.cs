using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

public sealed class VideoAudioAnalysisTests
{
    [Fact]
    public void ATranscriptNamesTheTimeAndTheSpeakerOfEachPassage()
    {
        var speech = new TranscriptionResponse("", "de", 0.99,
        [
            new(1.25, 3.5, "Die Pumpe startet.", "Person 1"),
            new(3.5, 6, "Der Druck steigt.", "Person 1"),
            new(8, 10.125, "Und jetzt?", "Person 2"),
            new(70, 74, "Alles läuft."),
        ], "faster-whisper-large-v3");

        Assert.Equal(["[0:01] Person 1: Die Pumpe startet. Der Druck steigt.", "[0:08] Person 2: Und jetzt?", "[1:10] Alles läuft."],
            AgentToolExecutor.TranscriptLines(speech, null, null, 80).Select(static line => line.Text));
        // A section only gets what is said in it.
        Assert.Equal(["[0:08] Person 2: Und jetzt?"], AgentToolExecutor.TranscriptLines(speech, 7, 60, 80).Select(static line => line.Text));
    }

    [Fact]
    public void APictureOfAVideoNamesItsTimes()
    {
        Assert.Equal("Einzelbild bei 0.5 s", AgentToolExecutor.FrameNote(new Dictionary<string, string> { ["timecodeSeconds"] = "0.5" }, 12));
        Assert.Equal("Einzelbild bei 1:05, unverändert bis 2:00", AgentToolExecutor.FrameNote(
            new Dictionary<string, string> { ["timecodeSeconds"] = "65", ["untilSeconds"] = "120" }, 300));
        Assert.Equal("Einzelbilder, zeilenweise, bei 0:00, 0:10, 1:00", AgentToolExecutor.FrameNote(
            new Dictionary<string, string> { ["timecodeSeconds"] = "0", ["times"] = "0 10 60" }, 300));
    }
}
