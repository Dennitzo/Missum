using System.Text.RegularExpressions;

namespace Missum.App.Services.ModelHub;

/// <summary>
/// Groups a repository's files into downloadable quantizations, the way unsloth lays them out:
/// single files at the root ("Model-Q4_K_M.gguf"), one folder per large quantization
/// ("UD-Q2_K_XL/Model-UD-Q2_K_XL-00001-of-00004.gguf") and companions next to them
/// (mmproj for vision, mtp drafts). Everything else (imatrix, *.gguf_file, support folders) is left out.
/// </summary>
public static partial class ModelHubQuantizations
{
    [GeneratedRegex(@"^(?<stem>.*)-(?<index>\d{5})-of-(?<total>\d{5})\.gguf$", RegexOptions.IgnoreCase)]
    private static partial Regex SplitPattern();

    [GeneratedRegex(@"(?:^|[-_.])(?<label>(?:UD-)?(?:I?Q\d[A-Z0-9_]*|BF16|F16|F32|MXFP4[A-Z0-9_]*))$", RegexOptions.IgnoreCase)]
    private static partial Regex LabelPattern();

    public static IReadOnlyList<HubQuantization> Group(IEnumerable<HubFile> files, IReadOnlyList<HubFile>? extras = null)
    {
        var ggufs = files.Where(f => f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) && !IsExcluded(f.Path)).ToList();
        var projectors = ggufs.Where(f => FileName(f.Path).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)).ToList();
        // The text encoder of an image model lies beside it; it is no quantization of that model.
        var models = ggufs.Where(f => !IsCompanion(f.Path) && !ModelHubMediaModels.IsCompanionFile(FileName(f.Path))).ToList();
        var draft = Draft(ggufs.Where(f => IsDraft(f.Path)));

        var groups = new Dictionary<string, List<HubFile>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in models)
        {
            var split = SplitPattern().Match(file.Path);
            var key = split.Success ? split.Groups["stem"].Value + "|" + split.Groups["total"].Value : file.Path;
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
            list.Add(file);
        }

        var result = new List<HubQuantization>();
        foreach (var (key, parts) in groups)
        {
            var ordered = parts.OrderBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToList();
            var split = SplitPattern().Match(ordered[0].Path);
            // A split model is only offered when every part is in the repository.
            if (split.Success && ordered.Count != int.Parse(split.Groups["total"].Value, System.Globalization.CultureInfo.InvariantCulture)) continue;
            var stem = split.Success ? FileName(split.Groups["stem"].Value) : Path.GetFileNameWithoutExtension(FileName(ordered[0].Path));
            var folder = Folder(ordered[0].Path);
            result.Add(new HubQuantization(Label(stem, folder), ordered, [.. Projector(projectors, folder), .. draft, .. extras ?? []]));
            _ = key;
        }
        return Distinct(result).OrderBy(q => q.ModelBytes).ThenBy(q => q.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The label is the quantization's identity (download jobs and status rows are keyed by it), so it
    /// has to be unique. Repositories with several model variants break that: unsloth/LTX-2.5-GGUF has
    /// "ltx-2.5-22b-dev-Q4_K_M.gguf" at the root and "distilled/ltx-2.5-22b-distilled-Q4_K_M.gguf"
    /// in a folder, and both reduce to "Q4_K_M". Byte-identical copies (same SHA-256 and size, e.g. a
    /// root file mirrored into a folder) are one quantization and the shallowest path is kept; genuinely
    /// different variants get the words that tell them apart: "Q4_K_M · dev", "Q4_K_M · distilled".
    /// </summary>
    private static List<HubQuantization> Distinct(List<HubQuantization> quantizations)
    {
        var result = new List<HubQuantization>();
        foreach (var same in quantizations.GroupBy(q => q.Label, StringComparer.OrdinalIgnoreCase))
        {
            var copies = same
                .OrderBy(q => q.Primary.Path.Count(c => c == '/'))
                .ThenBy(q => q.Primary.Path, StringComparer.OrdinalIgnoreCase)
                .DistinctBy(Content)
                .ToList();
            if (copies.Count == 1) { result.Add(copies[0]); continue; }
            var words = copies.Select(q => VariantWords(q.Primary.Path, q.Label)).ToList();
            // Words every variant shares (model name, size) say nothing about the difference.
            var shared = words.Skip(1).Aggregate(new HashSet<string>(words[0], StringComparer.OrdinalIgnoreCase), (all, next) => { all.IntersectWith(next); return all; });
            var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < copies.Count; index++)
            {
                var variant = string.Join("-", words[index].Where(w => !shared.Contains(w)));
                var label = variant.Length > 0 ? copies[index].Label + " · " + variant : copies[index].Label;
                // Last resort for names that differ only in what the tokens drop: the path is always unique.
                if (!labels.Add(label)) labels.Add(label = copies[index].Label + " · " + copies[index].Primary.Path);
                result.Add(copies[index] with { Label = label });
            }
        }
        return result;
    }

    /// <summary>Same files byte for byte; without a SHA-256 the path stands in, so unknown files never merge.</summary>
    private static string Content(HubQuantization quantization) =>
        string.Join("|", quantization.Parts.Select(p => p.Sha256 is { Length: > 0 } sha ? sha.ToUpperInvariant() + ":" + p.Size.ToString(System.Globalization.CultureInfo.InvariantCulture) : p.Path));

    /// <summary>"distilled/ltx-2.5-22b-distilled-Q4_K_M.gguf" with label "Q4_K_M" → distilled, ltx, 2.5, 22b.</summary>
    private static List<string> VariantWords(string path, string label)
    {
        var name = Path.GetFileNameWithoutExtension(FileName(path));
        if (SplitPattern().Match(FileName(path)) is { Success: true } split) name = split.Groups["stem"].Value;
        if (name.EndsWith(label, StringComparison.OrdinalIgnoreCase)) name = name[..^label.Length];
        var folder = Folder(path);
        // A folder named after the quantization itself ("Q4_K_M/") is no variant.
        if (string.Equals(FileName(folder), label, StringComparison.OrdinalIgnoreCase)) folder = Folder(folder);
        return (folder + "/" + name).Split(['/', '-', '_'], StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>"Qwen3.8-Flash-Next-UD-Q2_K_XL" → "UD-Q2_K_XL"; a quantization folder name wins.</summary>
    internal static string Label(string stem, string folder)
    {
        var folderName = FileName(folder);
        if (folderName.Length > 0 && LabelPattern().Match(folderName) is { Success: true } byFolder && byFolder.Value.TrimStart('-', '_', '.').Length == folderName.Length)
            return folderName;
        var match = LabelPattern().Match(stem);
        return match.Success ? match.Groups["label"].Value : stem;
    }

    /// <summary>The vision projector catalog.py would pair: nearest mmproj walking up from the model's folder.</summary>
    private static List<HubFile> Projector(List<HubFile> projectors, string folder)
    {
        for (var current = folder; ; current = Folder(current))
        {
            var here = projectors.Where(p => string.Equals(Folder(p.Path), current, StringComparison.OrdinalIgnoreCase)).ToList();
            if (here.Count > 0)
            {
                // Prefer the 16-bit projector, the usual choice; never download all variants.
                var pick = here.OrderBy(p => FileName(p.Path).Contains("F16", StringComparison.OrdinalIgnoreCase) && !FileName(p.Path).Contains("BF16", StringComparison.OrdinalIgnoreCase) ? 0
                    : FileName(p.Path).Contains("BF16", StringComparison.OrdinalIgnoreCase) ? 1 : 2).First();
                return [pick];
            }
            if (current.Length == 0) return [];
        }
    }

    /// <summary>
    /// One speculative-decoding draft (MTP head) for the whole repository, never every variant: the
    /// native catalog links any draft in the snapshot to each quantization. Only self-contained heads:
    /// "shared-" heads borrow the target's token embedding, which the official llama.cpp build
    /// rejects at load (tested with b12780), and the catalog ignores them. Q8_0 is preferred: a draft step is dominated by the output projection,
    /// which runs faster at 8 bits, and BF16 has no hardware support on pre-Ampere GPUs (Turing),
    /// so it comes last. F16 is the 16-bit choice when no 8-bit head exists. Among equal files
    /// the shallowest path wins (unsloth places the recommended head at the root as well).
    /// </summary>
    internal static List<HubFile> Draft(IEnumerable<HubFile> drafts)
    {
        var pick = drafts
            .Where(d => !SplitPattern().IsMatch(d.Path) && !FileName(d.Path).Contains("shared", StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => Array.FindIndex(DraftPrefixes, prefix => FileName(d.Path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) is var kind and >= 0 ? kind : DraftPrefixes.Length)
            .ThenBy(d => DraftPrecisionRank(FileName(d.Path)))
            .ThenBy(d => d.Path.Count(c => c == '/'))
            .ThenBy(d => d.Path, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        return pick is null ? [] : [pick];
    }

    private static int DraftPrecisionRank(string name)
    {
        string[] order = ["Q8_0", "F16", "Q6_K", "Q5_K_M", "Q4_K_M"];
        var stem = Path.GetFileNameWithoutExtension(name);
        for (var index = 0; index < order.Length; index++)
            if (stem.EndsWith(order[index], StringComparison.OrdinalIgnoreCase)
                && !(order[index] == "F16" && stem.EndsWith("BF16", StringComparison.OrdinalIgnoreCase)))
                return index;
        return stem.EndsWith("BF16", StringComparison.OrdinalIgnoreCase) ? order.Length + 1 : order.Length;
    }

    /// <summary>An MTP/draft head: an mtp-, dspark-, dflash-, eagle- or draft- file or one in such a folder.</summary>
    public static bool IsDraft(string path)
    {
        var name = FileName(path);
        return DraftPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            || path.Split('/').SkipLast(1).Any(part => DraftPrefixes.Any(prefix => part.Equals(prefix, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>A vision projector (mmproj-*).</summary>
    public static bool IsProjector(string path) => FileName(path).StartsWith("mmproj", StringComparison.OrdinalIgnoreCase);

    // Speculative-decoding drafts (mtp, dspark, dflash, eagle, draft) belong to a model; they are no model of their
    // own. unsloth ships DFlash drafts as "dflash-<model>-<quant>.gguf" at the root and in a "dflash/" folder
    // (unsloth/Muse-Glimmer-1.5-30B-GGUF); the runtime loads them with --spec-type draft-dflash.
    private static readonly string[] DraftPrefixes = ["mtp", "dspark", "dflash", "eagle", "draft"];

    private static bool IsCompanion(string path)
    {
        var name = FileName(path);
        return name.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase)
            || DraftPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            || path.Split('/').SkipLast(1).Any(part => DraftPrefixes.Any(prefix => part.Equals(prefix, StringComparison.OrdinalIgnoreCase)))
            || name.Contains("imatrix", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsExcluded(string path) =>
        path.Contains("Mainline_Support", StringComparison.OrdinalIgnoreCase)
        || FileName(path).Contains("imatrix", StringComparison.OrdinalIgnoreCase);

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string Folder(string path) => path.LastIndexOf('/') is var index and >= 0 ? path[..index] : "";
}
