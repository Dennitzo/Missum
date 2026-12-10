using Missum.App.Services.ModelHub;

namespace Missum.Tests;

/// <summary>
/// The Model Hub's memory estimate against a real load on the Unsloth llama.cpp build (b13069-mix, 2026-12-08):
/// DeepSeek-V4.1-Flash-1017 UD-IQ3_S from D:\Huggingface\hub, 258,560 tokens, q8_0 KV, fit over two Quadro RTX 8000
/// (48 GiB each) plus system RAM (223.87 GiB). Measured: llama-server working set 169.9 GiB, 47,805 MiB used on
/// GPU0 and GPU1, a session snapshot of 38,593 tokens with 77,959,476 bytes.
/// </summary>
public sealed class ModelHubUnslothCalibrationTests
{
    private const long Gib = 1L << 30;
    private const long Mib = 1L << 20;
    private const int LoadedContext = 258_560;
    private static readonly long MeasuredProcessBytes = (long)(169.9 * Gib) + 2 * 47_805 * Mib;
    private const double MeasuredKvBytesPerToken = 77_959_476 / 38_593.0;

    // Header of the repository: 40 blocks, one KV head of 512 (dense K+V would be 43,520 bytes per token).
    private static readonly GgufShape DeepSeek41 = new("deepseek41", 40, 40, 1, 512, 512, 384, 0, 0);

    private static readonly SystemResourceSnapshot Workstation = new(
        [new GpuInfo(0, "Quadro RTX 8000", 48 * Gib, 0), new GpuInfo(1, "Quadro RTX 8000", 48 * Gib, 0)],
        (long)(223.87 * Gib), (long)(29.22 * Gib));

    private static HubQuantization Iq3S(bool withDraft) => new("UD-IQ3_S",
    [
        new("UD-IQ3_S/DeepSeek-V4.1-Flash-1017-UD-IQ3_S-00001-of-00008.gguf", 5_780_886, null),
        new("UD-IQ3_S/DeepSeek-V4.1-Flash-1017-UD-IQ3_S-00002-of-00008.gguf", 49_714_948_320, null),
        new("UD-IQ3_S/DeepSeek-V4.1-Flash-1017-UD-IQ3_S-00003-of-00008.gguf", 49_249_617_536, null),
        new("UD-IQ3_S/DeepSeek-V4.1-Flash-1017-UD-IQ3_S-00004-of-00008.gguf", 49_262_124_864, null),
        new("UD-IQ3_S/DeepSeek-V4.1-Flash-1017-UD-IQ3_S-00005-of-00008.gguf", 49_616_016_928, null),
        new("UD-IQ3_S/DeepSeek-V4.1-Flash-1017-UD-IQ3_S-00006-of-00008.gguf", 49_262_122_592, null),
        new("UD-IQ3_S/DeepSeek-V4.1-Flash-1017-UD-IQ3_S-00007-of-00008.gguf", 15_235_610_176, null),
        new("UD-IQ3_S/DeepSeek-V4.1-Flash-1017-UD-IQ3_S-00008-of-00008.gguf", 161_284_798_692, null),
    ],
    withDraft
        ? [new("mmproj-F16.gguf", 971_004_064, null), new("dspark-DeepSeek-V4.1-Flash-1017-Q8_0.gguf", 7_976_914_240, null)]
        : [new("mmproj-F16.gguf", 971_004_064, null)]);

    private static ContextCapacity Offload(bool withDraft) =>
        ContextCapacityEstimator.Estimate(Iq3S(withDraft), null, DeepSeek41, Workstation, 1_048_576, offload: true);

    [Fact]
    public void TheEstimateMatchesTheLoadedModelWithinAFewPercentAndNeverBelow()
    {
        var estimate = Offload(withDraft: false);
        var atLoadedWindow = estimate.FixedBytes + estimate.BytesPerToken * (double)LoadedContext;
        Assert.InRange(atLoadedWindow / MeasuredProcessBytes, 1.0, 1.03);
    }

    [Fact]
    public void TheKvCacheIsTheCompressedOneOfTheUnslothBuild()
    {
        var estimate = Offload(withDraft: false);
        // At least the measured snapshot size, far below the dense header formula (about 48 KB with margin).
        Assert.InRange(estimate.KvBytesPerToken(), MeasuredKvBytesPerToken, 3_000);
        Assert.InRange(ContextCapacityEstimator.KvFactor("deepseek41"), MeasuredKvBytesPerToken / 43_520, 0.07);
    }

    [Fact]
    public void TheLoadedWindowFitsAndTheDSparkDraftIsCounted()
    {
        // 258,560 tokens ran on this PC without a draft, so the list must not offer less.
        var plain = Offload(withDraft: false);
        Assert.True(plain.MaxContext >= LoadedContext, $"window {plain.MaxContext}");
        // The runtime now loads the DSpark draft (--spec-type draft-dspark): its file and a draft window count.
        var withDraft = Offload(withDraft: true);
        Assert.InRange(withDraft.FixedBytes - plain.FixedBytes, (long)(7_976_914_240 * 1.05) - 2, (long)(7_976_914_240 * 1.05) + 2);
        Assert.True(withDraft.DraftBytesPerToken() > 0);
        Assert.InRange(withDraft.MaxContext, 200_000, plain.MaxContext - 1);
    }

    [Fact]
    public void AMeasurementOfTheRunningBuildReplacesTheTable()
    {
        var measured = ContextCapacityEstimator.Estimate(Iq3S(false), null, DeepSeek41, Workstation, 1_048_576, offload: true,
            measuredKvBytesPerToken: 2_020);
        Assert.InRange(measured.KvBytesPerToken(), 2_020 * 1.25 - 60, 2_020 * 1.25 + 60);
        Assert.Equal(2_020, NativeKvMeasurements.Parse("""
            {"version":1,"currentRuntime":"b","runtimes":{"a":{"architectures":{"deepseek41":{"bytesPerToken":46000}}},
             "b":{"architectures":{"deepseek41":{"bytesPerToken":2020}}}}}
            """).BytesPerToken("deepseek41"));
        Assert.Null(NativeKvMeasurements.Parse("{}").BytesPerToken("deepseek41"));
    }
}

internal static class ContextCapacityParts
{
    // The tooltip states the parts; the record keeps the whole growth per token and its KV and draft share.
    public static long KvBytesPerToken(this ContextCapacity capacity) => ParseKilobytes(capacity.Detail, "KV-Cache ");

    public static long DraftBytesPerToken(this ContextCapacity capacity) => ParseKilobytes(capacity.Detail, "MTP-Entwurf ");

    private static long ParseKilobytes(string detail, string label)
    {
        var start = detail.IndexOf(label, StringComparison.Ordinal);
        if (start < 0) return 0;
        start += label.Length;
        var end = detail.IndexOf(" KB", start, StringComparison.Ordinal);
        return (long)(double.Parse(detail[start..end], System.Globalization.CultureInfo.GetCultureInfo("de-DE")) * 1024);
    }
}
