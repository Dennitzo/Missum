using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Missum.Core.Research;

/// <summary>Status of one proof in the Lean net of a Claude Science project.</summary>
public enum LeanNetStatus { Verified, Stale, Unchecked, Open, Failed, Missing }

public sealed record LeanNetTheorem(string Name, string Statement, IReadOnlyList<string> Axioms);

public sealed record LeanNetReference(int? Chapter, string Section, int Line);

public sealed record LeanNetNode(string Id, string Path, string Title, string Branch, string? Twig, int? Chapter, int Ring,
    string Statement, LeanNetStatus Status, string StatusDetail, IReadOnlyList<LeanNetTheorem> Theorems,
    IReadOnlyList<string> Problems, IReadOnlyList<LeanNetReference> References, DateTimeOffset? CheckedAt, int Lines, bool Root);

/// <summary>From builds on To. Kind: spoke (same branch or root), ring (neighbouring branches), chord (distant branches).</summary>
public sealed record LeanNetEdge(string From, string To, string Kind, bool Declared);

public sealed record LeanNetBranch(string Id, string Title, int Count, int Verified, int Open);

public sealed record LeanNetRing(int Index, int? FirstChapter, int? LastChapter, string Label);

public sealed record LeanNetSnapshot(string ProjectName, IReadOnlyList<LeanNetBranch> Branches, IReadOnlyList<LeanNetRing> Rings,
    IReadOnlyList<LeanNetNode> Nodes, IReadOnlyList<LeanNetEdge> Edges, int Drafts, DateTimeOffset BuiltAt, string Signature)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

/// <summary>
/// Builds the "spider web" of a Claude Science project's Lean proofs: work/lean/&lt;Ast&gt;/[&lt;Zweig&gt;/]&lt;Beweis&gt;.lean,
/// the header block of each file (Beweis, Kapitel, Baut auf, Aussage), Missum's Lean receipts and the
/// publication's references. Read-only; nothing in the project changes.
/// </summary>
public static partial class LeanProofNet
{
    public const string RootBranch = "Basis";
    public const string UnassignedBranch = "OhneZuordnung";
    private const int MaximumFiles = 2000;
    private const int MaximumFileBytes = 256_000;
    private const int MaximumReceipts = 4000;

    // The proof checker rejects these tokens anywhere in a source, including comments.
    private static readonly HashSet<string> CheckerForbidden = new(StringComparer.Ordinal)
    {
        "sorry", "sorryAx", "admit", "axiom", "constant", "set_option", "import", "prelude", "run_cmd", "run_tac", "run_elab",
        "elab", "elab_rules", "macro", "macro_rules", "syntax", "initialize", "builtin_initialize", "attribute", "IO", "System",
        "Lean", "unsafe", "extern", "implemented_by", "register_option", "simproc", "builtin_simproc", "native_decide",
        "ofReduceBool", "ofReduceNat", "export", "notation", "infix", "infixl", "infixr", "prefix", "postfix",
    };

    private static readonly string[] Admissions = ["sorry", "admit", "axiom"];

    public static string LeanDirectory(string projectRoot) => System.IO.Path.Combine(projectRoot, "work", "lean");

    /// <summary>Cheap change signature: file names, sizes and times of the proof tree, receipts and the publication.</summary>
    public static string Signature(string projectRoot)
    {
        var builder = new StringBuilder();
        var lean = LeanDirectory(projectRoot);
        foreach (var file in EnumerateProofFiles(lean).Concat(EnumerateReceipts(lean)).Take(MaximumFiles + MaximumReceipts))
        {
            var info = new FileInfo(file);
            builder.Append(file).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
        }
        var publication = System.IO.Path.Combine(projectRoot, "Publikation.md");
        if (File.Exists(publication)) builder.Append(new FileInfo(publication).LastWriteTimeUtc.Ticks);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())))[..24];
    }

    public static LeanNetSnapshot Build(string projectRoot, CancellationToken cancellationToken = default)
    {
        var lean = LeanDirectory(projectRoot);
        var signature = Signature(projectRoot);
        var receipts = ReadReceipts(lean, cancellationToken);
        var references = ReadPublicationReferences(System.IO.Path.Combine(projectRoot, "Publikation.md"));
        var drafts = 0;
        var nodes = new List<NodeDraft>();
        foreach (var file in EnumerateProofFiles(lean).Take(MaximumFiles))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = System.IO.Path.GetRelativePath(lean, file).Replace('\\', '/');
            if (!relative.Contains('/') && GeneratedName().IsMatch(System.IO.Path.GetFileName(relative))) { drafts++; continue; }
            nodes.Add(ReadNode(file, relative, receipts, references));
        }

        var byId = nodes.ToDictionary(node => node.Id, StringComparer.OrdinalIgnoreCase);
        // The centre is the foundation itself: a Basis proof that builds on nothing, directly in the branch
        // folder, and the one most other proofs name as their foundation.
        static int Used(NodeDraft candidate, List<NodeDraft> all) => all.Count(other => other.DependsOn.Any(dependency =>
            dependency.Equals(candidate.Id, StringComparison.OrdinalIgnoreCase)
            || dependency.Equals(System.IO.Path.GetFileName(candidate.Id), StringComparison.OrdinalIgnoreCase)));
        var root = nodes.Where(node => node.Branch == RootBranch)
                .OrderBy(node => node.DependsOn.Count == 0 ? 0 : 1).ThenBy(node => node.Twig is null ? 0 : 1)
                .ThenBy(node => node.Chapter ?? int.MaxValue).ThenByDescending(node => Used(node, nodes)).ThenBy(node => node.Id, StringComparer.Ordinal)
                .FirstOrDefault()
            ?? nodes.OrderBy(node => node.Chapter ?? int.MaxValue).ThenBy(node => node.Id, StringComparer.Ordinal).FirstOrDefault();
        if (root is not null) root.Root = true;

        // Declared foundations; unresolved names become visible gaps in the net.
        var edges = new List<(string From, string To, bool Declared)>();
        var missing = new Dictionary<string, NodeDraft>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes)
            foreach (var dependency in node.DependsOn)
            {
                var target = Resolve(dependency, byId, nodes);
                if (target is null)
                {
                    var id = "fehlt:" + dependency;
                    if (!missing.TryGetValue(id, out target))
                        missing[id] = target = new NodeDraft(id, dependency + ".lean", Humanize(LastSegment(dependency)), node.Branch, node.Twig)
                        { Status = LeanNetStatus.Missing, StatusDetail = "Grundlage ohne Lean-Datei: „" + dependency + "“.", Chapter = node.Chapter, MissingFor = node };
                }
                if (!ReferenceEquals(target, node)) edges.Add((node.Id, target.Id, true));
            }
        nodes.AddRange(missing.Values);

        // Each chapter of the publication is its own ring; the root sits in the centre.
        var chapters = nodes.Where(node => !node.Root && node.Chapter is not null).Select(node => node.Chapter!.Value).ToArray();
        var rings = BuildRings(chapters);
        foreach (var node in nodes)
        {
            if (node.Root) { node.Ring = -1; continue; }
            node.Ring = node.Chapter is { } chapter ? rings.FindIndex(ring => ring.FirstChapter <= chapter && chapter <= ring.LastChapter) : -1;
            if (node.Ring < 0)
            {
                if (rings.All(ring => ring.FirstChapter is not null)) rings.Add(new LeanNetRing(rings.Count, null, null, "ohne Kapitel"));
                node.Ring = rings.Count - 1;
            }
        }
        foreach (var gap in missing.Values) gap.Ring = Math.Max(0, gap.MissingFor!.Ring - 1);

        // Undeclared proofs hang on the previous proof of their branch, the first one on the root.
        foreach (var group in nodes.Where(node => !node.Root && node.Status != LeanNetStatus.Missing).GroupBy(node => node.Branch))
        {
            NodeDraft? previous = null;
            foreach (var node in group.OrderBy(node => node.Ring).ThenBy(node => node.Chapter ?? int.MaxValue).ThenBy(node => node.Id, StringComparer.Ordinal))
            {
                if (node.DependsOn.Count == 0 && (previous ?? root) is { } parent && !ReferenceEquals(parent, node)) edges.Add((node.Id, parent.Id, false));
                previous = node;
            }
        }
        foreach (var gap in missing.Values)
            if (root is not null && gap.DependsOn.Count == 0) edges.Add((gap.Id, root.Id, false));

        var order = OrderBranches(nodes.Where(node => !node.Root).Select(node => node.Branch).Distinct(StringComparer.Ordinal).ToArray(),
            edges, nodes.ToDictionary(node => node.Id, node => node, StringComparer.OrdinalIgnoreCase));
        var lookup = nodes.ToDictionary(node => node.Id, node => node, StringComparer.OrdinalIgnoreCase);
        var resultEdges = edges.Distinct().Select(edge =>
        {
            var from = lookup[edge.From];
            var to = lookup[edge.To];
            var kind = from.Root || to.Root || from.Branch == to.Branch ? "spoke"
                : CircularDistance(order, from.Branch, to.Branch) <= 1 ? "ring" : "chord";
            return new LeanNetEdge(edge.From, edge.To, kind, edge.Declared);
        }).ToArray();

        var branches = order.Select(branch =>
        {
            var members = nodes.Where(node => node.Branch == branch && !node.Root && node.Status != LeanNetStatus.Missing).ToArray();
            return new LeanNetBranch(branch, branch == UnassignedBranch ? "Ohne Zuordnung" : Humanize(branch), members.Length,
                members.Count(node => node.Status == LeanNetStatus.Verified), members.Count(node => node.Status is LeanNetStatus.Open or LeanNetStatus.Failed));
        }).ToArray();

        var projectName = new DirectoryInfo(projectRoot).Name;
        return new LeanNetSnapshot(projectName, branches, rings, nodes.Select(node => node.ToNode()).ToArray(), resultEdges, drafts,
            DateTimeOffset.UtcNow, signature);
    }

    private static NodeDraft? Resolve(string dependency, Dictionary<string, NodeDraft> byId, List<NodeDraft> nodes)
    {
        if (byId.TryGetValue(dependency, out var exact)) return exact;
        var name = LastSegment(dependency);
        var matches = nodes.Where(node => LastSegment(node.Id).Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static NodeDraft ReadNode(string file, string relative, ReceiptIndex receipts, Dictionary<string, List<LeanNetReference>> references)
    {
        var id = relative[..^".lean".Length];
        var parts = id.Split('/');
        var branch = parts.Length > 1 ? parts[0] : UnassignedBranch;
        var twig = parts.Length > 2 ? parts[1] : null;
        var node = new NodeDraft(id, "work/lean/" + relative, Humanize(parts[^1]), branch, twig);
        byte[] bytes;
        try
        {
            var info = new FileInfo(file);
            if (info.Length > MaximumFileBytes) { node.Problems.Add("Datei ist größer als 256 KB."); node.Status = LeanNetStatus.Failed; return node; }
            bytes = File.ReadAllBytes(file);
        }
        catch (IOException exception) { node.Problems.Add(exception.Message); return node; }
        catch (UnauthorizedAccessException exception) { node.Problems.Add(exception.Message); return node; }

        var withoutBom = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes[3..] : bytes;
        var text = Encoding.UTF8.GetString(withoutBom);
        node.Lines = text.Count(character => character == '\n') + 1;
        ReadHeader(text, node);
        var code = StripCommentsAndStrings(text);
        foreach (Match match in TheoremPattern().Matches(code)) node.DeclaredTheorems.Add(match.Groups[1].Value);
        var tokens = WordPattern().Matches(code).Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
        var admissions = Admissions.Where(tokens.Contains).ToArray();
        if (admissions.Length > 0) node.Problems.Add("Enthält " + string.Join(", ", admissions) + " – der Beweis ist noch nicht vollständig.");
        // Like the checker, allowed import lines are removed before the word scan.
        var withoutImports = ImportPattern().Replace(text, match => ImportAllowed().IsMatch(match.Groups[1].Value.Trim()) ? "" : match.Value);
        var rejected = WordPattern().Matches(withoutImports).Select(match => match.Value).Where(CheckerForbidden.Contains)
            .Except(admissions, StringComparer.Ordinal).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (rejected.Length > 0) node.Problems.Add("Die Prüfung lehnt diese Wörter ab (auch in Kommentaren): " + string.Join(", ", rejected) + ".");
        if (text.Contains('#')) node.Problems.Add("Die Prüfung lehnt #-Befehle ab (auch in Kommentaren).");
        foreach (Match import in ImportPattern().Matches(text))
            if (!ImportAllowed().IsMatch(import.Groups[1].Value.Trim())) node.Problems.Add("Nicht erlaubter Import: " + import.Groups[1].Value.Trim() + ".");

        node.References.AddRange(references.GetValueOrDefault(node.Path) ?? []);
        node.Chapter ??= node.References.Where(reference => reference.Chapter is not null).Select(reference => reference.Chapter).Min();

        var rawHash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var textHash = Convert.ToHexStringLower(SHA256.HashData(withoutBom));
        var receipt = receipts.ByHash(rawHash, textHash);
        if (admissions.Length > 0)
        {
            node.Status = LeanNetStatus.Open;
            node.StatusDetail = "Offen: " + string.Join(", ", admissions) + " im Beweis.";
        }
        else if (receipt is not null && receipt.Accepted)
        {
            node.Status = LeanNetStatus.Verified;
            node.StatusDetail = "Vom Lean-Kernel geprüft, Axiomprüfung bestanden.";
        }
        else if (receipt is not null)
        {
            node.Status = LeanNetStatus.Failed;
            node.StatusDetail = "Prüfung fehlgeschlagen: " + receipt.Message;
        }
        else if (receipts.ByPath("lean/" + relative) is not null)
        {
            node.Status = LeanNetStatus.Stale;
            node.StatusDetail = "Seit der letzten Prüfung geändert – erneut prüfen.";
        }
        else
        {
            node.Status = LeanNetStatus.Unchecked;
            node.StatusDetail = "Noch nicht mit Missums Lean-Prüfung geprüft.";
        }
        if (receipt is not null)
        {
            node.CheckedAt = receipt.Time;
            // Generated helper lemmas (simp sets, matchers) are compiler details, not the project's statements.
            node.Theorems.AddRange(receipt.Proofs.Where(proof => !proof.Name.Contains("missumExample", StringComparison.Ordinal)
                && !proof.Name.Contains("._", StringComparison.Ordinal)));
        }
        if (node.Theorems.Count == 0) node.Theorems.AddRange(node.DeclaredTheorems.Select(name => new LeanNetTheorem(name, "", [])));
        return node;
    }

    private static void ReadHeader(string text, NodeDraft node)
    {
        var header = HeaderBlock().Match(text);
        var lines = header.Success ? header.Groups[1].Value.Split('\n')
            : text.Split('\n').TakeWhile(line => line.TrimStart().StartsWith("--", StringComparison.Ordinal) || line.Trim().Length == 0)
                .Select(line => line.TrimStart().TrimStart('-')).ToArray();
        string? current = null;
        var statement = new StringBuilder();
        foreach (var raw in lines)
        {
            var line = raw.Trim().TrimEnd('\r');
            var field = FieldPattern().Match(line);
            if (field.Success)
            {
                current = field.Groups[1].Value.ToLowerInvariant();
                var value = field.Groups[2].Value.Trim();
                switch (current)
                {
                    case "beweis" or "titel" when value.Length > 0: node.Title = value; break;
                    case "kapitel": if (DigitsPattern().Match(value) is { Success: true } number && int.TryParse(number.Value, out var chapter)) node.Chapter = chapter; break;
                    case "baut auf":
                        foreach (var dependency in value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            if (NormalizeDependency(dependency) is { Length: > 0 } normalized && !normalized.Equals("-", StringComparison.Ordinal)
                                && !normalized.Equals("keine", StringComparison.OrdinalIgnoreCase)) node.DependsOn.Add(normalized);
                        break;
                    case "aussage": statement.Append(value); break;
                }
                continue;
            }
            if (current == "aussage" && line.Length > 0) statement.Append(' ').Append(line);
        }
        node.Statement = statement.ToString().Trim();
    }

    private static string NormalizeDependency(string value)
    {
        var path = value.Trim().Trim('`', '"', '„', '“').Replace('\\', '/');
        foreach (var prefix in new[] { "work/lean/", "lean/" })
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) path = path[prefix.Length..];
        if (path.EndsWith(".lean", StringComparison.OrdinalIgnoreCase)) path = path[..^5];
        return path.Trim('/');
    }

    private static Dictionary<string, List<LeanNetReference>> ReadPublicationReferences(string publication)
    {
        var result = new Dictionary<string, List<LeanNetReference>>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(publication)) return result;
        int? chapter = null;
        var section = "";
        var number = 0;
        try
        {
            foreach (var line in File.ReadLines(publication))
            {
                number++;
                if (line.StartsWith('#'))
                {
                    var heading = line.TrimStart('#').Trim();
                    if (line.StartsWith("## ", StringComparison.Ordinal))
                        chapter = ChapterHeading().Match(heading) is { Success: true } match ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
                    if (line.StartsWith("## ", StringComparison.Ordinal) || line.StartsWith("### ", StringComparison.Ordinal)) section = heading;
                    continue;
                }
                foreach (Match match in PublicationLeanLink().Matches(line))
                {
                    var path = match.Value;
                    if (!result.TryGetValue(path, out var list)) result[path] = list = [];
                    if (list.Count < 24 && list.All(item => item.Section != section || item.Chapter != chapter)) list.Add(new LeanNetReference(chapter, section, number));
                }
            }
        }
        catch (IOException) { }
        return result;
    }

    private static List<LeanNetRing> BuildRings(int[] chapters)
    {
        // One ring per chapter, in the publication's order; nothing is grouped.
        var rings = new List<LeanNetRing>();
        foreach (var chapter in chapters.Distinct().Order()) rings.Add(new LeanNetRing(rings.Count, chapter, chapter, "Kap. " + chapter));
        return rings;
    }

    /// <summary>Order branches around the centre so that strongly connected branches are neighbours.</summary>
    internal static string[] OrderBranches(string[] branches, List<(string From, string To, bool Declared)> edges, Dictionary<string, NodeDraft> nodes)
    {
        var sorted = branches.OrderBy(branch => branch == UnassignedBranch ? 1 : 0).ThenBy(branch => branch, StringComparer.Ordinal).ToArray();
        if (sorted.Length <= 3) return sorted;
        var weight = new Dictionary<(string, string), int>();
        foreach (var edge in edges)
        {
            if (!nodes.TryGetValue(edge.From, out var from) || !nodes.TryGetValue(edge.To, out var to) || from.Root || to.Root || from.Branch == to.Branch) continue;
            var key = string.CompareOrdinal(from.Branch, to.Branch) < 0 ? (from.Branch, to.Branch) : (to.Branch, from.Branch);
            weight[key] = weight.GetValueOrDefault(key) + 1;
        }
        if (weight.Count == 0) return sorted;
        int Cost(IReadOnlyList<string> order)
        {
            var cost = 0;
            foreach (var pair in weight)
            {
                var distance = CircularDistance(order, pair.Key.Item1, pair.Key.Item2);
                cost += pair.Value * (distance - 1);
            }
            return cost;
        }
        if (sorted.Length <= 8)
        {
            var best = sorted;
            var bestCost = Cost(sorted);
            foreach (var permutation in Permutations(sorted[1..]))
            {
                var candidate = new[] { sorted[0] }.Concat(permutation).ToArray();
                var cost = Cost(candidate);
                if (cost < bestCost) { best = candidate; bestCost = cost; }
            }
            return best;
        }
        // Greedy chain for large nets: always continue with the most strongly connected branch.
        var ordered = new List<string> { sorted.OrderByDescending(branch => weight.Where(pair => pair.Key.Item1 == branch || pair.Key.Item2 == branch).Sum(pair => pair.Value)).First() };
        var remaining = sorted.Except(ordered).ToList();
        while (remaining.Count > 0)
        {
            var last = ordered[^1];
            var next = remaining.OrderByDescending(branch => weight.GetValueOrDefault(string.CompareOrdinal(last, branch) < 0 ? (last, branch) : (branch, last)))
                .ThenBy(branch => branch, StringComparer.Ordinal).First();
            ordered.Add(next);
            remaining.Remove(next);
        }
        return ordered.ToArray();
    }

    private static IEnumerable<string[]> Permutations(string[] items)
    {
        if (items.Length <= 1) { yield return items; yield break; }
        for (var index = 0; index < items.Length; index++)
        {
            var rest = items.Where((_, position) => position != index).ToArray();
            foreach (var tail in Permutations(rest)) yield return [items[index], .. tail];
        }
    }

    private static int CircularDistance(IReadOnlyList<string> order, string a, string b)
    {
        var first = IndexOf(order, a);
        var second = IndexOf(order, b);
        if (first < 0 || second < 0) return 0;
        var distance = Math.Abs(first - second);
        return Math.Min(distance, order.Count - distance);
    }

    private static int IndexOf(IReadOnlyList<string> order, string value)
    {
        for (var index = 0; index < order.Count; index++) if (order[index] == value) return index;
        return -1;
    }

    private static IEnumerable<string> EnumerateProofFiles(string lean)
    {
        if (!Directory.Exists(lean)) yield break;
        var pending = new Stack<string>();
        pending.Push(lean);
        while (pending.TryPop(out var directory))
        {
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(directory); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries.Order(StringComparer.Ordinal))
            {
                var name = System.IO.Path.GetFileName(entry);
                if (Directory.Exists(entry))
                {
                    // Lake packages, Missum's own audit files and archives are not part of the net.
                    if (name.StartsWith('.') || name.StartsWith('_')) continue;
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) continue;
                    pending.Push(entry);
                }
                else if (name.EndsWith(".lean", StringComparison.OrdinalIgnoreCase)) yield return entry;
            }
        }
    }

    private static IEnumerable<string> EnumerateReceipts(string lean)
    {
        var receipts = System.IO.Path.Combine(lean, ".missum", "receipts");
        if (Directory.Exists(receipts))
            foreach (var file in Directory.EnumerateFiles(receipts, "receipt-*.json").Order(StringComparer.Ordinal)) yield return file;
        if (Directory.Exists(lean))
            foreach (var file in Directory.EnumerateFiles(lean, "receipt-*.json").Order(StringComparer.Ordinal)) yield return file;
    }

    private static ReceiptIndex ReadReceipts(string lean, CancellationToken cancellationToken)
    {
        var index = new ReceiptIndex();
        foreach (var file in EnumerateReceipts(lean).Take(MaximumReceipts))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 4 * 1024 * 1024) continue;
                using var document = JsonDocument.Parse(File.ReadAllBytes(file));
                var root = document.RootElement;
                if (Text(root, "operation") != "check") continue;
                var accepted = root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True
                    && Text(root, "formalVerification") == "KernelAccepted" && Text(root, "axiomAudit") == "passed";
                var proofs = new List<LeanNetTheorem>();
                if (root.TryGetProperty("proofs", out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var proof in list.EnumerateArray().Take(64))
                        proofs.Add(new LeanNetTheorem(Text(proof, "declaration"), Limit(Text(proof, "statement"), 1200),
                            proof.TryGetProperty("axioms", out var axioms) && axioms.ValueKind == JsonValueKind.Array
                                ? axioms.EnumerateArray().Where(axiom => axiom.ValueKind == JsonValueKind.String).Select(axiom => axiom.GetString()!).ToArray() : []));
                var message = Text(root, "message");
                if (message.Length == 0 && root.TryGetProperty("diagnostics", out var diagnostics) && diagnostics.ValueKind == JsonValueKind.Array)
                    message = string.Join(" ", diagnostics.EnumerateArray().Where(line => line.ValueKind == JsonValueKind.String).Take(3).Select(line => line.GetString()));
                index.Add(new Receipt(Text(root, "source"), Text(root, "sourceSha256"), Text(root, "sourceFileSha256"), accepted,
                    Limit(message.Length == 0 ? "ohne Meldung" : message, 600), proofs, new DateTimeOffset(info.LastWriteTimeUtc)));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return index;
    }

    private static string StripCommentsAndStrings(string source)
    {
        var builder = new StringBuilder(source.Length);
        var depth = 0;
        var inString = false;
        for (var index = 0; index < source.Length; index++)
        {
            var character = source[index];
            if (depth > 0)
            {
                if (character == '/' && index + 1 < source.Length && source[index + 1] == '-') { depth++; index++; }
                else if (character == '-' && index + 1 < source.Length && source[index + 1] == '/') { depth--; index++; }
                else if (character == '\n') builder.Append('\n');
                continue;
            }
            if (inString)
            {
                if (character == '\\') index++;
                else if (character == '"') inString = false;
                continue;
            }
            if (character == '-' && index + 1 < source.Length && source[index + 1] == '-')
            {
                while (index < source.Length && source[index] != '\n') index++;
                builder.Append('\n');
                continue;
            }
            if (character == '/' && index + 1 < source.Length && source[index + 1] == '-') { depth = 1; index++; continue; }
            if (character == '"') { inString = true; continue; }
            builder.Append(character);
        }
        return builder.ToString();
    }

    /// <summary>"GowdyKlammeralgebra" → "Gowdy Klammeralgebra"; "NFieldCurrent" → "N Field Current".</summary>
    public static string Humanize(string name)
    {
        var spaced = HumpPattern().Replace(name.Replace('_', ' ').Replace('-', ' '), " ");
        return string.Join(' ', spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string LastSegment(string id) => id[(id.LastIndexOf('/') + 1)..];
    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length] + " …";
    private static string Text(JsonElement item, string field) => item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    [GeneratedRegex(@"^(?:MissumAudit[0-9a-f]{8,}|Proof[0-9a-f]{16})\.lean$")]
    private static partial Regex GeneratedName();
    [GeneratedRegex(@"^\s*/-!?(.*?)-/", RegexOptions.Singleline)]
    private static partial Regex HeaderBlock();
    [GeneratedRegex(@"^(Beweis|Titel|Kapitel|Baut auf|Aussage)\s*:\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex FieldPattern();
    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitsPattern();
    [GeneratedRegex(@"(?m)^[ \t]*(?:@\[[^\]]*\][ \t]*)?(?:(?:private|protected|noncomputable)[ \t]+)*(?:theorem|lemma)[ \t]+([^\s:({\[]+)")]
    private static partial Regex TheoremPattern();
    [GeneratedRegex(@"[^\W]+")]
    private static partial Regex WordPattern();
    [GeneratedRegex(@"(?m)^[ \t]*import[ \t]+([^\r\n]+)")]
    private static partial Regex ImportPattern();
    [GeneratedRegex(@"^(?:(?:Mathlib|Std|Init)(?:\.[A-Za-z0-9_]+)*\s*)+$")]
    private static partial Regex ImportAllowed();
    [GeneratedRegex(@"^(\d+)\.")]
    private static partial Regex ChapterHeading();
    [GeneratedRegex(@"work/lean/[A-Za-z0-9_./-]+?\.lean")]
    private static partial Regex PublicationLeanLink();
    [GeneratedRegex(@"(?<=[a-zäöüß])(?=[A-ZÄÖÜ])|(?<=[A-ZÄÖÜ])(?=[A-ZÄÖÜ][a-zäöüß])")]
    private static partial Regex HumpPattern();

    private sealed record Receipt(string Source, string TextHash, string FileHash, bool Accepted, string Message,
        IReadOnlyList<LeanNetTheorem> Proofs, DateTimeOffset Time);

    private sealed class ReceiptIndex
    {
        private readonly Dictionary<string, Receipt> _hash = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Receipt> _path = new(StringComparer.OrdinalIgnoreCase);

        public void Add(Receipt receipt)
        {
            foreach (var key in new[] { receipt.TextHash, receipt.FileHash }.Where(key => key.Length == 64))
                if (!_hash.TryGetValue(key, out var existing) || Better(receipt, existing)) _hash[key] = receipt;
            if (receipt.Source.Length > 0 && (!_path.TryGetValue(receipt.Source, out var previous) || receipt.Time > previous.Time)) _path[receipt.Source] = receipt;
        }

        // The newest receipt counts; an accepted check of identical content outranks a later failure
        // caused by the environment (for example a missing toolchain).
        private static bool Better(Receipt candidate, Receipt existing) =>
            candidate.Accepted != existing.Accepted ? candidate.Accepted : candidate.Time > existing.Time;

        public Receipt? ByHash(string rawHash, string textHash) => _hash.GetValueOrDefault(rawHash) ?? _hash.GetValueOrDefault(textHash);
        public Receipt? ByPath(string source) => _path.GetValueOrDefault(source);
    }

    internal sealed class NodeDraft(string id, string path, string title, string branch, string? twig)
    {
        public string Id { get; } = id;
        public string Path { get; } = path;
        public string Title { get; set; } = title;
        public string Branch { get; } = branch;
        public string? Twig { get; } = twig;
        public int? Chapter { get; set; }
        public int Ring { get; set; }
        public bool Root { get; set; }
        public string Statement { get; set; } = "";
        public LeanNetStatus Status { get; set; } = LeanNetStatus.Unchecked;
        public string StatusDetail { get; set; } = "";
        public List<string> DependsOn { get; } = [];
        public List<string> DeclaredTheorems { get; } = [];
        public List<LeanNetTheorem> Theorems { get; } = [];
        public List<string> Problems { get; } = [];
        public List<LeanNetReference> References { get; } = [];
        public DateTimeOffset? CheckedAt { get; set; }
        public int Lines { get; set; }
        public NodeDraft? MissingFor { get; init; }

        public LeanNetNode ToNode() => new(Id, Path, Title, Branch, Twig, Chapter, Ring, Statement, Status, StatusDetail,
            Theorems.ToArray(), Problems.ToArray(), References.ToArray(), CheckedAt, Lines, Root);
    }
}
