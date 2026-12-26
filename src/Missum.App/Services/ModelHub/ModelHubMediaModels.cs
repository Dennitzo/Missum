using System.IO.Enumeration;

namespace Missum.App.Services.ModelHub;

/// <summary>What a model makes when it does not write text.</summary>
public enum HubMediaKind { Image, Video }

/// <summary>
/// Text-to-image and text-to-video repositories with the files their models need besides the transformer. Mirrors
/// FAMILIES in workers/coding/image_runtime.py: the native runtime draws only when the text encoder and the decoders
/// are there. A path may end in a wildcard, so a corrected file with a new version number is still found.
/// </summary>
public static class ModelHubMediaModels
{
    private sealed record Family(HubMediaKind Kind, (string Repo, string Path)[] Files);

    private static readonly Dictionary<string, Family> Repositories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["unsloth/MiniMax-H3-Image-GGUF"] = new(HubMediaKind.Image,
        [
            ("unsloth/MiniMax-H3-GGUF", "qwen3vl_32b_minimax_h3-Q4_K_M.gguf"),
            ("MiniMaxAI/MiniMax-H3-Image", "vae/diffusion_pytorch_model.safetensors"),
        ]),
        // Everything lies in the model's own repository: LTX's text encoder, the decoders for picture and sound
        // (the convolutional one: the runtime cannot run the diffusion decoder) and the upscaler for the second pass.
        ["unsloth/LTX-2.5-GGUF"] = new(HubMediaKind.Video,
        [
            ("unsloth/LTX-2.5-GGUF", "text_encoders/gemma4-12b-with-proj-ltx-2.5-bf16*.safetensors"),
            ("unsloth/LTX-2.5-GGUF", "vae/ltx-2.5-video-vae-conv-bf16*.safetensors"),
            ("unsloth/LTX-2.5-GGUF", "vae/ltx-2.5-audio-vae-bf16*.safetensors"),
            ("unsloth/LTX-2.5-GGUF", "latent_upscale_models/ltx-2.5-latent-spatial-upscaler-x2-bf16*.safetensors"),
        ]),
    };

    /// <summary>
    /// What a repository's models make, or null for language models: from the table above, else from the task
    /// Hugging Face lists for it.
    /// </summary>
    public static HubMediaKind? KindOf(string repo, string? pipelineTag = null) =>
        Repositories.TryGetValue(repo, out var family) ? family.Kind : pipelineTag?.ToLowerInvariant() switch
        {
            "text-to-image" or "image-to-image" or "unconditional-image-generation" => HubMediaKind.Image,
            "text-to-video" or "image-to-video" or "image-text-to-video" or "video-to-video" => HubMediaKind.Video,
            _ => null,
        };

    public static string Label(HubMediaKind kind) => kind == HubMediaKind.Video ? "Text to Video" : "Text to Image";

    /// <summary>True when Missum's native runtime can draw with this repository's models.</summary>
    public static bool IsSupported(string repo) => Repositories.ContainsKey(repo);

    /// <summary>The files a model needs besides its own; the path may hold a wildcard.</summary>
    public static IReadOnlyList<(string Repo, string Path)> CompanionsOf(string repo) =>
        Repositories.TryGetValue(repo, out var family) ? family.Files : [];

    public static bool Matches(string pattern, string path) => FileSystemName.MatchesSimpleExpression(pattern, path);

    /// <summary>A GGUF text encoder of an image model: stored next to the model, never a model of its own.</summary>
    public static bool IsCompanionFile(string fileName) =>
        Repositories.Values.Any(family => family.Files.Any(file => string.Equals(file.Path, fileName, StringComparison.OrdinalIgnoreCase)));

    /// <summary>A file of the model's own repository that every model in it needs.</summary>
    public static bool IsOwnCompanion(string repo, string path) =>
        CompanionsOf(repo).Any(file => string.Equals(file.Repo, repo, StringComparison.OrdinalIgnoreCase) && Matches(file.Path, path));

    /// <summary>Repositories outside unsloth that may be read because a model needs a file of theirs.</summary>
    public static bool IsCompanionRepository(string repo) =>
        Repositories.Values.Any(family => family.Files.Any(file => string.Equals(file.Repo, repo, StringComparison.OrdinalIgnoreCase)));
}
