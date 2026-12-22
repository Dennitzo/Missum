using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Configuration;

public sealed class MissumAiServerOptions
{
    public const string SectionName = "MissumAiServer";

    public string DataDirectory { get; set; } = ResolveDefaultDataDirectory();

    public string ExpectedLanIp { get; set; } = "127.0.0.1";

    public string PublicUrl { get; set; } = "http://127.0.0.1:8080";

    public int GatewayPort { get; set; } = 8080;

    /// <summary>Advertise compact-v1 for new client runs after the paired runtime acceptance.
    /// Explicit per-run profile requests remain available for the isolated comparison.</summary>
    public bool EnableCompactContextProfile { get; set; }

    public Uri ModelRuntimeUri { get; set; } = new("http://host.docker.internal:8081", UriKind.Absolute);

    public string CodingModelRoot { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "huggingface", "hub");

    public string CodingModelId { get; set; } = string.Empty;

    public int CodingContextLength { get; set; } = ModelContextProfiles.Qwen38Maximum;

    public Uri SearxngUri { get; set; } = new("http://searxng:8080", UriKind.Absolute);

    public Uri SpeechWorkerUri { get; set; } = new("http://speech:8080", UriKind.Absolute);

    public Uri MediaWorkerUri { get; set; } = new("http://media:8080", UriKind.Absolute);

    public Uri ImageWorkerUri { get; set; } = new("http://image:8080", UriKind.Absolute);

    public string GeneralModelId { get; set; } = "gpt-oss-120b";

    public int GeneralContextLength { get; set; } = ModelContextProfiles.GptOss120BMaximum;

    public string VisionModelId { get; set; } = "qwen3-vl-30b-a3b-instruct";

    public int VisionContextLength { get; set; } = ModelContextProfiles.Qwen3VlMaximum;

    public string EmbeddingModelId { get; set; } = "text-embedding-bge-m3";

    public int EmbeddingContextLength { get; set; } = ModelContextProfiles.BgeM3Maximum;


    public int ModelTtlSeconds { get; set; } = 600;

    public int MaximumModelRounds { get; set; } = 12;

    public int MaximumToolCalls { get; set; } = 30;


    public int WorkspaceMaximumModelRounds { get; set; } = 64;

    public int CodingMaximumModelRounds { get; set; }

    public int CodingMaximumToolCalls { get; set; }

    /// <summary>
    /// Optional shared data root mounted into the media workers. This is normally
    /// identical to <see cref="DataDirectory"/> and is overridden only by isolated
    /// smoke hosts whose database and worker data must remain temporary.
    /// </summary>
    public string? WorkerDataDirectory { get; set; }

    public string DatabasePath => Path.Combine(DataDirectory, "database", "missum-ai-server.db");

    /// <summary>
    /// How long a database command waits for another writer. The database sits on a bind mount of the host, where a
    /// write can stall for several seconds while the disk is busy (a model being read, a large commit).
    /// </summary>
    public int DatabaseBusyTimeoutMilliseconds { get; set; } = 30_000;

    /// <summary>Only tests turn this off: their databases need not survive a power failure. No setting can change it.</summary>
    internal bool FlushDatabaseToDisk { get; set; } = true;

    public string UploadDirectory => Path.Combine(GetWorkerDataDirectory(), "uploads");

    public string ResolvedWorkerDataDirectory => GetWorkerDataDirectory();

    public string ArtifactDirectory => Path.Combine(DataDirectory, "artifacts");

    public string WorkerArtifactDirectory => Path.Combine(GetWorkerDataDirectory(), "artifacts", "worker");

    public string LogDirectory => Path.Combine(DataDirectory, "logs");

    private string GetWorkerDataDirectory() => string.IsNullOrWhiteSpace(WorkerDataDirectory)
        ? Path.GetFullPath(DataDirectory)
        : Path.GetFullPath(WorkerDataDirectory);

    public static string ResolveDefaultDataDirectory()
    {
        var requested = Environment.GetEnvironmentVariable("MISSUM_AI_DATA_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(requested))
        {
            return Path.GetFullPath(requested);
        }

        return OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Missum-AI-Stack")
            : "/data";
    }
}
