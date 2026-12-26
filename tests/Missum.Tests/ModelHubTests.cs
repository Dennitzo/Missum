using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.App.Services.ModelHub;

namespace Missum.Tests;

public sealed class ModelHubTests
{
    private const long Gb = 1_000_000_000;

    [Fact]
    public void GroupsRootFilesFoldersAndSplitPartsIntoQuantizations()
    {
        var files = new[]
        {
            new HubFile("README.md", 10, null),
            new HubFile("gemma-3-27b-it-Q4_K_M.gguf", 16 * Gb, "a"),
            new HubFile("gemma-3-27b-it-UD-IQ1_M.gguf", 8 * Gb, "b"),
            new HubFile("mmproj-F16.gguf", 800_000_000, "c"),
            new HubFile("mmproj-BF16.gguf", 800_000_000, "d"),
            new HubFile("BF16/gemma-3-27b-it-BF16-00002-of-00002.gguf", 20 * Gb, "e"),
            new HubFile("BF16/gemma-3-27b-it-BF16-00001-of-00002.gguf", 30 * Gb, "f"),
            new HubFile("UD-Q2_K_XL/gemma-3-27b-it-UD-Q2_K_XL-00001-of-00003.gguf", 9 * Gb, "g"),
            new HubFile("UD-Q2_K_XL/gemma-3-27b-it-UD-Q2_K_XL-00002-of-00003.gguf", 9 * Gb, "h"),
            new HubFile("imatrix_unsloth.gguf", 100, "i"),
            new HubFile("mtp-gemma-Q8_0.gguf", 2 * Gb, "j"),
            new HubFile("Mainline_Support/x.gguf", 1, "k"),
            new HubFile("dspark-gemma-Q8_0.gguf", 500_000_000, "l"),
            new HubFile("dspark/dspark-gemma-BF16.gguf", 650_000_000, "m"),
        };
        var groups = ModelHubQuantizations.Group(files);
        // The incomplete UD-Q2_K_XL (2 of 3 parts) is not offered; mmproj, mtp, imatrix are no models.
        Assert.Equal(["UD-IQ1_M", "Q4_K_M", "BF16"], groups.Select(g => g.Label));
        var bf16 = groups.Single(g => g.Label == "BF16");
        Assert.Equal("BF16/gemma-3-27b-it-BF16-00001-of-00002.gguf", bf16.Primary.Path);
        Assert.Equal(2, bf16.Parts.Count);
        // The vision projector comes along (the 16-bit one), found walking up from the folder.
        // Plus exactly one draft head: an MTP head before other draft kinds.
        Assert.Equal(["mmproj-F16.gguf", "mtp-gemma-Q8_0.gguf"], bf16.Companions.Select(c => c.Path));
        Assert.Equal(52 * Gb + 800_000_000, bf16.TotalBytes);
    }

    [Fact]
    public void DflashDraftsBelongToTheirModelInsteadOfBeingAModelOfTheirOwn()
    {
        // The real unsloth/Muse-Glimmer-1.5-30B-GGUF layout: the hub listed "dflash-Muse-Glimmer-1" as a model
        // with vision, and the Glimmer quantizations came without their draft.
        var files = new[]
        {
            new HubFile("Muse-Glimmer-1.5-30B-Q8_0.gguf", 29_612_982_336, "a"),
            new HubFile("Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf", 15_690_000_000, "b"),
            new HubFile("dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf", 1_880_000_000, "c"),
            new HubFile("dflash/dflash-Muse-Glimmer-1.5-30B-BF16.gguf", 5_560_000_000, "d"),
            new HubFile("dflash/dflash-Muse-Glimmer-1.5-30B-NVFP4.gguf", 1_880_000_000, "e"),
            new HubFile("dflash/dflash-Muse-Glimmer-1.5-30B-Q8_0.gguf", 2_960_000_000, "f"),
            new HubFile("mmproj-Muse-Glimmer-1.5-30B-BF16.gguf", 3_852_786_720, "g"),
            new HubFile("mmproj-Muse-Glimmer-1.5-30B-Q8_0.gguf", 2_060_000_000, "h"),
        };
        var groups = ModelHubQuantizations.Group(files);
        Assert.Equal(["UD-Q4_K_XL", "Q8_0"], groups.Select(g => g.Label));
        // Every quantization brings the 8-bit DFlash draft along (fast and supported on Turing, unlike BF16/NVFP4).
        Assert.All(groups, quantization => Assert.Equal("dflash/dflash-Muse-Glimmer-1.5-30B-Q8_0.gguf",
            Assert.Single(quantization.Companions, companion => ModelHubQuantizations.IsDraft(companion.Path)).Path));
        Assert.True(ModelHubQuantizations.IsDraft("dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf"));
    }

    [Fact]
    public void OnlyOneSelfContainedEightBitMtpHeadIsDownloaded()
    {
        // The real unsloth/Qwen3.8-Flash-Next-GGUF layout.
        var files = new[]
        {
            new HubFile("MTP/mtp-Qwen3.8-Flash-Next-BF16.gguf", 7_770_760_320, "a"),
            new HubFile("MTP/mtp-Qwen3.8-Flash-Next-Q4_K_M.gguf", 2_786_204_800, "b"),
            new HubFile("MTP/mtp-Qwen3.8-Flash-Next-Q8_0.gguf", 4_137_429_120, "c"),
            new HubFile("MTP/mtp-Qwen3.8-Flash-Next-shared-BF16.gguf", 5_227_963_456, "d"),
            new HubFile("MTP/mtp-Qwen3.8-Flash-Next-shared-Q4_K_M.gguf", 1_907_151_936, "e"),
            new HubFile("MTP/mtp-Qwen3.8-Flash-Next-shared-Q8_0.gguf", 2_786_568_256, "f"),
            new HubFile("mmproj-BF16.gguf", 907_542_944, "g"),
            new HubFile("mmproj-F16.gguf", 904_004_000, "h"),
            new HubFile("mtp-Qwen3.8-Flash-Next-Q8_0.gguf", 4_137_429_120, "c"),
            new HubFile("Q8_0/Qwen3.8-Flash-Next-Q8_0-00001-of-00002.gguf", 10, "i"),
            new HubFile("Q8_0/Qwen3.8-Flash-Next-Q8_0-00002-of-00002.gguf", 20, "j"),
        };
        var q8 = Assert.Single(ModelHubQuantizations.Group(files));
        Assert.Equal("Q8_0", q8.Label);
        Assert.Equal(["mmproj-F16.gguf", "mtp-Qwen3.8-Flash-Next-Q8_0.gguf"], q8.Companions.Select(c => c.Path));
        // Without an 8-bit head the 16-bit F16 one wins over BF16 (no BF16 hardware on Turing).
        Assert.Equal("MTP/mtp-m-F16.gguf", Assert.Single(ModelHubQuantizations.Draft(
            [new HubFile("MTP/mtp-m-BF16.gguf", 8, null), new HubFile("MTP/mtp-m-F16.gguf", 8, null), new HubFile("MTP/mtp-m-shared-Q8_0.gguf", 3, null)])).Path);
        Assert.Empty(ModelHubQuantizations.Draft([new HubFile("MTP/mtp-m-shared-Q8_0.gguf", 3, null)]));
    }

    [Fact]
    public void ModelVariantsWithTheSameQuantizationGetOneDistinctEntryEach()
    {
        // The real unsloth/LTX-2.5-GGUF layout: the dev model at the root, the distilled one in a
        // folder, the same eleven quantizations for both (equal sizes, different SHA-256), plus
        // safetensors side files (transformer, VAE, text encoder) that are no GGUF quantization.
        string[] quants = ["BF16", "Q2_K", "Q3_K_M", "Q4_K_M", "Q5_K_M", "Q6_K", "Q8_0", "UD-Q2_K_XL", "UD-Q3_K_XL", "UD-Q4_K_XL", "UD-Q5_K_XL"];
        var files = new List<HubFile>
        {
            new("README.md", 33_795, null),
            new("diffusion_models/ltx-2.5-22b-dev-transformer-bf16.safetensors", 42_018_190_584, "s1"),
            new("text_encoders/gemma4-12b-with-proj-ltx-2.5-bf16.safetensors", 26_263_858_182, "s2"),
            new("vae/ltx-2.5-video-vae-conv-bf16.safetensors", 1_452_269_922, "s3"),
        };
        for (var index = 0; index < quants.Length; index++)
        {
            files.Add(new HubFile($"ltx-2.5-22b-dev-{quants[index]}.gguf", (index + 1) * Gb, "dev" + quants[index]));
            files.Add(new HubFile($"distilled/ltx-2.5-22b-distilled-{quants[index]}.gguf", (index + 1) * Gb, "distilled" + quants[index]));
        }

        var groups = ModelHubQuantizations.Group(files);

        // Download jobs and status rows are keyed by the label, so no two entries may share one.
        Assert.Equal(groups.Count, groups.Select(g => g.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(quants.Length * 2, groups.Count);
        var q4 = groups.Where(g => g.Label.StartsWith("Q4_K_M", StringComparison.Ordinal)).ToList();
        Assert.Equal(["Q4_K_M · dev", "Q4_K_M · distilled"], q4.Select(g => g.Label));
        Assert.Equal(["ltx-2.5-22b-dev-Q4_K_M.gguf", "distilled/ltx-2.5-22b-distilled-Q4_K_M.gguf"], q4.Select(g => g.Primary.Path));
        // UD-Q4_K_XL must not be mistaken for Q4_K_M's sibling or lose its UD prefix.
        Assert.Contains(groups, g => g.Label == "UD-Q4_K_XL · distilled");
    }

    [Fact]
    public void ByteIdenticalCopiesOfOneQuantizationAreListedOnce()
    {
        // The same file mirrored into a folder (same SHA-256 and size), and a differently cased label:
        // one quantization, kept at the shallowest path.
        var files = new[]
        {
            new HubFile("Q4_K_M/model-q4_k_m.gguf", 5 * Gb, "abc"),
            new HubFile("model-Q4_K_M.gguf", 5 * Gb, "ABC"),
            new HubFile("model-Q8_0.gguf", 9 * Gb, "def"),
        };

        var groups = ModelHubQuantizations.Group(files);

        Assert.Equal(["Q4_K_M", "Q8_0"], groups.Select(g => g.Label));
        Assert.Equal("model-Q4_K_M.gguf", groups[0].Primary.Path);
    }

    [Fact]
    public void CatalogIdMatchesTheNativeRuntime()
    {
        // Known id of the model already on this PC: coding/Qwen3.8-Flash-Next-UD-Q2_K_XL~8838fac19bdc.
        var id = ModelHubCatalogId.For("unsloth/Qwen3.8-Flash-Next-GGUF", "f5d175de2cf7f720d45d6064019a81fcf056e986",
            "UD-Q2_K_XL/Qwen3.8-Flash-Next-UD-Q2_K_XL-00001-of-00004.gguf");
        Assert.Equal("coding/Qwen3.8-Flash-Next-UD-Q2_K_XL~8838fac19bdc", id);
        Assert.Equal(@"E:\x\hub\models--unsloth--A-GGUF\snapshots\abc\Q8_0\a.gguf",
            ModelHubCatalogId.FilePath(@"E:\x", "unsloth/A-GGUF", "abc", "Q8_0/a.gguf"));
        Assert.Equal(@"E:\x\hub", ModelHubCatalogId.HubRoot(@"E:\x\hub"));
        Assert.True(ModelHubCatalogId.GatewaySees(@"E:\x\hub", @"E:\x"));
        Assert.False(ModelHubCatalogId.GatewaySees(@"D:\Models", @"E:\x"));
    }

    [Fact]
    public void FitLevelsDistinguishOneGpuSeveralGpusOffloadAndTooBig()
    {
        static HubQuantization Quant(long bytes) => new("Q", [new HubFile("a.gguf", bytes, null)], []);
        var gpu = 48L << 30;
        var two = new SystemResourceSnapshot([new GpuInfo(0, "RTX A", gpu, 0), new GpuInfo(1, "RTX A", gpu, 0)], 224L << 30, 200L << 30);
        Assert.Equal(ModelFitLevel.SingleGpu, ModelFitEstimator.Estimate(Quant(30 * Gb), 30_000_000_000, two).Level);
        Assert.Equal(ModelFitLevel.MultiGpu, ModelFitEstimator.Estimate(Quant(70 * Gb), 70_000_000_000, two).Level);
        var offload = ModelFitEstimator.Estimate(Quant(150 * Gb), 300_000_000_000, two);
        Assert.Equal(ModelFitLevel.Offload, offload.Level);
        Assert.True(offload.RamPartBytes > 0);
        Assert.Equal(ModelFitLevel.Insufficient, ModelFitEstimator.Estimate(Quant(400 * Gb), 800_000_000_000, two).Level);
        var noGpu = new SystemResourceSnapshot([], 64L << 30, 40L << 30);
        Assert.Equal(ModelFitLevel.Offload, ModelFitEstimator.Estimate(Quant(10 * Gb), 10_000_000_000, noGpu).Level);
        // A single GPU never reports "several GPUs".
        var one = new SystemResourceSnapshot([new GpuInfo(0, "RTX", 24L << 30, 0)], 64L << 30, 40L << 30);
        Assert.Equal(ModelFitLevel.Offload, ModelFitEstimator.Estimate(Quant(30 * Gb), 30_000_000_000, one).Level);
    }

    [Fact]
    public void OneGpuComesFirstWhenItsWindowFitsAndTwoGpusOnlyWhenNot()
    {
        static HubQuantization Quant(long bytes) => new("Q", [new HubFile("a.gguf", bytes, null)], []);
        static ContextCapacity Window(int tokens, bool multiGpu) =>
            new(tokens, false, ContextCapacitySource.GgufHeader, 25_000, 30 * Gb, 46 * Gb, "x", "", multiGpu);
        var gpu = 46_080L << 20; // Quadro RTX 8000 as the driver reports it
        var two = new SystemResourceSnapshot([new GpuInfo(0, "RTX A", gpu, 0), new GpuInfo(1, "RTX A", gpu, 0)], 224L << 30, 200L << 30);
        // Like Qwen4-35B-A3B UD-Q5_K_S: the files with vision and MTP exceed one GPU, but llama keeps part of them in
        // the files, so the per-token window on one GPU is large.
        var bySize = ModelFitEstimator.Estimate(Quant(44 * Gb), 35_000_000_000, two);
        Assert.Equal(ModelFitLevel.MultiGpu, bySize.Level);
        var single = ModelFitEstimator.FromCapacity(bySize, Window(450_000, false), Window(900_000, true), two);
        Assert.Equal((ModelFitLevel.SingleGpu, "Passt in VRAM", 1), (single.Level, single.Label, single.GpuCount));
        Assert.Equal(30 * Gb + 25_000L * ModelFitEstimator.DefaultContext, single.NeededBytes);
        // One GPU only below the default window: both GPUs.
        var split = ModelFitEstimator.FromCapacity(bySize, Window(8_192, false), Window(300_000, true), two);
        Assert.Equal((ModelFitLevel.MultiGpu, "Passt in VRAM · 2 GPUs"), (split.Level, split.Label));
        // A model whose maximum is below the default window still fits one GPU.
        var small = ModelFitEstimator.FromCapacity(bySize, Window(8_192, false) with { Capped = true }, null, two);
        Assert.Equal(ModelFitLevel.SingleGpu, small.Level);
        // No window anywhere: the size estimate stays.
        Assert.Same(bySize, ModelFitEstimator.FromCapacity(bySize, Window(0, false), Window(0, true), two));
        // Larger than the GPUs: the window with RAM beside it decides, even where the size estimate says "Zu groß".
        var tooBigBySize = ModelFitEstimator.Estimate(Quant(400 * Gb), 800_000_000_000, two);
        Assert.Equal(ModelFitLevel.Insufficient, tooBigBySize.Level);
        var withRam = Window(227_000, false) with { FixedBytes = 150 * Gb, Source = ContextCapacitySource.GgufHeader };
        var offloaded = ModelFitEstimator.FromCapacity(tooBigBySize, Window(0, false), Window(0, true), two, withRam);
        Assert.Equal((ModelFitLevel.Offload, "Offload VRAM + RAM"), (offloaded.Level, offloaded.Label));
        Assert.True(offloaded.RamPartBytes > 0);
        // And the other way round: no window with RAM is "Zu groß", even where the size estimate says offload.
        var offloadBySize = ModelFitEstimator.Estimate(Quant(150 * Gb), 300_000_000_000, two);
        Assert.Equal(ModelFitLevel.Offload, offloadBySize.Level);
        Assert.Equal((ModelFitLevel.Insufficient, "Zu groß"),
            (ModelFitEstimator.FromCapacity(offloadBySize, Window(0, false), Window(0, true), two, Window(0, false)) is var none ? (none.Level, none.Label) : default));
    }

    [Fact]
    public void MaxContextIsWhereTheGrowthPerTokenReachesTheSmallerGpu()
    {
        static HubQuantization Quant(long bytes) => new("Q", [new HubFile("a.gguf", bytes, null)], []);
        var gpu = 48L << 30;
        var two = new SystemResourceSnapshot([new GpuInfo(0, "RTX A", gpu, 0), new GpuInfo(1, "RTX A", gpu, 0)], 224L << 30, 200L << 30);
        // 30 B parameters: about 46.9 KB of KV per token plus the default compute; the files take the GPU, plus 2 GiB.
        var estimate = ContextCapacityEstimator.Estimate(Quant(18 * Gb), 30_000_000_000, null, two, 1_048_576);
        var perToken = 30.0 * 1.6e6 / 1024 + 14_000 * 0.57;
        var expected = (int)(Math.Floor(((gpu - (2L << 30)) - (18 * Gb * 1.05 + (2L << 30))) / perToken / 1024) * 1024);
        Assert.Equal((false, ContextCapacitySource.Parameters), (false, estimate.Source));
        Assert.InRange(estimate.MaxContext, expected - 1024, expected + 1024);
        expected = estimate.MaxContext;
        Assert.Equal("bis ca. " + ContextCapacityEstimator.ShortTokens(expected) + " Token", estimate.Label);
        Assert.Contains("kleinere GPU", estimate.Detail, StringComparison.Ordinal);
        Assert.Contains("zweite Instanz", estimate.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("Subagent", estimate.Detail, StringComparison.Ordinal);
        // A smaller second GPU sets the limit; one GPU alone is counted against itself.
        var uneven = new SystemResourceSnapshot([new GpuInfo(0, "RTX A", gpu, 0), new GpuInfo(1, "RTX B", 24L << 30, 0)], 224L << 30, 200L << 30);
        Assert.True(ContextCapacityEstimator.Estimate(Quant(18 * Gb), 30_000_000_000, null, uneven, 1_048_576).MaxContext < estimate.MaxContext);
        var one = new SystemResourceSnapshot([new GpuInfo(0, "RTX", gpu, 0)], 64L << 30, 40L << 30);
        Assert.DoesNotContain("zweite Instanz", ContextCapacityEstimator.Estimate(Quant(18 * Gb), 30_000_000_000, null, one, 1_048_576).Detail, StringComparison.Ordinal);
        // The model maximum caps the value; files larger than a GPU give no value.
        var capped = ContextCapacityEstimator.Estimate(Quant(2 * Gb), 2_000_000_000, null, two, 32_768);
        Assert.Equal((32_768, true, "bis 33k Token (Max.)"), (capped.MaxContext, capped.Capped, capped.Label));
        var tooBig = ContextCapacityEstimator.Estimate(Quant(60 * Gb), 60_000_000_000, null, two, 1_048_576);
        Assert.Equal((0, "–"), (tooBig.MaxContext, tooBig.Label));
        Assert.DoesNotContain("zweite Instanz", tooBig.Detail, StringComparison.Ordinal);
        // Split over both GPUs: both sizes count, the second GPU adds its own compute buffer and CUDA context.
        var split = ContextCapacityEstimator.Estimate(Quant(60 * Gb), 60_000_000_000, null, two, 1_048_576, multiGpu: true);
        Assert.True(split.MultiGpu);
        Assert.InRange(split.MaxContext, 4096, 1_048_576);
        Assert.EndsWith(" · 2 GPUs", split.Label, StringComparison.Ordinal);
        Assert.Contains("beiden GPUs", split.Detail, StringComparison.Ordinal);
        Assert.Equal(0, ContextCapacityEstimator.Estimate(Quant(60 * Gb), 60_000_000_000, null, one, 1_048_576, multiGpu: true).MaxContext);
        // Larger than both GPUs: the RAM llama may use for offloaded layers counts too.
        var offloaded = ContextCapacityEstimator.Estimate(Quant(180 * Gb), 816_000_000_000, null, two, 1_048_576, offload: true);
        Assert.InRange(offloaded.MaxContext, 4096, 1_048_576);
        Assert.EndsWith(" Token", offloaded.Label, StringComparison.Ordinal);
        Assert.DoesNotContain("RAM", offloaded.Label, StringComparison.Ordinal);
        Assert.Contains("Arbeitsspeicher", offloaded.Detail, StringComparison.Ordinal);
        Assert.Contains("Arbeitsspeicher", offloaded.Detail, StringComparison.Ordinal);
        Assert.Equal(0, ContextCapacityEstimator.Estimate(Quant(400 * Gb), 816_000_000_000, null, two, 1_048_576, offload: true).MaxContext);
        // An explicit free capacity replaces the GPU size.
        Assert.True(ContextCapacityEstimator.Estimate(Quant(18 * Gb), 30_000_000_000, null, two, 1_048_576, 40L << 30).MaxContext < estimate.MaxContext);

        // Only the estimate exists: no source names a check on the local files any more.
        Assert.Equal([ContextCapacitySource.GgufHeader, ContextCapacitySource.Parameters], Enum.GetValues<ContextCapacitySource>());
    }

    private static readonly string[] HeaderTokens = ["a", "b"];
    private static readonly int[] PerLayerKvHeads = [0, 0, 0, 8, 0, 0, 0, 8];

    [Fact]
    public void GgufHeaderGivesTheAttentionLayoutOfHybridModels()
    {
        static byte[] Header(params (string Key, object Value)[] entries)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            void Text(string value) { var bytes = System.Text.Encoding.UTF8.GetBytes(value); writer.Write((ulong)bytes.Length); writer.Write(bytes); }
            writer.Write("GGUF"u8.ToArray());
            writer.Write(3u);
            writer.Write(0UL);
            writer.Write((ulong)entries.Length);
            foreach (var (key, value) in entries)
            {
                Text(key);
                switch (value)
                {
                    case string text: writer.Write(8u); Text(text); break;
                    case int number: writer.Write(4u); writer.Write((uint)number); break;
                    case int[] numbers: writer.Write(9u); writer.Write(5u); writer.Write((ulong)numbers.Length); foreach (var item in numbers) writer.Write(item); break;
                    case string[] texts: writer.Write(9u); writer.Write(8u); writer.Write((ulong)texts.Length); foreach (var item in texts) Text(item); break;
                }
            }
            return stream.ToArray();
        }

        // Qwen4-35B-A3B: one full-attention layer in four, one prediction layer, recurrent state elsewhere.
        var qwen4 = GgufHeader.TryRead(Header(("general.architecture", "qwen4exp"), ("qwen4exp.block_count", 41),
            ("qwen4exp.attention.head_count", 16), ("qwen4exp.attention.head_count_kv", 2), ("qwen4exp.attention.key_length", 256),
            ("qwen4exp.attention.value_length", 256), ("qwen4exp.full_attention_interval", 4), ("qwen4exp.nextn_predict_layers", 1),
            ("qwen4exp.expert_count", 256), ("qwen4exp.ssm.state_size", 128), ("qwen4exp.ssm.inner_size", 4096),
            ("qwen4exp.ssm.conv_kernel", 4), ("qwen4exp.ssm.group_count", 16), ("tokenizer.ggml.tokens", HeaderTokens)))!;
        Assert.Equal((10, 10_880L, 2048, 1), (qwen4.AttentionLayers, qwen4.KvBytesPerToken, qwen4.MicroBatch, qwen4.NextnLayers));
        Assert.True(qwen4.RecurrentStateBytes > 0);
        // Per-layer KV heads mark recurrent layers with 0.
        var mixed = GgufHeader.TryRead(Header(("general.architecture", "hybrid"), ("hybrid.block_count", 8),
            ("hybrid.embedding_length", 4096), ("hybrid.attention.head_count", 32), ("hybrid.attention.head_count_kv", PerLayerKvHeads)))!;
        Assert.Equal((2, 8, 128), (mixed.AttentionLayers, mixed.KvHeads, mixed.KeyLength));
        Assert.Null(GgufHeader.TryRead("GGUF"u8.ToArray()));
        Assert.Null(GgufHeader.TryRead(Header(("general.architecture", "unknown"))));

        // With the layout, a hybrid model is no longer charged like a dense one: its window grows far less per token.
        var gpu = 48L << 30;
        var two = new SystemResourceSnapshot([new GpuInfo(0, "RTX A", gpu, 0), new GpuInfo(1, "RTX A", gpu, 0)], 224L << 30, 200L << 30);
        var small = new HubQuantization("UD-IQ3_XXS", [new HubFile("m-UD-IQ3_XXS.gguf", 28_700 * 1_000_000L, null)], []);
        var shaped = ContextCapacityEstimator.Estimate(small, 35_000_000_000, qwen4, two, 1_048_576);
        var dense = ContextCapacityEstimator.Estimate(small, 35_000_000_000, null, two, 1_048_576);
        Assert.Equal(ContextCapacitySource.GgufHeader, shaped.Source);
        Assert.True(shaped.MaxContext > dense.MaxContext * 3 / 2);
        Assert.InRange(shaped.BytesPerToken, 30_000, 40_000); // measured on one GPU: 34.5 KB
        Assert.Contains("GGUF-Kopf", shaped.Detail, StringComparison.Ordinal);
        Assert.Contains("MTP-Entwurf", shaped.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void ParsesNvidiaSmiAndStripsFrontMatter()
    {
        var gpus = SystemResources.ParseGpus("1, NVIDIA RTX 6000, 49140, 1200\n0, NVIDIA RTX 6000, 49140, 300\n");
        Assert.Equal([0, 1], gpus.Select(g => g.Index));
        Assert.Equal(49140L * 1024 * 1024, gpus[0].TotalBytes);
        Assert.Equal("# Titel\nText", HuggingFaceHubClient.StripFrontMatter("---\nlicense: mit\n---\n\n# Titel\nText"));
        Assert.Equal("# Ohne", HuggingFaceHubClient.StripFrontMatter("# Ohne"));
    }

    [Fact]
    public async Task DownloadsResumesAfterPauseVerifiesAndPlacesFilesLikeTheHubCache()
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-hub-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "data");
        var target = Path.Combine(root, "models");
        try
        {
            var first = Bytes(3_000_000, 1);
            var second = Bytes(2_000_000, 2);
            var server = new FakeHub(new()
            {
                ["Q8_0/m-Q8_0-00001-of-00002.gguf"] = first,
                ["Q8_0/m-Q8_0-00002-of-00002.gguf"] = second,
            });
            var details = new HubModelDetails("unsloth/M-GGUF", "c0ffee", DateTimeOffset.UtcNow, null, null, null, null, []);
            var quant = new HubQuantization("Q8_0",
                [new HubFile("Q8_0/m-Q8_0-00001-of-00002.gguf", first.Length, Sha(first)), new HubFile("Q8_0/m-Q8_0-00002-of-00002.gguf", second.Length, Sha(second))], []);
            await using (var service = new ModelDownloadService(NullLogger<ModelDownloadService>.Instance, data, handler: server) { ResolveUri = (_, _, path) => new Uri("https://hub.test/" + path) })
            {
                server.Throttle = true;
                var job = service.Enqueue(details, quant, target);
                await Until(() => job.DoneBytes > 600_000);
                service.Pause(job.Id);
                await Until(() => job.State == ModelDownloadState.Paused);
                var paused = job.DoneBytes;
                Assert.True(paused < first.Length + second.Length);
                // Pausing keeps the partial file; nothing that looks like a model is visible yet.
                Assert.Empty(Directory.GetFiles(target, "*.gguf", SearchOption.AllDirectories));
                server.Throttle = false;
                service.Resume(job.Id);
                await Until(() => job.State == ModelDownloadState.Completed, 20);
                // The resume continued with a Range request at the byte where it stopped.
                Assert.Contains(server.Ranges, from => from > 0);
                Assert.Equal(first, await File.ReadAllBytesAsync(ModelHubCatalogId.FilePath(target, details.Id, details.Commit, quant.Parts[0].Path)));
                Assert.Equal(second, await File.ReadAllBytesAsync(ModelHubCatalogId.FilePath(target, details.Id, details.Commit, quant.Parts[1].Path)));
                // The second part is placed before the first; refs/main comes last.
                Assert.Equal(["Q8_0/m-Q8_0-00002-of-00002.gguf", "Q8_0/m-Q8_0-00001-of-00002.gguf"], job.Files.Select(f => f.Path));
                Assert.Equal("c0ffee", await File.ReadAllTextAsync(Path.Combine(ModelHubCatalogId.RepositoryFolder(target, details.Id), "refs", "main")));
                Assert.False(Directory.Exists(Path.Combine(ModelHubCatalogId.SnapshotFolder(target, details.Id, details.Commit), ".download")));
                Assert.True(ModelDownloadService.IsInstalled(target, details.Id, details.Commit, quant));
            }
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private const string Ltx = "unsloth/LTX-2.5-GGUF";
    private static readonly string[] LtxCompanions = ["text_encoders/gemma4-12b-with-proj-ltx-2.5-bf16.safetensors", "vae/ltx-2.5-video-vae-conv-bf16.safetensors",
        "vae/ltx-2.5-audio-vae-bf16.safetensors", "latent_upscale_models/ltx-2.5-latent-spatial-upscaler-x2-bf16-1.0.safetensors"];

    /// <summary>The real layout of unsloth/LTX-2.5-GGUF: two transformers and everything they need, beside files nobody needs.</summary>
    [Fact]
    public async Task AVideoModelBringsItsEncoderDecodersAndUpscalerFromItsOwnRepository()
    {
        Assert.Equal(("Text to Video", "Text to Image"), (ModelHubMediaModels.Label(ModelHubMediaModels.KindOf(Ltx)!.Value), ModelHubMediaModels.Label(HubMediaKind.Image)));
        // Known by the task Hugging Face lists, but only what the runtime draws counts as supported.
        Assert.Equal(HubMediaKind.Video, ModelHubMediaModels.KindOf("unsloth/Other-GGUF", "image-to-video"));
        Assert.Null(ModelHubMediaModels.KindOf("unsloth/Qwen3.8-GGUF", "image-text-to-text"));
        Assert.Equal((true, false), (ModelHubMediaModels.IsSupported(Ltx), ModelHubMediaModels.IsSupported("unsloth/Other-GGUF")));

        string[] files = ["README.md", "ltx-2.5-22b-dev-Q4_K_M.gguf", "distilled/ltx-2.5-22b-distilled-Q8_0.gguf", "distilled/ltx-2.5-22b-distilled-Q4_K_M.gguf",
            "vae/ltx-2.5-video-vae-bf16.safetensors", "text_encoders/gemma4-12b-with-proj-ltx-2.5-fp8.safetensors", .. LtxCompanions];
        using var client = new HuggingFaceHubClient(new HubApi(Ltx, files));
        var details = await client.GetDetailsAsync(Ltx, CancellationToken.None);
        Assert.Equal(LtxCompanions, details.Extras!.Select(static file => file.Path));
        // They belong to the model's snapshot: no other repository, no other commit.
        Assert.All(details.Extras!, static file => Assert.Null(file.Repo));
        var quantizations = ModelHubQuantizations.Group(details.Files, details.Extras);
        Assert.Equal(3, quantizations.Count);
        Assert.All(quantizations, quantization => Assert.Equal(LtxCompanions, quantization.Companions.Select(static file => file.Path)));

        // The id the supervisor computes for the model in the snapshot of this PC.
        Assert.Matches("^video/ltx-2\\.5-22b-distilled-Q8_0~[0-9a-f]{12}$", ModelHubCatalogId.For(Ltx, "commit", "distilled/ltx-2.5-22b-distilled-Q8_0.gguf"));
        var gpu = new SystemResourceSnapshot([new GpuInfo(0, "RTX", 48L << 30, 0), new GpuInfo(1, "RTX", 48L << 30, 0)], 224L << 30, 200L << 30);
        var quant = new HubQuantization("Q8_0", [new HubFile("m.gguf", 22 * Gb, null)], [new HubFile("text_encoders/e.safetensors", 25 * Gb, null), new HubFile("vae/v.safetensors", 2 * Gb, null)]);
        Assert.Equal(ModelFitLevel.SingleGpu, ModelFitEstimator.Media(HubMediaKind.Video, quant, gpu).Level);
        Assert.Equal(ModelFitLevel.Insufficient, ModelFitEstimator.Media(HubMediaKind.Video, quant with { Parts = [new HubFile("m.gguf", 60 * Gb, null)] }, gpu).Level);
    }

    [Fact]
    public void AVideoModelInTheFolderIsFoundAndCleanedUpWithItsFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-hub-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Write(string commit, params string[] paths)
            {
                foreach (var path in paths)
                {
                    var file = ModelHubCatalogId.FilePath(root, Ltx, commit, path);
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllBytes(file, Bytes(1_000, 3));
                }
            }
            const string q8 = "distilled/ltx-2.5-22b-distilled-Q8_0.gguf", q4 = "distilled/ltx-2.5-22b-distilled-Q4_K_M.gguf";
            var quant = new HubQuantization("Q8_0", [new HubFile(q8, 1_000, null)], [.. LtxCompanions.Select(static path => new HubFile(path, 1_000, null))]);
            // The files alone are no model; the model alone is not complete.
            Write("old", LtxCompanions);
            Assert.Empty(LocalHubModels.Scan(root));
            Write("old", q8, q4, "vae/ltx-2.5-video-vae-bf16.safetensors");
            var local = Assert.Single(LocalHubModels.Scan(root));
            Assert.True(local.Has(quant));
            Assert.DoesNotContain(local.Files, static file => file.RepoPath == "vae/ltx-2.5-video-vae-bf16.safetensors");

            // A new version replaces one quantization; the shared files stay for the other one and go with the last.
            Write("new", [q8, .. LtxCompanions]);
            ModelHubVersionCleanup.RemoveOlderCopies(root, Ltx, "new", "Q8_0", [q8, .. LtxCompanions]);
            Assert.False(File.Exists(ModelHubCatalogId.FilePath(root, Ltx, "old", q8)));
            Assert.All(LtxCompanions, path => Assert.True(File.Exists(ModelHubCatalogId.FilePath(root, Ltx, "old", path))));
            Write("new", q4);
            ModelHubVersionCleanup.RemoveOlderCopies(root, Ltx, "new", "Q4_K_M", [q4, .. LtxCompanions]);
            Assert.All(LtxCompanions, path => Assert.False(File.Exists(ModelHubCatalogId.FilePath(root, Ltx, "old", path))));
            Assert.All(LtxCompanions, path => Assert.True(File.Exists(ModelHubCatalogId.FilePath(root, Ltx, "new", path))));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        var settings = new Missum.Core.Models.AppSettings { SelectedVideoModel = "video/ltx~old", SelectedImageModel = "image/h3~1" };
        var moved = ModelHubVersionCleanup.MoveModelSettings(settings, ["video/ltx~old"], "video/ltx~new");
        Assert.Equal(("video/ltx~new", "image/h3~1"), (moved.SelectedVideoModel, moved.SelectedImageModel));
    }

    /// <summary>The two answers of the Hugging Face API a model page needs.</summary>
    private sealed class HubApi(string repo, string[] files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            object answer = path == "/api/models/" + repo ? new { sha = "commit", lastModified = "2026-12-01T00:00:00Z", pipeline_tag = "text-to-video" }
                : path == $"/api/models/{repo}/tree/commit" ? files.Select(static file => new { type = "file", path = file, size = 1_000 }).ToArray()
                : throw new InvalidOperationException("Unexpected request: " + path);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(answer)) });
        }
    }

    [Fact]
    public void AnUnchangedImageModelIsCompleteOnlyWithItsEncoderInAnySnapshot()
    {
        const string repo = "unsloth/MiniMax-H3-Image-GGUF";
        var root = Path.Combine(Path.GetTempPath(), "missum-hub-" + Guid.NewGuid().ToString("N"));
        try
        {
            var folder = ModelHubCatalogId.SnapshotFolder(root, repo, "old");
            Directory.CreateDirectory(folder);
            var encoder = new HubFile("encoder.gguf", 5, null, "unsloth/MiniMax-H3-GGUF", "abc");
            var quant = new HubQuantization("Q8_0", [new HubFile("m-Q8_0.gguf", 3, null)], [encoder]);
            var current = new LocalQuantizationStatus(LocalQuantizationState.Current, folder, new Dictionary<string, string>());

            var incomplete = ModelHubVersions.WithCompanions(current, quant, root, repo, "new");
            Assert.Equal(LocalQuantizationState.Outdated, incomplete.State);
            Assert.Equal(Path.Combine(folder, "m-Q8_0.gguf"), Assert.Single(incomplete.Reusable).Value);
            File.WriteAllBytes(Path.Combine(folder, "encoder.gguf"), new byte[5]);
            Assert.Same(current, ModelHubVersions.WithCompanions(current, quant, root, repo, "new"));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task AnUpdateReusesUnchangedFilesWithoutDownloadingThem()
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-hub-" + Guid.NewGuid().ToString("N"));
        try
        {
            var changed = Bytes(300_000, 7);
            var unchanged = Bytes(200_000, 8);
            var server = new FakeHub(new() { ["m-Q4-00001-of-00002.gguf"] = changed, ["m-Q4-00002-of-00002.gguf"] = unchanged });
            var models = Path.Combine(root, "models");
            var old = ModelHubCatalogId.FilePath(models, "unsloth/M-GGUF", "old", "m-Q4-00002-of-00002.gguf");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            await File.WriteAllBytesAsync(old, unchanged);
            var details = new HubModelDetails("unsloth/M-GGUF", "new", DateTimeOffset.UtcNow, null, null, null, null, []);
            var quant = new HubQuantization("Q4", [new HubFile("m-Q4-00001-of-00002.gguf", changed.Length, Sha(changed)), new HubFile("m-Q4-00002-of-00002.gguf", unchanged.Length, Sha(unchanged))], []);
            await using var service = new ModelDownloadService(NullLogger<ModelDownloadService>.Instance, Path.Combine(root, "data"), handler: server)
                { ResolveUri = (_, _, path) => new Uri("https://hub.test/" + path) };
            var job = service.Enqueue(details, quant, models, new Dictionary<string, string> { ["m-Q4-00002-of-00002.gguf"] = old });
            await Until(() => job.State == ModelDownloadState.Completed, 20);
            // Only the changed part came from the server; the other one is the old file.
            Assert.Equal([0L], server.Ranges);
            Assert.Equal(unchanged, await File.ReadAllBytesAsync(ModelHubCatalogId.FilePath(models, details.Id, "new", "m-Q4-00002-of-00002.gguf")));
            Assert.True(ModelDownloadService.IsInstalled(models, details.Id, "new", quant));
            // The new version replaced the old one: the taken-over file lives on only in the new snapshot.
            Assert.False(File.Exists(old));
            Assert.False(Directory.Exists(ModelHubCatalogId.SnapshotFolder(models, details.Id, "old")));
            Assert.True(job.ReplacedOlder);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task AnUpdateReplacesTheOlderVersionAndKeepsSharedFilesForTheOtherQuantizations()
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-hub-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string repo = "unsloth/M-GGUF";
            var models = Path.Combine(root, "models");
            var oldQ4 = Bytes(300_000, 11);
            var oldQ8 = Bytes(100_000, 12);
            var projector = Bytes(50_000, 13);
            foreach (var (path, content) in new[] { ("m-Q4_K_M.gguf", oldQ4), ("m-Q8_0.gguf", oldQ8), ("mmproj-F16.gguf", projector) })
            {
                var file = ModelHubCatalogId.FilePath(models, repo, "old", path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllBytesAsync(file, content);
            }
            var newQ4 = Bytes(320_000, 21);
            var newQ8 = Bytes(110_000, 22);
            var server = new FakeHub(new() { ["m-Q4_K_M.gguf"] = newQ4, ["m-Q8_0.gguf"] = newQ8, ["mmproj-F16.gguf"] = projector });
            var details = new HubModelDetails(repo, "new", DateTimeOffset.UtcNow, null, null, null, null, []);
            var projectorFile = new HubFile("mmproj-F16.gguf", projector.Length, Sha(projector));
            var q4 = new HubQuantization("Q4_K_M", [new HubFile("m-Q4_K_M.gguf", newQ4.Length, Sha(newQ4))], [projectorFile]);
            var q8 = new HubQuantization("Q8_0", [new HubFile("m-Q8_0.gguf", newQ8.Length, Sha(newQ8))], [projectorFile]);
            var replaced = new List<(string Folder, IReadOnlyList<string> OldIds, string NewId)>();
            await using var service = new ModelDownloadService(NullLogger<ModelDownloadService>.Instance, Path.Combine(root, "data"), handler: server,
                versionReplaced: (folder, oldIds, newId, _) => { lock (replaced) replaced.Add((folder, oldIds, newId)); return Task.CompletedTask; })
                { ResolveUri = (_, _, path) => new Uri("https://hub.test/" + path) };

            var oldProjector = ModelHubCatalogId.FilePath(models, repo, "old", "mmproj-F16.gguf");
            var first = service.Enqueue(details, q4, models, new Dictionary<string, string> { ["mmproj-F16.gguf"] = oldProjector });
            await Until(() => first.State == ModelDownloadState.Completed, 20);
            // Q4's old file is gone; Q8 still needs the old snapshot's vision projector, so both stay.
            Assert.False(File.Exists(ModelHubCatalogId.FilePath(models, repo, "old", "m-Q4_K_M.gguf")));
            Assert.True(File.Exists(ModelHubCatalogId.FilePath(models, repo, "old", "m-Q8_0.gguf")));
            Assert.True(File.Exists(oldProjector));
            Assert.Equal(oldQ4.Length, first.ReplacedBytes);
            Assert.Empty(first.PendingRemoval);
            await Until(() => { lock (replaced) return replaced.Count == 1; });
            Assert.Equal([ModelHubCatalogId.For(repo, "old", "m-Q4_K_M.gguf")], replaced[0].OldIds);
            Assert.Equal(first.CatalogId, replaced[0].NewId);

            var second = service.Enqueue(details, q8, models);
            await Until(() => second.State == ModelDownloadState.Completed, 20);
            // The last model of the old snapshot went, and with it the shared projector and the snapshot itself.
            Assert.False(Directory.Exists(ModelHubCatalogId.SnapshotFolder(models, repo, "old")));
            // The projector was a hard link of the new snapshot's copy: removing the old name freed nothing.
            Assert.Equal(oldQ8.Length, second.ReplacedBytes);
            Assert.Equal(projector, await File.ReadAllBytesAsync(ModelHubCatalogId.FilePath(models, repo, "new", "mmproj-F16.gguf")));
            Assert.True(ModelDownloadService.IsInstalled(models, repo, "new", q4));
            Assert.True(ModelDownloadService.IsInstalled(models, repo, "new", q8));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task AnOldVersionInUseIsDeletedOnceItIsReleased()
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-hub-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string repo = "unsloth/M-GGUF";
            var old = ModelHubCatalogId.FilePath(root, repo, "old", "Q4_K_M/m-Q4_K_M-00001-of-00002.gguf");
            var oldSecond = ModelHubCatalogId.FilePath(root, repo, "old", "Q4_K_M/m-Q4_K_M-00002-of-00002.gguf");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            await File.WriteAllBytesAsync(old, Bytes(4_000, 1));
            await File.WriteAllBytesAsync(oldSecond, Bytes(3_000, 2));
            ModelVersionCleanup result;
            // The runtime has the model loaded: Windows refuses to delete the open file.
            await using (new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.Read))
                result = ModelHubVersionCleanup.RemoveOlderCopies(root, repo, "new", "Q4_K_M",
                    ["Q4_K_M/m-Q4_K_M-00001-of-00002.gguf", "Q4_K_M/m-Q4_K_M-00002-of-00002.gguf"]);
            Assert.Equal([old], result.InUse);
            Assert.False(File.Exists(oldSecond));
            Assert.Equal(3_000, result.FreedBytes);
            Assert.Equal([ModelHubCatalogId.For(repo, "old", "Q4_K_M/m-Q4_K_M-00001-of-00002.gguf")], result.OldCatalogIds);

            var (freed, inUse) = ModelHubVersionCleanup.RetryRemoval(result.InUse);
            Assert.Empty(inUse);
            Assert.Equal(4_000, freed);
            Assert.False(Directory.Exists(ModelHubCatalogId.SnapshotFolder(root, repo, "old")));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public void ARenamedOrDifferentlySplitOldCopyIsFoundByItsLabel()
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-hub-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string repo = "unsloth/M-GGUF";
            // Old: Q4_K_M in three parts and another quantization; new: Q4_K_M in two parts.
            string[] oldParts = ["Q4_K_M/m-Q4_K_M-00001-of-00003.gguf", "Q4_K_M/m-Q4_K_M-00002-of-00003.gguf", "Q4_K_M/m-Q4_K_M-00003-of-00003.gguf"];
            foreach (var path in oldParts.Append("m-Q2_K.gguf"))
            {
                var file = ModelHubCatalogId.FilePath(root, repo, "old", path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, Bytes(1_000, 3));
            }
            var result = ModelHubVersionCleanup.RemoveOlderCopies(root, repo, "new", "Q4_K_M",
                ["Q4_K_M/m-Q4_K_M-00001-of-00002.gguf", "Q4_K_M/m-Q4_K_M-00002-of-00002.gguf"]);
            Assert.Equal(3, result.Removed.Count);
            Assert.All(oldParts, path => Assert.False(File.Exists(ModelHubCatalogId.FilePath(root, repo, "old", path))));
            // Another quantization of the old version is no copy of this one.
            Assert.True(File.Exists(ModelHubCatalogId.FilePath(root, repo, "old", "m-Q2_K.gguf")));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public void SettingsThatNamedTheReplacedVersionFollowTheNewOne()
    {
        var settings = new Missum.Core.Models.AppSettings
        {
            SelectedModel = "coding/m-Q4_K_M~old",
            ContextLimitsByModel = new(StringComparer.OrdinalIgnoreCase) { ["coding/m-Q4_K_M~old"] = 65_536, ["coding/other~1"] = 8_192 },
            ReasoningEffortsByModel = new(StringComparer.OrdinalIgnoreCase) { ["coding/m-Q4_K_M~old"] = "high" },
        };
        var moved = ModelHubVersionCleanup.MoveModelSettings(settings, ["coding/m-Q4_K_M~old"], "coding/m-Q4_K_M~new");
        Assert.Equal("coding/m-Q4_K_M~new", moved.SelectedModel);
        Assert.Equal(65_536, moved.ContextLimitsByModel["coding/m-Q4_K_M~new"]);
        Assert.False(moved.ContextLimitsByModel.ContainsKey("coding/m-Q4_K_M~old"));
        Assert.Equal(8_192, moved.ContextLimitsByModel["coding/other~1"]);
        Assert.Equal("high", moved.ReasoningEffortsByModel["coding/m-Q4_K_M~new"]);
        // A different selection stays as it is.
        Assert.Equal("gpt-oss-120b", ModelHubVersionCleanup.MoveModelSettings(settings with { SelectedModel = "gpt-oss-120b" }, ["coding/m-Q4_K_M~old"], "x").SelectedModel);
    }

    [Theory]
    [InlineData("drop")]
    [InlineData("stall")]
    [InlineData("503")]
    public async Task ADroppedStalledOrBusyConnectionResumesWithoutFailingTheJob(string fault)
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-hub-" + Guid.NewGuid().ToString("N"));
        try
        {
            var content = Bytes(1_500_000, 5);
            var server = new FakeHub(new() { ["a-Q4_K_M.gguf"] = content });
            if (fault == "503") server.FailOnce = HttpStatusCode.ServiceUnavailable;
            else { server.BreakAfter = 400_000; server.Stall = fault == "stall"; }
            var details = new HubModelDetails("unsloth/A-GGUF", "beef", DateTimeOffset.UtcNow, null, null, null, null, []);
            var quant = new HubQuantization("Q4_K_M", [new HubFile("a-Q4_K_M.gguf", content.Length, Sha(content))], []);
            await using var service = new ModelDownloadService(NullLogger<ModelDownloadService>.Instance, Path.Combine(root, "data"), handler: server)
            {
                ResolveUri = (_, _, path) => new Uri("https://hub.test/" + path),
                StallTimeout = TimeSpan.FromMilliseconds(400),
                RetryDelay = _ => TimeSpan.FromMilliseconds(50),
            };
            var job = service.Enqueue(details, quant, Path.Combine(root, "models"));
            await Until(() => job.State is ModelDownloadState.Completed or ModelDownloadState.Failed, 20);
            Assert.Equal(ModelDownloadState.Completed, job.State);
            Assert.Null(job.Notice);
            Assert.Equal(content, await File.ReadAllBytesAsync(ModelHubCatalogId.FilePath(Path.Combine(root, "models"), details.Id, details.Commit, quant.Primary.Path)));
            // After a broken connection the file continued at the byte where it stopped.
            if (fault != "503") Assert.Contains(400_000L, server.Ranges);
            else Assert.Equal([0L, 0L], server.Ranges);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task ANewerVersionSupersedesAnUnfinishedDownloadOfTheOlderOne()
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-hub-" + Guid.NewGuid().ToString("N"));
        try
        {
            var content = Bytes(2_000_000, 6);
            var server = new FakeHub(new() { ["a-Q4_K_M.gguf"] = content }) { Throttle = true };
            var quant = new HubQuantization("Q4_K_M", [new HubFile("a-Q4_K_M.gguf", content.Length, Sha(content))], []);
            await using var service = new ModelDownloadService(NullLogger<ModelDownloadService>.Instance, Path.Combine(root, "data"), handler: server)
                { ResolveUri = (_, _, path) => new Uri("https://hub.test/" + path) };
            var models = Path.Combine(root, "models");
            var old = service.Enqueue(new HubModelDetails("unsloth/A-GGUF", "old", DateTimeOffset.UtcNow, null, null, null, null, []), quant, models);
            await Until(() => old.DoneBytes > 100_000);
            service.Pause(old.Id);
            await Until(() => old.State == ModelDownloadState.Paused);
            server.Throttle = false;
            var current = service.Enqueue(new HubModelDetails("unsloth/A-GGUF", "new", DateTimeOffset.UtcNow, null, null, null, null, []), quant, models);
            Assert.Equal(ModelDownloadState.Canceled, old.State);
            await Until(() => current.State == ModelDownloadState.Completed && !File.Exists(ModelDownloadService.PartPath(old, quant.Parts[0])), 20);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task CancelDeletesPartialFilesAndAFinishedDownloadCompletesWithoutChecksumPass()
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-hub-" + Guid.NewGuid().ToString("N"));
        try
        {
            var content = Bytes(2_000_000, 3);
            var server = new FakeHub(new() { ["a-Q4_K_M.gguf"] = content }) { Throttle = true };
            var details = new HubModelDetails("unsloth/A-GGUF", "beef", DateTimeOffset.UtcNow, null, null, null, null, []);
            await using var service = new ModelDownloadService(NullLogger<ModelDownloadService>.Instance, Path.Combine(root, "data"), handler: server)
                { ResolveUri = (_, _, path) => new Uri("https://hub.test/" + path) };
            var quant = new HubQuantization("Q4_K_M", [new HubFile("a-Q4_K_M.gguf", content.Length, Sha(content))], []);
            var job = service.Enqueue(details, quant, Path.Combine(root, "models"));
            await Until(() => job.DoneBytes > 200_000);
            service.Cancel(job.Id);
            await Until(() => job.State == ModelDownloadState.Canceled && !File.Exists(ModelDownloadService.PartPath(job, quant.Parts[0])));

            server.Throttle = false;
            // The size is checked while downloading; no hash pass follows, so even a listed hash that does not match finishes.
            var unchecked_ = new HubQuantization("Q4_K_M", [new HubFile("a-Q4_K_M.gguf", content.Length, new string('0', 64))], []);
            var done = service.Enqueue(details with { Commit = "beef2" }, unchecked_, Path.Combine(root, "models"));
            await Until(() => done.State == ModelDownloadState.Completed, 20);
            Assert.True(File.Exists(ModelHubCatalogId.FilePath(done.Folder, done.Repo, done.Commit, "a-Q4_K_M.gguf")));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static async Task Until(Func<bool> condition, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Bedingung nicht erreicht");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Serves files with Range support; throttled, it trickles bytes so a pause lands mid-file. Faults for one
    /// response: <see cref="FailOnce"/> answers with that status, <see cref="BreakAfter"/> breaks the body off
    /// (or with <see cref="Stall"/> goes silent) after that many bytes.
    /// </summary>
    private sealed class FakeHub(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public volatile bool Throttle;
        public List<long> Ranges { get; } = [];
        public HttpStatusCode? FailOnce;
        public int BreakAfter = -1;
        public bool Stall;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath.TrimStart('/'));
            if (!files.TryGetValue(path, out var content)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var from = request.Headers.Range?.Ranges.First().From ?? 0;
            lock (Ranges) Ranges.Add(from);
            if (FailOnce is { } status) { FailOnce = null; return Task.FromResult(new HttpResponseMessage(status)); }
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new StreamContent(new SlowStream(content, (int)from, this, Interlocked.Exchange(ref BreakAfter, -1), Stall)),
            };
            if (from > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, content.Length - 1, content.Length);
            return Task.FromResult(response);
        }
    }

    private sealed class SlowStream(byte[] data, int offset, FakeHub hub, int breakAfter = -1, bool stall = false) : Stream
    {
        private int _position = offset;
        private int _served;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (hub.Throttle) await Task.Delay(15, cancellationToken);
            if (breakAfter >= 0 && _served >= breakAfter)
            {
                // A connection that went silent, or one the network dropped.
                if (stall) await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new IOException("The response ended prematurely.");
            }
            var count = Math.Min(Math.Min(buffer.Length, hub.Throttle ? 64 * 1024 : 1 << 20), data.Length - _position);
            if (breakAfter >= 0) count = Math.Min(count, breakAfter - _served);
            if (count <= 0) return 0;
            data.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            _served += count;
            return count;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

public sealed class ModelHubModeTests
{
    [Fact]
    public async Task ModelHubIsAModeWithItsOwnPlaceholderSessionAndMigration()
    {
        await using var environment = await TestEnvironment.CreateFreshAsync();
        var chats = environment.Get<Missum.Core.Contracts.IChatRepository>();
        var hub = await chats.CreateSessionAsync("Model Hub", Missum.Core.Models.ChatMode.ModelHub);
        Assert.Equal([hub.Id], (await chats.ListSessionsAsync(Missum.Core.Models.ChatMode.ModelHub)).Select(item => item.Id));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(environment.Directory, "DatabaseBackups"), "*.pre-v61-*.bak"));
        Assert.True(await environment.Get<Missum.Core.Contracts.IMissumDatabase>().CheckIntegrityAsync());
    }

    [Theory]
    [InlineData("modelhub")]
    [InlineData("Model-Hub")]
    [InlineData("models")]
    public void WireNamesParseToModelHub(string value)
    {
        Assert.Equal(Missum.Core.Models.ChatMode.ModelHub, Missum.App.Services.AssistantCoordinator.ParseChatMode(value));
        // No chat: the hub is not a coding agent session.
        Assert.False(Missum.App.Services.AssistantCoordinator.IsCodingAgentSession(Missum.Core.Models.ChatMode.ModelHub));
    }
}

public sealed class LocalHubModelsTests
{
    [Fact]
    public void FindsModelsAlreadyInTheFolderAcrossSnapshots()
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-local-hub-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Write(string path, int size)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, new byte[size]);
            }
            var hub = Path.Combine(root, "hub");
            Write(Path.Combine(hub, "models--unsloth--Old-GGUF", "snapshots", "aaa", "Q4", "m-Q4-00001-of-00002.gguf"), 10);
            Write(Path.Combine(hub, "models--unsloth--Old-GGUF", "snapshots", "aaa", "Q4", "m-Q4-00002-of-00002.gguf"), 20);
            Write(Path.Combine(hub, "models--unsloth--Old-GGUF", "snapshots", "aaa", ".download", "x.gguf"), 5);
            Write(Path.Combine(hub, "models--someone--Other-GGUF", "snapshots", "bbb", "o.gguf"), 5);
            Write(Path.Combine(hub, "models--unsloth--Empty-GGUF", "snapshots", "ccc", "README.md"), 5);

            // Picking the parent or the hub folder itself finds the same models.
            foreach (var folder in new[] { root, hub })
            {
                var local = Assert.Single(LocalHubModels.Scan(folder));
                Assert.Equal("unsloth/Old-GGUF", local.Id);
                Assert.Equal(2, local.Files.Count);
                var q4 = new HubQuantization("Q4", [new HubFile("Q4/m-Q4-00001-of-00002.gguf", 10, null), new HubFile("Q4/m-Q4-00002-of-00002.gguf", 20, null)], []);
                Assert.True(local.Has(q4));
                Assert.EndsWith("aaa", local.FolderOf(q4));
                // A newer commit with a different size of the same file is not the installed one.
                Assert.False(local.Has(new HubQuantization("Q4", [new HubFile("Q4/m-Q4-00001-of-00002.gguf", 11, null)], [])));
            }
            Assert.Empty(LocalHubModels.Scan(Path.Combine(root, "missing")));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}

public sealed class ModelHubVersionTests
{
    private static readonly HubQuantization Q4 = new("Q4_K_M",
        [new HubFile("Q4/m-00001-of-00002.gguf", 100, "new1"), new HubFile("Q4/m-00002-of-00002.gguf", 50, "same2")],
        [new HubFile("mmproj-F16.gguf", 10, "proj")]);

    private static LocalHubRepo Local(string commit, params (string Path, long Size)[] files) =>
        new("unsloth/M-GGUF", DateTimeOffset.UtcNow, files.Select(f => new LocalHubFile(f.Path, f.Size, Path.Combine(@"C:\hub\models--unsloth--M-GGUF\snapshots", commit))).ToList());

    private static readonly (string, long)[] AllFiles = [("Q4/m-00001-of-00002.gguf", 100), ("Q4/m-00002-of-00002.gguf", 50), ("mmproj-F16.gguf", 10)];

    [Fact]
    public void NothingLocalMeansDownload() =>
        Assert.Equal(LocalQuantizationState.Missing, ModelHubVersions.Compare(Q4, "c2", null, new Dictionary<string, IReadOnlyDictionary<string, HubFile>?>()).State);

    [Fact]
    public void TheCurrentSnapshotIsPresent() =>
        Assert.Equal(LocalQuantizationState.Current, ModelHubVersions.Compare(Q4, "c2", Local("c2", AllFiles), new Dictionary<string, IReadOnlyDictionary<string, HubFile>?>()).State);

    [Fact]
    public void ASharedProjectorAloneIsNoCopy() =>
        Assert.Equal(LocalQuantizationState.Missing, ModelHubVersions.Compare(Q4, "c2", Local("c2", ("mmproj-BF16.gguf", 907), ("Q8/m-Q8.gguf", 300)),
            new Dictionary<string, IReadOnlyDictionary<string, HubFile>?>()).State);

    [Fact]
    public void AnExistingDraftHeadOfAnotherPrecisionCounts()
    {
        var withDraft = Q4 with { Companions = [.. Q4.Companions, new HubFile("mtp-m-Q8_0.gguf", 40, "draft")] };
        Assert.Equal(LocalQuantizationState.Current, ModelHubVersions.Compare(withDraft, "c2",
            Local("c2", [.. AllFiles, ("MTP/mtp-m-BF16.gguf", 80)]), new Dictionary<string, IReadOnlyDictionary<string, HubFile>?>()).State);
        Assert.Equal(LocalQuantizationState.Outdated, ModelHubVersions.Compare(withDraft, "c2",
            Local("c2", AllFiles), new Dictionary<string, IReadOnlyDictionary<string, HubFile>?>()).State);
    }

    [Fact]
    public void AnotherProjectorVariantCounts() =>
        // The list prefers mmproj-F16; a folder with mmproj-BF16 next to the model is just as complete.
        Assert.Equal(LocalQuantizationState.Current, ModelHubVersions.Compare(Q4, "c2",
            Local("c2", ("Q4/m-00001-of-00002.gguf", 100), ("Q4/m-00002-of-00002.gguf", 50), ("mmproj-BF16.gguf", 907)),
            new Dictionary<string, IReadOnlyDictionary<string, HubFile>?>()).State);

    [Fact]
    public void AnOlderSnapshotWithTheSameChecksumsIsPresent()
    {
        var old = new Dictionary<string, IReadOnlyDictionary<string, HubFile>?>
        {
            ["c1"] = new[] { new HubFile("Q4/m-00001-of-00002.gguf", 100, "new1"), new HubFile("Q4/m-00002-of-00002.gguf", 50, "same2"), new HubFile("mmproj-F16.gguf", 10, "proj") }
                .ToDictionary(f => f.Path),
        };
        Assert.Equal(LocalQuantizationState.Current, ModelHubVersions.Compare(Q4, "c2", Local("c1", AllFiles), old).State);
    }

    [Fact]
    public void AChangedFileOnHuggingFaceOffersAnUpdateThatReusesTheRest()
    {
        // The first part was re-quantized (same size, new checksum); the second part and the projector did not change.
        var old = new Dictionary<string, IReadOnlyDictionary<string, HubFile>?>
        {
            ["c1"] = new[] { new HubFile("Q4/m-00001-of-00002.gguf", 100, "old1"), new HubFile("Q4/m-00002-of-00002.gguf", 50, "same2"), new HubFile("mmproj-F16.gguf", 10, "proj") }
                .ToDictionary(f => f.Path),
        };
        var status = ModelHubVersions.Compare(Q4, "c2", Local("c1", AllFiles), old);
        Assert.Equal(LocalQuantizationState.Outdated, status.State);
        Assert.Equal(["Q4/m-00002-of-00002.gguf", "mmproj-F16.gguf"], status.Reusable.Keys.Order(StringComparer.Ordinal));
        Assert.EndsWith(@"c1\Q4\m-00002-of-00002.gguf", status.Reusable["Q4/m-00002-of-00002.gguf"]);
    }

    [Fact]
    public void AnIncompleteOrResizedCopyIsAnUpdate()
    {
        var unknown = new Dictionary<string, IReadOnlyDictionary<string, HubFile>?> { ["c1"] = null };
        // Unknown old commit (copied by hand, offline): equal sizes count as unchanged …
        Assert.Equal(LocalQuantizationState.Current, ModelHubVersions.Compare(Q4, "c2", Local("c1", AllFiles), unknown).State);
        // … but a missing part or another size is an update.
        Assert.Equal(LocalQuantizationState.Outdated, ModelHubVersions.Compare(Q4, "c2", Local("c1", ("Q4/m-00001-of-00002.gguf", 100)), unknown).State);
        Assert.Equal(LocalQuantizationState.Outdated, ModelHubVersions.Compare(Q4, "c2", Local("c1", ("Q4/m-00001-of-00002.gguf", 90), ("Q4/m-00002-of-00002.gguf", 50), ("mmproj-F16.gguf", 10)), unknown).State);
    }
}

public sealed class ModelHubSpaceTests
{
    [Fact]
    public void OnlyMissingBytesCountTowardsTheSpaceCheck()
    {
        var root = Path.Combine(Path.GetTempPath(), "missum-space-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string repo = "unsloth/S-GGUF";
            var quant = new HubQuantization("Q4", [new HubFile("a-00001-of-00003.gguf", 1000, null), new HubFile("a-00002-of-00003.gguf", 2000, null), new HubFile("a-00003-of-00003.gguf", 3000, null)],
                [new HubFile("mmproj-F16.gguf", 400, null)]);
            Assert.Equal(6400, ModelDownloadService.BytesToDownload(root, repo, "c", quant));
            // Part 1 is in place, part 2 is half downloaded, the projector is reused from an older snapshot.
            var done = ModelHubCatalogId.FilePath(root, repo, "c", "a-00001-of-00003.gguf");
            Directory.CreateDirectory(Path.GetDirectoryName(done)!);
            File.WriteAllBytes(done, new byte[1000]);
            var part = Path.Combine(ModelHubCatalogId.SnapshotFolder(root, repo, "c"), ".download", "a-00002-of-00003.gguf.part");
            Directory.CreateDirectory(Path.GetDirectoryName(part)!);
            File.WriteAllBytes(part, new byte[500]);
            var old = Path.Combine(root, "old-mmproj.gguf");
            File.WriteAllBytes(old, new byte[400]);
            Assert.Equal(1500 + 3000, ModelDownloadService.BytesToDownload(root, repo, "c", quant, new Dictionary<string, string> { ["mmproj-F16.gguf"] = old }));
            Assert.NotNull(Missum.App.Pages.NativeAssistantPage.HubFreeSpace(root));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
