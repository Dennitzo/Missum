namespace Missum.App.Services.ModelHub;

/// <summary>
/// Text-to-image repositories and the files their models need from other repositories. Mirrors FAMILIES in
/// workers/coding/image_runtime.py: the native runtime draws only when the text encoder and the VAE are there.
/// </summary>
public static class ModelHubImageModels
{
    private static readonly Dictionary<string, (string Repo, string Path)[]> Repositories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["unsloth/MiniMax-H3-Image-GGUF"] =
        [
            ("unsloth/MiniMax-H3-GGUF", "qwen3vl_32b_minimax_h3-Q4_K_M.gguf"),
            ("MiniMaxAI/MiniMax-H3-Image", "vae/diffusion_pytorch_model.safetensors"),
        ],
    };

    /// <summary>A GGUF text encoder of an image model: stored next to the model, never a model of its own.</summary>
    public static bool IsCompanionFile(string fileName) =>
        Repositories.Values.Any(files => files.Any(file => string.Equals(file.Path, fileName, StringComparison.OrdinalIgnoreCase)));

    public static bool IsImageRepository(string repo) => Repositories.ContainsKey(repo);

    public static IReadOnlyList<(string Repo, string Path)> CompanionsOf(string repo) =>
        Repositories.TryGetValue(repo, out var files) ? files : [];

    /// <summary>Repositories outside unsloth that may be read because an image model needs a file of theirs.</summary>
    public static bool IsCompanionRepository(string repo) =>
        Repositories.Values.Any(files => files.Any(file => string.Equals(file.Repo, repo, StringComparison.OrdinalIgnoreCase)));
}
