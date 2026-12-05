using System.Globalization;
using Missum.Ai.Contracts;

namespace Missum.App.Services.ModelHub;

public enum ContextCapacitySource
{
    /// <summary>llama-fit-params on the downloaded files (the native supervisor).</summary>
    Checked,
    /// <summary>Another quantization of the model was checked; its growth per token is reused.</summary>
    ScaledFromChecked,
    /// <summary>Attention layout from the GGUF header before the download.</summary>
    GgufHeader,
    /// <summary>Only file size and parameter count.</summary>
    Parameters,
}

/// <summary>
/// The largest context limit that still fits, for the Model Hub's list. On one GPU it is measured against the
/// smaller of GPU0 and GPU1, so the other GPU holds a second instance at that limit as well. With
/// <see cref="MultiGpu"/> the layers are split over both GPUs. 0: not even a small window fits.
/// </summary>
public sealed record ContextCapacity(
    int MaxContext, bool Capped, ContextCapacitySource Source, long BytesPerToken, long FixedBytes, long CapacityBytes,
    string Label, string Detail, bool MultiGpu = false)
{
    public bool Exact => Source == ContextCapacitySource.Checked;
}

/// <summary>
/// One instance needs a fixed part (weights, projector, CUDA context, base buffers) plus a part that grows per
/// token of window (q8_0 KV cache, an MTP draft's second window, attention compute). The largest window is
/// where both together reach the free memory after the 2 GB reserve: of the smaller GPU, or of both GPUs
/// together when the layers are split (each GPU then keeps its own compute buffer and CUDA context).
/// </summary>
public static class ContextCapacityEstimator
{
    private const int Step = 1024;
    private const int SmallestWindow = 4096;
    private const long Gib = 1L << 30;
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    private static List<GpuInfo> PairGpus(SystemResourceSnapshot system)
    {
        var considered = system.Gpus.Where(g => g.Index is 0 or 1).ToList();
        if (considered.Count == 0 && system.Gpus.Count > 0) considered.Add(system.Gpus[0]);
        return considered;
    }

    /// <summary>Without the gateway's measured free memory: the smaller GPU's size minus the reserve.</summary>
    public static long DefaultCapacity(SystemResourceSnapshot system)
    {
        var considered = PairGpus(system);
        return considered.Count == 0 ? 0 : Math.Max(0, considered.Min(g => g.TotalBytes) - ModelFitEstimator.GpuReserve);
    }

    /// <summary>Without the gateway's measured free memory: both GPUs' sizes minus a reserve on each.</summary>
    public static long DefaultMultiCapacity(SystemResourceSnapshot system)
    {
        var considered = PairGpus(system);
        return considered.Count < 2 ? 0 : Math.Max(0, considered.Sum(g => g.TotalBytes - ModelFitEstimator.GpuReserve));
    }

    /// <summary>The supervisor's search on the downloaded files, or null when it had no answer.</summary>
    public static ContextCapacity? FromPlan(ModelPlacementPlan plan, SystemResourceSnapshot system, bool multiGpu = false)
    {
        if (multiGpu)
            return plan.MaxMultiGpuContext is { } split
                ? Describe(split, plan.MultiContextCapped, ContextCapacitySource.Checked, plan.MultiBytesPerToken ?? 0,
                    plan.MultiContextBytesPerToken ?? 0, plan.MultiDraftBytesPerToken ?? 0, plan.MultiComputeBytesPerToken ?? 0,
                    plan.MultiFixedBytes ?? 0, plan.MultiCapacityBytes ?? DefaultMultiCapacity(system), system, null, true)
                : null;
        if (plan.MaxSingleGpuContext is not { } window) return null;
        return Describe(window, plan.ContextCapped, ContextCapacitySource.Checked, plan.BytesPerToken ?? 0,
            plan.ContextBytesPerToken ?? 0, plan.DraftBytesPerToken ?? 0, plan.ComputeBytesPerToken ?? 0,
            plan.FixedBytes ?? 0, plan.CapacityBytes ?? DefaultCapacity(system), system, measuredLabel: null);
    }

    /// <summary>
    /// Another quantization of a checked model: the same growth per token, the fixed part with the weights scaled
    /// by the measured device share of the files (tables llama keeps in host memory stay out, as when measured).
    /// </summary>
    public static ContextCapacity? FromCheckedSibling(HubQuantization quantization, HubQuantization measured,
        ModelPlacementPlan plan, int maximum, SystemResourceSnapshot system, bool multiGpu = false)
    {
        var (fixedBytes, perToken, weights, capacity) = multiGpu
            ? (plan.MultiFixedBytes, plan.MultiBytesPerToken, plan.MultiWeightsBytes, plan.MultiCapacityBytes)
            : (plan.FixedBytes, plan.BytesPerToken, plan.WeightsBytes, plan.CapacityBytes);
        if (fixedBytes is not > 0 || perToken is not > 0 || weights is not > 0 || capacity is not > 0 || measured.ModelBytes <= 0) return null;
        var share = Math.Min(1.0, weights.Value / (double)measured.ModelBytes);
        var scaled = fixedBytes.Value - weights.Value + (long)(quantization.ModelBytes * share);
        return multiGpu
            ? Solve(scaled, perToken.Value, plan.MultiContextBytesPerToken ?? 0, plan.MultiDraftBytesPerToken ?? 0,
                plan.MultiComputeBytesPerToken ?? 0, capacity.Value, maximum, ContextCapacitySource.ScaledFromChecked, system, measured.Label, true)
            : Solve(scaled, perToken.Value, plan.ContextBytesPerToken ?? 0, plan.DraftBytesPerToken ?? 0,
                plan.ComputeBytesPerToken ?? 0, capacity.Value, maximum, ContextCapacitySource.ScaledFromChecked, system, measured.Label);
    }

    /// <summary>
    /// Per architecture, from llama-fit-params b12991 on the local models in E:\Huggingface\hub (2026-12-05, q8_0 KV,
    /// layer split over two Quadro RTX 8000): the measured KV per token relative to the GGUF-header formula (an
    /// indexer adds a quarter on Qwen4, compressed caches need far less on DeepSeek-V4 and Muse-Spark), the attention
    /// compute per token across two GPUs, and the share of the files that lands in GPU memory (Qwen's lazy PLE and
    /// DeepSeek-V4.1's Engram tables stay file-backed). Other architectures use the default row.
    /// </summary>
    private sealed record Calibration(double KvFactor, double ComputeSplitPerToken, double WeightShare);

    private static readonly Dictionary<string, Calibration> Calibrations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["qwen35"] = new(1.0, 12_300, 1.0),
        ["qwen4exp"] = new(1.25, 12_900, 0.7),
        ["qwen3vlmoe"] = new(1.35, 13_000, 1.0),
        ["deepseek4"] = new(0.08, 16_800, 1.0),
        ["deepseek41"] = new(0.96, 16_800, 0.56),
        ["muse-spark"] = new(0.26, 32_800, 1.0),
    };

    private static readonly Calibration DefaultCalibration = new(1.0, 14_000, 1.0);

    // On one GPU the compute grows a little more than half as fast as across two (Qwen4-35B-A3B: 7.3 KB vs 12.9 KB).
    private const double SingleComputeShare = 0.57;

    /// <summary>Without measured free memory: both GPUs after their reserve plus the RAM llama may use for offloaded layers.</summary>
    public static long DefaultOffloadCapacity(SystemResourceSnapshot system, long? gpuCapacity = null) =>
        (gpuCapacity is > 0 ? gpuCapacity.Value : system.Gpus.Count > 1 ? DefaultMultiCapacity(system) : DefaultCapacity(system))
        + Math.Max(0, (long)(system.RamTotalBytes * .85) - 8 * Gib);

    /// <summary>
    /// Before a download, and for every quantization without a check: the GGUF attention layout with the calibration
    /// of its architecture, else the parameter count. <paramref name="offload"/> counts the system RAM llama may use
    /// for layers that do not fit the GPUs (slower).
    /// </summary>
    public static ContextCapacity Estimate(HubQuantization quantization, long? parameters, GgufShape? shape,
        SystemResourceSnapshot system, int maximum, long? capacityBytes = null, bool multiGpu = false, bool offload = false)
    {
        var split = multiGpu || offload && system.Gpus.Count > 1;
        var capacity = offload ? DefaultOffloadCapacity(system, capacityBytes)
            : capacityBytes is > 0 ? capacityBytes.Value : split ? DefaultMultiCapacity(system) : DefaultCapacity(system);
        var calibration = shape is not null && Calibrations.TryGetValue(shape.Architecture, out var known) ? known : DefaultCalibration;
        var compute = calibration.ComputeSplitPerToken * (split ? 1 : SingleComputeShare);
        // Each GPU keeps a base compute buffer and a CUDA context (about 2 GiB together).
        var fixedBytes = (long)((quantization.ModelBytes * calibration.WeightShare + (quantization.TotalBytes - quantization.ModelBytes)) * 1.05)
            + (long)((split ? 2 : 1) * 2 * Gib);
        if (shape is not null)
        {
            var kv = (shape.KvBytesPerToken * calibration.KvFactor + 24) * 1.1;
            var draft = ModelFitEstimator.HasDraft(quantization, shape) ? kv : 0;
            return Solve(fixedBytes + (long)(shape.RecurrentStateBytes * 1.1), kv + draft + compute, kv, draft, compute,
                capacity, maximum, ContextCapacitySource.GgufHeader, system, null, split, offload);
        }
        // About 1.6 MB of q8_0 KV per billion parameters and 1k tokens; without a parameter count 6 % of the files at 32k.
        var kvPerToken = parameters is > 0 ? parameters.Value / 1e9 * 1.6e6 / 1024
            : quantization.ModelBytes * .06 / ModelFitEstimator.DefaultContext;
        return Solve(fixedBytes, kvPerToken + compute, kvPerToken, 0, compute,
            capacity, maximum, ContextCapacitySource.Parameters, system, null, split, offload);
    }

    private static ContextCapacity Solve(long fixedBytes, double perToken, double kv, double draft, double compute, long capacity,
        int maximum, ContextCapacitySource source, SystemResourceSnapshot system, string? measuredLabel, bool multiGpu = false,
        bool offload = false)
    {
        var window = perToken <= 0 || fixedBytes + perToken * SmallestWindow > capacity ? 0
            : (int)Math.Min(maximum, Math.Floor((capacity - fixedBytes) / perToken / Step) * Step);
        return Describe(window, window > 0 && window >= maximum, source, (long)perToken, (long)kv, (long)draft, (long)compute,
            fixedBytes, capacity, system, measuredLabel, multiGpu, offload);
    }

    /// <summary>"259k", "1M": a window in the list.</summary>
    public static string ShortTokens(int tokens) => tokens >= 1_000_000
        ? (tokens / 1e6).ToString("0.#", German) + "M"
        : Math.Round(tokens / 1000.0).ToString(CultureInfo.InvariantCulture) + "k";

    private static string Kilobytes(long bytes) => (bytes / 1024.0).ToString("0.#", German) + " KB";

    private static ContextCapacity Describe(int window, bool capped, ContextCapacitySource source, long perToken, long kv, long draft,
        long compute, long fixedBytes, long capacity, SystemResourceSnapshot system, string? measuredLabel, bool multiGpu = false,
        bool offload = false)
    {
        // Always in tokens; offload or the second GPU stand in the "Passt in VRAM" column beside it and in the tooltip.
        var suffix = multiGpu && !offload ? " · 2 GPUs" : "";
        var label = window <= 0 ? "–" : capped ? $"bis {ShortTokens(window)} Token (Max.){suffix}" : $"bis ca. {ShortTokens(window)} Token{suffix}";
        var tokens = window.ToString("N0", German);
        var lines = new List<string>
        {
            offload
                ? window <= 0 ? "Passt auch mit kleinem Kontext nicht in Grafik- und Arbeitsspeicher zusammen."
                    : capped ? $"Das Modellmaximum von {tokens} Token passt in Grafik- und Arbeitsspeicher zusammen (langsamer)."
                    : $"Größtes Kontextlimit mit Auslagerung in den Arbeitsspeicher: etwa {tokens} Token (langsamer)."
            : window <= 0 ? (multiGpu ? "Passt auch mit kleinem Kontext nicht auf beide GPUs." : "Passt auch mit kleinem Kontext nicht auf eine GPU.")
                : capped ? (multiGpu ? $"Das Modellmaximum von {tokens} Token passt auf beide GPUs verteilt." : $"Das Modellmaximum von {tokens} Token passt auf eine GPU.")
                : multiGpu ? $"Größtes Kontextlimit über beide GPUs verteilt: etwa {tokens} Token."
                : $"Größtes Kontextlimit, das auf eine GPU passt: etwa {tokens} Token.",
        };
        if (capacity > 0 && offload)
            lines.Add($"Gerechnet mit Grafikspeicher und nutzbarem Arbeitsspeicher: zusammen {ModelHubFormat.Gigabytes(capacity)} nach Reserven.");
        else if (capacity > 0)
            lines.Add(multiGpu
                ? $"Gerechnet mit beiden GPUs: zusammen {ModelHubFormat.Gigabytes(capacity)} frei nach je 2 GB Reserve. Jede GPU hält einen Teil der Schichten und eigene Rechenpuffer."
                : system.Gpus.Count > 1
                    ? $"Gerechnet gegen die kleinere GPU: {ModelHubFormat.Gigabytes(capacity)} frei nach 2 GB Reserve."
                        + (window > 0 ? " Bis zu diesem Limit passt eine zweite Instanz auf die andere GPU." : "")
                    : $"Gerechnet gegen die GPU: {ModelHubFormat.Gigabytes(capacity)} frei nach 2 GB Reserve.");
        if (perToken > 0)
        {
            var parts = new List<string>();
            if (kv > 0) parts.Add("KV-Cache " + Kilobytes(kv));
            if (draft > 0) parts.Add("MTP-Entwurf " + Kilobytes(draft));
            if (compute > 0) parts.Add("Rechenpuffer " + Kilobytes(compute));
            lines.Add($"Pro Token etwa {Kilobytes(perToken)}" + (parts.Count > 1 ? " (" + string.Join(", ", parts) + ")" : "")
                + (fixedBytes > 0 ? $", fester Anteil etwa {ModelHubFormat.Gigabytes(fixedBytes)}." : "."));
        }
        lines.Add(source switch
        {
            ContextCapacitySource.Checked => "Geprüft mit llama-fit-params auf den lokalen Dateien.",
            ContextCapacitySource.ScaledFromChecked => $"Hochgerechnet aus der geprüften Quantisierung {measuredLabel}. Nach dem Download prüft Missum genau.",
            ContextCapacitySource.GgufHeader => "Geschätzt aus Dateigröße und GGUF-Kopf, kalibriert an lokal gemessenen Modellen. Nach dem Download prüft Missum genau.",
            _ => "Geschätzt aus Dateigröße und Parametern. Nach dem Download prüft Missum genau.",
        });
        return new ContextCapacity(window, capped, source, perToken, fixedBytes, capacity, label, string.Join("\n", lines), multiGpu);
    }
}
