namespace Missum.Ai.Contracts;

/// <summary>
/// How a local model would load with a context limit, decided before loading: on GPU0 with a
/// subagent replica on GPU1, on GPU0 alone, or across all GPUs. <see cref="Placement"/> is
/// "single-gpu", "multi-gpu", "not-applicable" (embedding models) or "unknown".
/// <see cref="RequiredBytes"/> is one instance plus the GPU reserve; <see cref="WeightsBytes"/> the part of
/// it that the weights take on the device (host-backed tables excluded).
/// </summary>
public sealed record ModelPlacementPlan(
    string ModelId, int ContextLength, string Placement, bool SubagentPossible,
    long? RequiredBytes = null, string? Source = null, long? WeightsBytes = null)
{
    public const string SingleGpu = "single-gpu";
    public const string MultiGpu = "multi-gpu";

    public bool IsKnown => Placement is SingleGpu or MultiGpu;

    /// <summary>
    /// The largest window (in steps of 1024 tokens) at which one instance plus the reserve fits the smaller of
    /// GPU0 and GPU1, so the other GPU holds a second instance as well. 0: not even a small window fits one GPU.
    /// </summary>
    public int? MaxSingleGpuContext { get; init; }

    /// <summary><see cref="MaxSingleGpuContext"/> is the model's own maximum; more would still fit.</summary>
    public bool ContextCapped { get; init; }

    public int? ModelMaximumContext { get; init; }

    /// <summary>Growth of one instance per token of window near <see cref="MaxSingleGpuContext"/>, and its parts.</summary>
    public long? BytesPerToken { get; init; }

    public long? ContextBytesPerToken { get; init; }

    public long? ComputeBytesPerToken { get; init; }

    public long? DraftBytesPerToken { get; init; }

    /// <summary>The part of one instance that does not grow with the window (weights, projector, CUDA, base buffers).</summary>
    public long? FixedBytes { get; init; }

    /// <summary>Free bytes of the smaller GPU after the reserve, and that GPU's index.</summary>
    public long? CapacityBytes { get; init; }

    public int? CapacityGpu { get; init; }

    /// <summary>The same values with the layers split over GPU0 and GPU1, each GPU within its own free memory.</summary>
    public int? MaxMultiGpuContext { get; init; }

    public bool MultiContextCapped { get; init; }

    public long? MultiBytesPerToken { get; init; }

    public long? MultiContextBytesPerToken { get; init; }

    public long? MultiComputeBytesPerToken { get; init; }

    public long? MultiDraftBytesPerToken { get; init; }

    public long? MultiFixedBytes { get; init; }

    public long? MultiWeightsBytes { get; init; }

    /// <summary>Free bytes of GPU0 and GPU1 together, after the reserve on each.</summary>
    public long? MultiCapacityBytes { get; init; }

    public static ModelPlacementPlan Unavailable(string modelId, string reason) =>
        new(modelId, 0, "unknown", false, Source: reason);
}
