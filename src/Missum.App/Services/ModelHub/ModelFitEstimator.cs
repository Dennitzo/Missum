namespace Missum.App.Services.ModelHub;

public enum ModelFitLevel
{
    /// <summary>Fits completely into one GPU's memory.</summary>
    SingleGpu,
    /// <summary>Fits completely into VRAM when spread across several GPUs (layer split).</summary>
    MultiGpu,
    /// <summary>Runs with part of the layers in system RAM.</summary>
    Offload,
    /// <summary>Does not fit even with VRAM and RAM together.</summary>
    Insufficient,
}

public sealed record ModelFit(ModelFitLevel Level, long NeededBytes, long VramBytes, long RamPartBytes, int GpuCount, string Label, string Detail);

/// <summary>
/// Estimates whether a quantization runs on this PC, in the spirit of the native runtime's
/// placement (catalog.py estimate_replica_bytes / choose_single_gpu): the weights plus about 5 %
/// overhead, the q8_0 KV cache for a 32k context and a reserve per GPU. Totals, not free memory,
/// are compared, because the runtime unloads other models before it loads one.
/// </summary>
public static class ModelFitEstimator
{
    public const int DefaultContext = 32_768;
    private const long Gib = 1L << 30;
    internal const long GpuReserve = 2 * Gib;
    internal const long SystemReserve = 8 * Gib;
    private const double UsableRamShare = .85;

    /// <summary>Memory a quantization needs at the default context.</summary>
    public static long Needed(HubQuantization quantization, long? parameters) => Needed(quantization, parameters, DefaultContext);

    /// <summary>Memory a quantization needs at a context length.</summary>
    public static long Needed(HubQuantization quantization, long? parameters, int context)
    {
        var weights = (long)(quantization.TotalBytes * 1.05);
        // Without layer metadata before the download, the q8_0 KV cache is approximated from the
        // parameter count (about 1.6 MB per billion parameters and 1k tokens), never below 6 % of
        // the files at 32k tokens. Hybrid attention models need less; the native pre-check after
        // the download measures the real value.
        var kv = parameters is > 0
            ? (long)(parameters.Value / 1e9 * 1.6e6 * (context / 1024.0))
            : 0;
        kv = Math.Max(kv, (long)(quantization.ModelBytes * .06 * context / DefaultContext));
        return weights + kv + 512L * 1024 * 1024;
    }

    /// <summary>
    /// One instance at a context from the GGUF attention layout, counted like the native pre-check: weights,
    /// q8_0 KV of the attention layers only, compute buffers that grow with window × micro batch (measured on
    /// Qwen4-35B-A3B and Qwen3VL-30B-A3B), a second window for an MTP draft, and the CUDA context.
    /// </summary>
    public static long Needed(HubQuantization quantization, GgufShape shape, int context)
    {
        var weights = (long)(quantization.TotalBytes * 1.05);
        // Compressed caches (DeepSeek-V4/V4.1 on the Unsloth build, Muse-Spark) are a fraction of the header formula.
        var kv = (long)((shape.KvBytesPerToken * ContextCapacityEstimator.KvFactor(shape.Architecture) + 24) * (double)context * 1.1)
            + (long)(shape.RecurrentStateBytes * 1.1);
        var compute = (long)(1.5 * Gib) + (long)(context * (double)shape.MicroBatch * 2.5);
        var draft = HasDraft(quantization, shape) ? kv : 0;
        return weights + kv + compute + draft + 512L * 1024 * 1024;
    }

    /// <summary>A draft the runtime loads with the model: an MTP head or companion, or a DSpark/DFlash draft.</summary>
    internal static bool HasDraft(HubQuantization quantization, GgufShape shape) =>
        shape.NextnLayers > 0 || quantization.Companions.Any(c => ModelHubQuantizations.IsDraft(c.Path));

    /// <summary>
    /// The fit from the per-token context estimate, which knows the tables llama leaves in the files and the measured
    /// growth per token: one GPU as soon as the default window fits there, both GPUs only when it does not. Without a
    /// window on either, the window with system RAM decides: offload as soon as any window fits there, else too
    /// large. Without that estimate the size estimate stays.
    /// </summary>
    public static ModelFit FromCapacity(ModelFit fit, ContextCapacity? oneGpu, ContextCapacity? split, SystemResourceSnapshot system,
        ContextCapacity? offload = null)
    {
        var gpus = system.Gpus;
        if (gpus.Count > 0 && oneGpu is { } one && FitsDefaultWindow(one))
        {
            var needed = NeededAtDefault(one);
            return new ModelFit(ModelFitLevel.SingleGpu, needed, needed, 0, 1, "Passt in VRAM",
                $"Braucht etwa {ModelHubFormat.Gigabytes(needed)} – passt auf eine GPU ({ModelHubFormat.Gigabytes(gpus.Min(g => g.TotalBytes))}).");
        }
        if (gpus.Count > 1 && split is { } two && FitsDefaultWindow(two))
        {
            var needed = NeededAtDefault(two);
            return new ModelFit(ModelFitLevel.MultiGpu, needed, needed, 0, gpus.Count, $"Passt in VRAM · {gpus.Count} GPUs",
                $"Braucht etwa {ModelHubFormat.Gigabytes(needed)} – passt nicht auf eine GPU und wird auf {gpus.Count} GPUs verteilt ({ModelHubFormat.Gigabytes(system.VramTotalBytes)} VRAM).");
        }
        if (offload is null) return fit;
        // Like the "+ RAM" window beside it: offload whenever a window fits VRAM and RAM together.
        var vram = Math.Max(0, gpus.Sum(g => g.TotalBytes - GpuReserve));
        var ram = Math.Max(0, (long)(system.RamTotalBytes * UsableRamShare) - SystemReserve);
        if (offload.MaxContext > 0)
        {
            var needed = NeededAtDefault(offload);
            var inRam = Math.Max(0, needed - vram);
            return new ModelFit(ModelFitLevel.Offload, needed, Math.Min(needed, vram), inRam, gpus.Count, "Offload VRAM + RAM",
                gpus.Count == 0
                    ? $"Braucht etwa {ModelHubFormat.Gigabytes(needed)} – läuft ohne GPU nur im Arbeitsspeicher (langsam)."
                    : $"Braucht etwa {ModelHubFormat.Gigabytes(needed)} – {ModelHubFormat.Gigabytes(Math.Min(needed, vram))} im VRAM, etwa {ModelHubFormat.Gigabytes(inRam)} im RAM (langsamer).");
        }
        var tooLarge = offload.FixedBytes > 0 ? offload.FixedBytes : fit.NeededBytes;
        return new ModelFit(ModelFitLevel.Insufficient, tooLarge, vram, Math.Max(0, tooLarge - vram), gpus.Count, "Zu groß",
            $"Braucht etwa {ModelHubFormat.Gigabytes(tooLarge)} – mehr als VRAM ({ModelHubFormat.Gigabytes(system.VramTotalBytes)}) und nutzbarer RAM ({ModelHubFormat.Gigabytes(ram)}) zusammen.");
    }

    /// <summary>The default window, or the model's whole maximum when that is smaller, fits.</summary>
    public static bool FitsDefaultWindow(ContextCapacity? capacity) =>
        capacity is not null && (capacity.MaxContext >= DefaultContext || capacity.Capped && capacity.MaxContext > 0);

    private static long NeededAtDefault(ContextCapacity capacity) =>
        capacity.FixedBytes + capacity.BytesPerToken * Math.Min(DefaultContext, capacity.MaxContext);

    /// <summary>
    /// An image or video model draws on one GPU: its transformer plus the sampling buffers, while the text encoder
    /// waits in system memory between its turns (as image_runtime.py required_bytes estimates it).
    /// </summary>
    public static ModelFit Media(HubMediaKind kind, HubQuantization quantization, SystemResourceSnapshot system)
    {
        var video = kind == HubMediaKind.Video;
        var name = video ? "Videomodell" : "Bildmodell";
        var encoder = quantization.Companions.Select(c => c.Size).DefaultIfEmpty().Max();
        var needed = Math.Max(quantization.ModelBytes + (video ? 12 : 8) * Gib, encoder + 2 * Gib);
        var largest = system.Gpus.Count == 0 ? 0 : system.Gpus.Max(g => g.TotalBytes);
        return needed <= largest
            ? new(ModelFitLevel.SingleGpu, needed, needed, 0, 1, "Passt in VRAM",
                $"{name}: braucht etwa {ModelHubFormat.Gigabytes(needed)} auf einer GPU; ein geladenes Sprachmodell weicht dafür, wenn es eng wird.")
            : new(ModelFitLevel.Insufficient, needed, largest, needed - largest, system.Gpus.Count, "Zu groß",
                $"{name}: braucht etwa {ModelHubFormat.Gigabytes(needed)} auf einer GPU.");
    }

    public static ModelFit Estimate(HubQuantization quantization, long? parameters, SystemResourceSnapshot system)
    {
        var needed = Needed(quantization, parameters);
        var gpus = system.Gpus;
        var largest = gpus.Count == 0 ? 0 : gpus.Max(g => g.TotalBytes);
        if (gpus.Count > 0 && needed <= largest - GpuReserve)
            return new ModelFit(ModelFitLevel.SingleGpu, needed, needed, 0, 1, "Passt in VRAM",
                $"Braucht etwa {ModelHubFormat.Gigabytes(needed)} – passt auf eine GPU ({ModelHubFormat.Gigabytes(largest)}).");

        var vram = Math.Max(0, gpus.Sum(g => g.TotalBytes - GpuReserve));
        if (gpus.Count > 1 && needed <= vram)
            return new ModelFit(ModelFitLevel.MultiGpu, needed, needed, 0, gpus.Count, $"Passt in VRAM · {gpus.Count} GPUs",
                $"Braucht etwa {ModelHubFormat.Gigabytes(needed)} – wird auf {gpus.Count} GPUs verteilt ({ModelHubFormat.Gigabytes(system.VramTotalBytes)} VRAM).");

        var ram = Math.Max(0, (long)(system.RamTotalBytes * UsableRamShare) - SystemReserve);
        if (needed <= vram + ram)
        {
            var inRam = needed - vram;
            return new ModelFit(ModelFitLevel.Offload, needed, vram, inRam, gpus.Count, "Offload VRAM + RAM",
                gpus.Count == 0
                    ? $"Braucht etwa {ModelHubFormat.Gigabytes(needed)} – läuft ohne GPU nur im Arbeitsspeicher (langsam)."
                    : $"Braucht etwa {ModelHubFormat.Gigabytes(needed)} – {ModelHubFormat.Gigabytes(vram)} im VRAM, etwa {ModelHubFormat.Gigabytes(inRam)} im RAM (langsamer).");
        }
        return new ModelFit(ModelFitLevel.Insufficient, needed, vram, Math.Max(0, needed - vram), gpus.Count, "Zu groß",
            $"Braucht etwa {ModelHubFormat.Gigabytes(needed)} – mehr als VRAM ({ModelHubFormat.Gigabytes(system.VramTotalBytes)}) und nutzbarer RAM ({ModelHubFormat.Gigabytes(ram)}) zusammen.");
    }
}
