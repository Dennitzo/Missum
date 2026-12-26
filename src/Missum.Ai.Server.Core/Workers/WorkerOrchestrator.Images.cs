using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Workers;

/// <summary>How far an ordered image or video is (Step counts the finished steps); <see cref="Describe"/> is the text people and the agent read.</summary>
public sealed record ImageDrawingProgress(string Phase, int Image = 0, int Count = 0, int Step = 0, int Steps = 0, bool Video = false)
{
    private string Noun => Video ? "Video" : "Bild";
    private string Place => Count > 1 ? $"{Noun} {Image} von {Count} · " : "";

    public string Describe() => Phase switch
    {
        "installing" => "Laufzeit wird einmalig geladen (etwa 1 GB)",
        "waiting" => $"wartet, bis das vorige {Noun} fertig ist",
        "drawing" => Place + $"Schritt {Math.Min(Step + 1, Steps)} von {Steps}",
        "finishing" => Place + (Video ? "Einzelbilder und Ton werden berechnet" : "wird fertiggestellt"),
        "encoding" => Place + "wird als MP4 gespeichert",
        "joining" => "Film wird zusammengefügt",
        _ => Image > 1 ? $"{Noun} {Image} von {Count} · wird vorbereitet" : $"{Noun}modell wird geladen",
    };
}

public sealed partial class WorkerOrchestrator
{
    /// <summary>Stores a picture the native image runtime returned as an artifact.</summary>
    public async Task<ArtifactDescriptor> ImportGeneratedImageAsync(byte[] data, string fileName,
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        Directory.CreateDirectory(_options.WorkerArtifactDirectory);
        var source = Path.Combine(_options.WorkerArtifactDirectory, $"image-{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllBytesAsync(source, data, cancellationToken).ConfigureAwait(false);
            return await _artifacts.ImportAsync(source, fileName, "image/png", metadata, cancellationToken).ConfigureAwait(false);
        }
        finally { File.Delete(source); }
    }
}
