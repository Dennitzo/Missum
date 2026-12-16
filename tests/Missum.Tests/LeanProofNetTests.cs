using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Missum.Core.Research;

namespace Missum.Tests;

public sealed class LeanProofNetTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "missum-lean-net-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private static string Header(string title, int chapter, string dependsOn, string statement) =>
        $"/-\nBeweis: {title}\nKapitel: {chapter}\nBaut auf: {dependsOn}\nAussage: {statement}\n-/\n\n";

    [Fact]
    public void BuildsTheWebFromFoldersHeadersReceiptsAndThePublication()
    {
        var basis = Header("Führungsgleichung", 2, "keine", "Die Phase führt die Teilchen.")
            + "theorem fuehrungsgleichung (x : Nat) : x = x := rfl\n";
        Write("work/lean/Basis/Fuehrungsgleichung.lean", basis);
        // Sorts before the foundation, but builds on it: the centre stays the foundation.
        Write("work/lean/Basis/Ableitung.lean", Header("Ableitung", 5, "Basis/Fuehrungsgleichung", "Ableitung der Phase.")
            + "theorem ableitung : True := trivial\n");
        Write("work/lean/GeometrieFeld/ADM/AdmZwang.lean", Header("ADM-Zwang", 5, "Basis/Fuehrungsgleichung", "Zwang bleibt erhalten.")
            + "import Mathlib\n\ntheorem admZwang : True := trivial\n");
        Write("work/lean/GeometrieFeld/NFelder.lean", Header("n Felder", 9, "AdmZwang; FehlendesLemma", "n Felder koppeln.")
            + "theorem nFelder : True := trivial\n");
        Write("work/lean/Relativistisch/Lorentz.lean", "/-\nBeweis: Lorentz-Strom\nAussage: Der Strom ist kovariant.\n-/\n"
            + "theorem lorentz : 1 = 2 := by\n  sorry\n");
        Write("work/lean/Proof0123456789abcdef.lean", "theorem draft : True := trivial\n");
        Write("work/lean/.missum/audit/MissumAudit0123456789abcdef01234567.lean", "theorem audit : True := trivial\n");
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(basis)));
        Write("work/lean/.missum/receipts/receipt-1.json", JsonSerializer.Serialize(new
        {
            operation = "check", success = true, formalVerification = "KernelAccepted", axiomAudit = "passed",
            source = "lean/Basis/Fuehrungsgleichung.lean", sourceSha256 = hash, sourceFileSha256 = hash,
            proofs = new[]
            {
                new { declaration = "fuehrungsgleichung", statement = "∀ (x : ℕ), x = x", axioms = Array.Empty<string>() },
                // Compiler helper lemmas are not shown as statements of the proof.
                new { declaration = "fuehrungsgleichung._simp_1", statement = "x = x", axioms = Array.Empty<string>() },
            },
        }));
        Write("Publikation.md", "# Titel\n\n## 7. Relativistische Führung\n\n### 7.1 Strom\n\nBeleg: `work/lean/Relativistisch/Lorentz.lean`.\n"
            + "\n## Literatur und Daten\n\n| `work/lean/GeometrieFeld/ADM/AdmZwang.lean` | Zwang |\n");

        var net = LeanProofNet.Build(_root);

        Assert.Equal(1, net.Drafts);
        var root = Assert.Single(net.Nodes, node => node.Root);
        Assert.Equal("Basis/Fuehrungsgleichung", root.Id);
        Assert.Equal(LeanNetStatus.Verified, root.Status);
        Assert.Equal("Führungsgleichung", root.Title);
        Assert.Equal("∀ (x : ℕ), x = x", Assert.Single(root.Theorems).Statement);

        var adm = net.Nodes.Single(node => node.Id == "GeometrieFeld/ADM/AdmZwang");
        Assert.Equal("GeometrieFeld", adm.Branch);
        Assert.Equal("ADM", adm.Twig);
        Assert.Equal(LeanNetStatus.Unchecked, adm.Status);
        // An allowed Mathlib import is not a word the checker rejects.
        Assert.Empty(adm.Problems);
        // A link under an unnumbered section belongs to no chapter.
        var listed = Assert.Single(adm.References);
        Assert.Null(listed.Chapter);
        Assert.Equal("Literatur und Daten", listed.Section);
        Assert.Contains(net.Edges, edge => edge.From == adm.Id && edge.To == root.Id && edge.Declared && edge.Kind == "spoke");

        var lorentz = net.Nodes.Single(node => node.Id == "Relativistisch/Lorentz");
        Assert.Equal(LeanNetStatus.Open, lorentz.Status);
        Assert.Equal(7, lorentz.Chapter);
        Assert.Equal("7.1 Strom", Assert.Single(lorentz.References).Section);
        // Undeclared proofs hang on the root of the net.
        Assert.Contains(net.Edges, edge => edge.From == lorentz.Id && edge.To == root.Id && !edge.Declared);

        var gap = Assert.Single(net.Nodes, node => node.Status == LeanNetStatus.Missing);
        Assert.Equal("fehlt:FehlendesLemma", gap.Id);
        Assert.Contains(net.Edges, edge => edge.From == "GeometrieFeld/NFelder" && edge.To == gap.Id);
        Assert.Contains(net.Edges, edge => edge.From == "GeometrieFeld/NFelder" && edge.To == adm.Id && edge.Kind == "spoke");

        Assert.DoesNotContain(net.Nodes, node => node.Id.Contains("MissumAudit", StringComparison.Ordinal) || node.Id.StartsWith("Proof", StringComparison.Ordinal));
        Assert.Equal(["Kap. 5", "Kap. 7", "Kap. 9"], net.Rings.Select(ring => ring.Label));
        // Basis keeps a spoke for its further proofs; the centre itself is not on a spoke.
        Assert.Equal(3, net.Branches.Count);
        Assert.Contains("\"status\":\"verified\"", net.ToJson(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsWordsTheProofCheckerRejectsAndStaleChecks()
    {
        Write("work/lean/Basis/Kern.lean", "-- Lean 4 Beweis\ntheorem kern : True := trivial\n");
        Write("work/lean/.missum/receipts/receipt-1.json", JsonSerializer.Serialize(new
        {
            operation = "check", success = true, formalVerification = "KernelAccepted", axiomAudit = "passed",
            source = "lean/Basis/Kern.lean", sourceSha256 = new string('a', 64), sourceFileSha256 = new string('a', 64),
        }));

        var node = Assert.Single(LeanProofNet.Build(_root).Nodes);

        Assert.Equal(LeanNetStatus.Stale, node.Status);
        Assert.Contains(node.Problems, problem => problem.Contains("Lean", StringComparison.Ordinal));
        Assert.Equal("kern", Assert.Single(node.Theorems).Name);
    }

    [Fact]
    public void EveryChapterGetsItsOwnRing()
    {
        for (var chapter = 1; chapter <= 20; chapter++)
            Write($"work/lean/Ast{chapter % 3}/Satz{chapter}.lean", Header("Satz " + chapter, chapter, "", "x") + "theorem t : True := trivial\n");

        var net = LeanProofNet.Build(_root);

        // The root (chapter 1 of the first branch) sits in the centre; all other chapters keep a ring each.
        var root = Assert.Single(net.Nodes, node => node.Root);
        Assert.Equal(19, net.Rings.Count);
        Assert.All(net.Rings, ring => Assert.Equal(ring.FirstChapter, ring.LastChapter));
        Assert.Equal(net.Rings.Select(ring => ring.FirstChapter).Order(), net.Rings.Select(ring => ring.FirstChapter));
        Assert.All(net.Nodes.Where(node => !node.Root), node => Assert.Equal(node.Chapter, net.Rings[node.Ring].FirstChapter));
        Assert.DoesNotContain(net.Rings, ring => ring.FirstChapter == root.Chapter);
    }

    [Fact]
    public void AMissingOrEmptyProjectGivesAnEmptyWeb()
    {
        var missing = LeanProofNet.Build(Path.Combine(_root, "gibt-es-nicht"));
        Assert.Empty(missing.Nodes);
        Assert.Empty(missing.Rings);
        Assert.Empty(missing.Branches);

        Directory.CreateDirectory(_root);
        var before = LeanProofNet.Signature(_root);
        var empty = LeanProofNet.Build(_root);
        Assert.Empty(empty.Nodes);
        Assert.Empty(empty.Edges);
        Assert.Equal(before, LeanProofNet.Signature(_root));

        // work/lean appears only with the first proof; the signature notices it.
        Write("work/lean/Basis/Kern.lean", "theorem kern : True := trivial\n");
        Assert.NotEqual(before, LeanProofNet.Signature(_root));
    }

    [Fact]
    public void TheWebTravelsAsALightOutlineAndDetailsThatFollow()
    {
        var kern = Header("Kern", 2, "keine", "Die lange Aussage des Kerns.") + "theorem kern : True := trivial\n";
        Write("work/lean/Basis/Kern.lean", kern);
        Write("work/lean/Feld/Energie.lean", Header("Energie", 3, "Basis/Kern", "Die Energie bleibt erhalten.") + "theorem energie : True := trivial\n");
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(kern)));
        Write("work/lean/.missum/receipts/receipt-1.json", JsonSerializer.Serialize(new
        {
            operation = "check", success = true, formalVerification = "KernelAccepted", axiomAudit = "passed",
            source = "lean/Basis/Kern.lean", sourceSha256 = hash, sourceFileSha256 = hash,
            proofs = new[] { new { declaration = "kern", statement = "True und eine lange Formel", axioms = Array.Empty<string>() } },
        }));
        var steps = new List<(int Done, int Total)>();
        var payload = LeanProofNet.Build(_root, (done, total) => steps.Add((done, total))).ToPayload();
        Assert.Equal((3, 3), steps[^1]);

        // The outline draws the web but carries no statement, theorem or note.
        Assert.DoesNotContain("lange Aussage", payload.Outline, StringComparison.Ordinal);
        Assert.DoesNotContain("lange Formel", payload.Outline, StringComparison.Ordinal);
        var outline = JsonDocument.Parse(payload.Outline).RootElement;
        var nodes = outline.GetProperty("nodes").EnumerateArray().ToDictionary(node => node.GetProperty("id").GetString()!);
        Assert.Equal("verified", nodes["Basis/Kern"].GetProperty("status").GetString());
        Assert.True(nodes["Basis/Kern"].GetProperty("root").GetBoolean());
        Assert.Equal(1, nodes["Basis/Kern"].GetProperty("theoremCount").GetInt32());
        Assert.Equal(1, outline.GetProperty("edges").GetArrayLength());
        Assert.False(nodes["Basis/Kern"].TryGetProperty("statement", out _));

        // Each detail is addressed by id and revision; the revision in the outline tells the page what it already has.
        Assert.Equal(2, payload.Details.Count);
        var detail = payload.Details.Single(item => item.Id == "Basis/Kern");
        Assert.Equal(detail.Rev, nodes["Basis/Kern"].GetProperty("rev").GetString());
        var body = JsonDocument.Parse(detail.Json).RootElement;
        Assert.Equal("Basis/Kern", body.GetProperty("id").GetString());
        Assert.Equal(detail.Rev, body.GetProperty("rev").GetString());
        Assert.Equal("Die lange Aussage des Kerns.", body.GetProperty("body").GetProperty("statement").GetString());
        Assert.Equal("True und eine lange Formel", body.GetProperty("body").GetProperty("theorems")[0].GetProperty("statement").GetString());

        // Only the changed proof gets a new revision.
        Write("work/lean/Feld/Energie.lean", Header("Energie", 3, "Basis/Kern", "Die Energie bleibt immer erhalten.") + "theorem energie : True := trivial\n");
        var next = LeanProofNet.Build(_root).ToPayload();
        Assert.Equal(detail.Rev, next.Details.Single(item => item.Id == "Basis/Kern").Rev);
        Assert.NotEqual(payload.Details.Single(item => item.Id == "Feld/Energie").Rev, next.Details.Single(item => item.Id == "Feld/Energie").Rev);
    }

    [Fact]
    public void TheWebGrowsWhileItIsReadProofsFirstThenTheirChecks()
    {
        var kern = Header("Kern", 1, "keine", "Der Kern.") + "theorem kern : True := trivial\n";
        Write("work/lean/Basis/Kern.lean", kern);
        Write("work/lean/Feld/Energie.lean", Header("Energie", 2, "Basis/Kern", "Energie.") + "theorem energie : True := trivial\n");
        Write("work/lean/Feld/Impuls.lean", Header("Impuls", 3, "Feld/Energie", "Impuls.") + "theorem impuls : True := trivial\n");
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(kern)));
        for (var i = 0; i < 3; i++)
            Write($"work/lean/.missum/receipts/receipt-{i}.json", JsonSerializer.Serialize(new
            {
                operation = "check", success = true, formalVerification = "KernelAccepted", axiomAudit = "passed",
                source = "lean/Basis/Kern.lean", sourceSha256 = hash, sourceFileSha256 = hash,
                proofs = new[] { new { declaration = "kern", statement = "True", axioms = Array.Empty<string>() } },
            }));

        var seen = new List<LeanNetSnapshot>();
        var finished = LeanProofNet.Build(_root, null, seen.Add, TimeSpan.Zero);

        // Every web handed on while reading is marked as such; the last one is the finished web, unmarked.
        Assert.True(seen.Count >= 3);
        Assert.All(seen[..^1], snapshot => Assert.True(snapshot.Loading));
        Assert.Same(finished, seen[^1]);
        Assert.False(finished.Loading);
        Assert.Contains("\"loading\":true", seen[0].ToPayload().Outline, StringComparison.Ordinal);
        Assert.Contains("\"loading\":false", finished.ToPayload().Outline, StringComparison.Ordinal);
        // Proofs come first and grow in number: the web stands before any check is read, then it is coloured in.
        var counts = seen.Select(static snapshot => snapshot.Nodes.Count).ToArray();
        Assert.Equal(counts.Order(), counts);
        // A foundation that is not read yet is no gap while the web grows.
        Assert.All(seen[..^1], snapshot => Assert.DoesNotContain(snapshot.Nodes, static node => node.Status == LeanNetStatus.Missing));
        var structure = seen.First(snapshot => snapshot.Nodes.Count == 3);
        Assert.Equal(LeanNetStatus.Unchecked, structure.Nodes.Single(node => node.Id == "Basis/Kern").Status);
        Assert.Equal(LeanNetStatus.Verified, finished.Nodes.Single(node => node.Id == "Basis/Kern").Status);
        Assert.Equal(finished.Edges.Count, structure.Edges.Count);
        // Without a receiver the web is built in one piece, as before.
        var whole = LeanProofNet.Build(_root);
        Assert.False(whole.Loading);
        Assert.Equal(finished.Nodes.Select(static node => (node.Id, node.Status, node.Ring)), whole.Nodes.Select(static node => (node.Id, node.Status, node.Ring)));
        Assert.Equal(finished.Edges, whole.Edges);
    }

    [Fact]
    public void RepeatedBuildsReuseWhatWasReadButSeeEveryChange()
    {
        var kern = "theorem kern : True := trivial\n";
        var file = Write("work/lean/Basis/Kern.lean", kern);
        Write("Publikation.md", "# Titel\n\n## 4. Kern\n\nBeleg: `work/lean/Basis/Kern.lean`.\n");
        var first = Assert.Single(LeanProofNet.Build(_root).Nodes);
        Assert.Equal(LeanNetStatus.Unchecked, first.Status);
        Assert.Equal(4, first.Chapter);

        // A build must not change what the next one starts from: same file, same result.
        var again = Assert.Single(LeanProofNet.Build(_root).Nodes);
        Assert.Equal(first.Chapter, again.Chapter);
        Assert.Equal(first.Theorems.Select(theorem => theorem.Name), again.Theorems.Select(theorem => theorem.Name));
        Assert.Single(again.References);

        // A receipt that appears later is applied to the proof that was read before.
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(kern)));
        var receipt = Write("work/lean/.missum/receipts/receipt-1.json", JsonSerializer.Serialize(new
        {
            operation = "check", success = true, formalVerification = "KernelAccepted", axiomAudit = "passed",
            source = "lean/Basis/Kern.lean", sourceSha256 = hash, sourceFileSha256 = hash,
        }));
        Assert.Equal(LeanNetStatus.Verified, Assert.Single(LeanProofNet.Build(_root).Nodes).Status);

        // The publication moving the proof to another chapter shows without the file changing.
        Write("Publikation.md", "# Titel\n\n## 6. Kern\n\nBeleg: `work/lean/Basis/Kern.lean`.\n");
        Assert.Equal(6, Assert.Single(LeanProofNet.Build(_root).Nodes).Chapter);

        // A changed file is read again; a removed receipt no longer counts.
        File.WriteAllText(file, "theorem kern : True := by\n  sorry\n", new UTF8Encoding(false));
        Assert.Equal(LeanNetStatus.Open, Assert.Single(LeanProofNet.Build(_root).Nodes).Status);
        File.WriteAllText(file, kern, new UTF8Encoding(false));
        File.Delete(receipt);
        Assert.Equal(LeanNetStatus.Unchecked, Assert.Single(LeanProofNet.Build(_root).Nodes).Status);
    }

    [Fact]
    public void ANewProjectGrowsStepByStepAroundItsFoundation()
    {
        // 1. One proof without a header block: it is the centre, nothing else yet.
        Write("work/lean/Basis/Kern.lean", "theorem kern : True := trivial\n");
        var net = LeanProofNet.Build(_root);
        Assert.True(Assert.Single(net.Nodes).Root);
        Assert.Empty(net.Rings);
        Assert.Empty(net.Branches);
        Assert.Empty(net.Edges);

        // 2. A first branch with a chapter and a declared foundation.
        Write("work/lean/Relativistisch/Strom.lean", Header("Strom", 3, "Basis/Kern", "Der Strom ist erhalten.") + "theorem strom : True := trivial\n");
        net = LeanProofNet.Build(_root);
        Assert.Equal(["Kap. 3"], net.Rings.Select(ring => ring.Label));
        Assert.Equal("Relativistisch", Assert.Single(net.Branches).Id);
        Assert.Contains(net.Edges, edge => edge.From == "Relativistisch/Strom" && edge.To == "Basis/Kern" && edge.Declared && edge.Kind == "spoke");

        // 3. A proof without chapter and foundation: an extra outer ring, hung on the centre.
        Write("work/lean/Feld/Energie.lean", "theorem energie : True := trivial\n");
        net = LeanProofNet.Build(_root);
        Assert.Equal(["Kap. 3", "ohne Kapitel"], net.Rings.Select(ring => ring.Label));
        var energie = net.Nodes.Single(node => node.Id == "Feld/Energie");
        Assert.Equal(1, energie.Ring);
        Assert.Contains(net.Edges, edge => edge.From == energie.Id && edge.To == "Basis/Kern" && !edge.Declared);

        // 4. A foundation that does not exist yet shows up as a gap.
        Write("work/lean/Feld/Kopplung.lean", Header("Kopplung", 4, "Feld/Energie; Feld/Eichung", "x") + "theorem kopplung : True := trivial\n");
        net = LeanProofNet.Build(_root);
        Assert.Equal("fehlt:Feld/Eichung", Assert.Single(net.Nodes, node => node.Status == LeanNetStatus.Missing).Id);
        Assert.Equal(["Kap. 3", "Kap. 4", "ohne Kapitel"], net.Rings.Select(ring => ring.Label));

        // 5. The gap is filled and the publication gives the chapter-less proof its chapter.
        Write("work/lean/Feld/Eichung.lean", Header("Eichung", 4, "Basis/Kern", "x") + "theorem eichung : True := trivial\n");
        Write("Publikation.md", "# Titel\n\n## 5. Energie\n\nBeleg: `work/lean/Feld/Energie.lean`.\n");
        net = LeanProofNet.Build(_root);
        Assert.DoesNotContain(net.Nodes, node => node.Status == LeanNetStatus.Missing);
        Assert.Equal(["Kap. 3", "Kap. 4", "Kap. 5"], net.Rings.Select(ring => ring.Label));
        Assert.Equal(5, net.Nodes.Single(node => node.Id == "Feld/Energie").Chapter);
        Assert.Equal("Basis/Kern", Assert.Single(net.Nodes, node => node.Root).Id);
        Assert.Equal(2, net.Branches.Count);
    }

    [Fact]
    public void WithoutABasisBranchTheEarliestProofIsTheCentre()
    {
        Write("work/lean/Feld/Spaet.lean", Header("Spät", 8, "", "x") + "theorem spaet : True := trivial\n");
        Write("work/lean/Feld/Frueh.lean", Header("Früh", 2, "", "x") + "theorem frueh : True := trivial\n");
        Write("work/lean/Lose.lean", "theorem lose : True := trivial\n");

        var net = LeanProofNet.Build(_root);

        Assert.Equal("Feld/Frueh", Assert.Single(net.Nodes, node => node.Root).Id);
        Assert.Equal(LeanProofNet.UnassignedBranch, net.Nodes.Single(node => node.Id == "Lose").Branch);
        Assert.All(net.Nodes.Where(node => !node.Root), node => Assert.InRange(node.Ring, 0, net.Rings.Count - 1));
    }

    [Theory]
    [InlineData(0x4F, 0x9C, 0xF0, true)]   // blue accent stays
    [InlineData(0x8E, 0x63, 0xF0, true)]   // violet accent stays
    [InlineData(0x9A, 0x9A, 0x9A, false)]  // grey would look unchecked
    [InlineData(0xF0, 0x8A, 0x24, false)]  // orange would look open
    [InlineData(0xE0, 0x3A, 0x5E, false)]  // red would look failed
    [InlineData(0x1A, 0x22, 0x40, false)]  // too dark on the dark background
    public void VerifiedUsesTheAccentOnlyWhenItStaysDistinguishable(byte red, byte green, byte blue, bool accentKept)
    {
        var colors = LeanNetColors.Choose(red, green, blue, 0x10, 0x14, 0x1C, dark: true);

        Assert.Equal(accentKept, colors.Verified == $"#{red:X2}{green:X2}{blue:X2}");
        Assert.Equal(3, new[] { colors.Verified, colors.Open, colors.Failed }.Distinct().Count());
    }

    [Fact]
    public void LightBackgroundsGetDarkerWarningColors()
    {
        var dark = LeanNetColors.Choose(0x4F, 0x9C, 0xF0, 0x10, 0x14, 0x1C, dark: true);
        var light = LeanNetColors.Choose(0x4F, 0x9C, 0xF0, 0xF6, 0xF7, 0xF9, dark: false);

        Assert.NotEqual(dark.Open, light.Open);
        Assert.NotEqual(dark.Failed, light.Failed);
    }

    [Fact]
    public void SignatureChangesWhenAProofChanges()
    {
        var file = Write("work/lean/Basis/Kern.lean", "theorem kern : True := trivial\n");
        var before = LeanProofNet.Signature(_root);
        File.AppendAllText(file, "theorem zwei : True := trivial\n");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
        Assert.NotEqual(before, LeanProofNet.Signature(_root));
    }
}
