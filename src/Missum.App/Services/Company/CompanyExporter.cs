using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Core.Company;
using Missum.Infrastructure.Company;

namespace Missum.App.Services.Company;

/// <summary>
/// Exports the company record next to it (folder „export“ in the record folder): the journal as daily JSONL files
/// (hash chain verifiable without SQLite), a generated handbook and reports, plus the current chain head. The
/// exports are readable, but never the source of truth; Missum writes nothing into the company's projects.
/// </summary>
public static class CompanyExporter
{
    private const string Generated = "<!-- Generiert von Missum aus der Firmenakte. Nicht von Hand bearbeiten. -->\n";

    public static string ExportFolder(SqliteCompanyLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        return Path.Combine(ledger.DirectoryPath, "export");
    }

    public static async Task ExportAsync(SqliteCompanyLedger ledger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var root = ExportFolder(ledger);
        Directory.CreateDirectory(root);
        var exportedSeq = long.TryParse(await ledger.ReadMetaAsync("_export_seq", cancellationToken).ConfigureAwait(false), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq) ? seq : 0;
        var entries = await ledger.JournalAsync(exportedSeq, 100_000, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (entries.Count == 0 && exportedSeq > 0) return;
        // Daily files by local date, like the daily protocols.
        foreach (var group in entries.GroupBy(static entry => entry.At.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
        {
            var folder = Path.Combine(root, "journal", group.Key[..4], group.Key[5..7]);
            Directory.CreateDirectory(folder);
            var lines = new StringBuilder();
            foreach (var entry in group) lines.Append(JournalLine(entry)).Append('\n');
            await File.AppendAllTextAsync(Path.Combine(folder, group.Key + ".jsonl"), lines.ToString(), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        }
        // The cursor moves right after the append, so a failure below never writes the same lines twice.
        if (entries.Count > 0)
            await ledger.WriteMetaAsync("_export_seq", entries[^1].Seq.ToString(CultureInfo.InvariantCulture), CompanyActor.Host("Export"), cancellationToken).ConfigureAwait(false);
        await WriteHandbookAsync(ledger, Path.Combine(root, "handbuch"), cancellationToken).ConfigureAwait(false);
        await WriteReportsAsync(ledger, Path.Combine(root, "berichte"), cancellationToken).ConfigureAwait(false);
        var chain = await ledger.VerifyChainAsync(cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(root, "kettenkopf.txt"),
            (chain.Intact ? chain.Head : "unterbrochen") + "\n" + chain.Entries.ToString(CultureInfo.InvariantCulture) + " Einträge\n", new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
    }

    internal static string JournalLine(CompanyJournalEntry entry)
    {
        var json = new JsonObject
        {
            ["seq"] = entry.Seq, ["at"] = entry.At.ToString("O", CultureInfo.InvariantCulture), ["actor_class"] = entry.ActorClass.ToString().ToLowerInvariant(),
            ["actor_role"] = entry.ActorRole, ["run_id"] = entry.RunId, ["session_id"] = entry.SessionId, ["model"] = entry.Model,
            ["object_id"] = entry.ObjectId, ["kind"] = entry.Kind, ["operation"] = entry.Operation,
            ["before"] = entry.BeforeJson is null ? null : JsonNode.Parse(entry.BeforeJson),
            ["after"] = entry.AfterJson is null ? null : JsonNode.Parse(entry.AfterJson),
            ["rationale"] = entry.Rationale, ["evidence"] = new JsonArray([.. entry.Evidence.Select(static item => (JsonNode)JsonValue.Create(item))]),
            ["idempotency_key"] = entry.IdempotencyKey, ["prev_hash"] = entry.PrevHash, ["hash"] = entry.Hash,
        };
        return CompanyHashing.Canonical(json);
    }

    private static async Task WriteHandbookAsync(SqliteCompanyLedger ledger, string folder, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var firm = await ledger.GetAsync("FIRMA", cancellationToken).ConfigureAwait(false);
        var text = new StringBuilder(Generated);
        text.Append("# ").Append(firm?.Title).Append("\n\n");
        Field(text, "Zweck", firm?.Text("zweck"));
        Field(text, "Mission", firm?.Text("mission"));
        Field(text, "Vision", firm?.Text("vision"));
        Field(text, "Rechtsstatus", firm?.Text("rechtsstatus"));
        Field(text, "Autor", firm?.Text("autor"));
        Field(text, "Lizenz", firm?.Text("lizenz_inhalte") + " (Inhalte), " + firm?.Text("lizenz_code") + " (Code)");
        await Kind(text, ledger, "Sparten", CompanyKinds.Sparte, static item => item.Text("zweck"), cancellationToken).ConfigureAwait(false);
        await Kind(text, ledger, "Rollen", CompanyKinds.Rolle, static item => item.Text("mandat"), cancellationToken).ConfigureAwait(false);
        await Kind(text, ledger, "Bereiche", CompanyKinds.Bereich, static item => $"{item.Text("pfad")} · {item.Text("modus")} · {item.Text("rechte")}", cancellationToken).ConfigureAwait(false);
        await Kind(text, ledger, "Ziele", CompanyKinds.Ziel, static item => item.Text("beschreibung"), cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(folder, "organisation.md"), text.ToString(), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

        await WriteListAsync(ledger, Path.Combine(folder, "entscheidungen.md"), "Entscheidungen", CompanyKinds.Entscheidung, static item =>
            $"**Kontext:** {item.Text("kontext")}\n\n**Optionen:** {string.Join("; ", item.List("optionen"))}\n\n**Wahl:** {item.Text("wahl")}\n\n**Begründung:** {item.Text("begruendung")}"
            + (item.Number("prognose_p") is { } p ? $"\n\n**Prognose:** {p.ToString("0.00", CultureInfo.InvariantCulture)} – {item.Text("prognose_kriterium")}" : string.Empty), cancellationToken).ConfigureAwait(false);
        await WriteListAsync(ledger, Path.Combine(folder, "vorhaben.md"), "Vorhaben", CompanyKinds.Vorhaben, static item =>
            $"**Ziel:** {item.Text("ziel")}\n\n**Erfolgskriterium:** {item.Text("erfolgskriterium")} (prüft: {item.Text("pruefer")})\n\n**Abbruch:** {item.Text("abbruchkriterium")}", cancellationToken).ConfigureAwait(false);
        await WriteListAsync(ledger, Path.Combine(folder, "wissen.md"), "Wissen", CompanyKinds.Erkenntnis, static item =>
            $"*{item.Text("unterart")}* · {item.Text("aussage")}" + (item.List("belege").Count > 0 ? $" (Belege: {string.Join(", ", item.List("belege"))})" : string.Empty), cancellationToken).ConfigureAwait(false);
        await WriteListAsync(ledger, Path.Combine(folder, "richtlinien.md"), "Richtlinien", CompanyKinds.Richtlinie, static item => item.Text("text"), cancellationToken).ConfigureAwait(false);
        await WriteListAsync(ledger, Path.Combine(folder, "inhalte.md"), "Inhalte der Webseite", CompanyKinds.Inhalt, static item =>
            $"{item.Text("art")} · {item.Text("realitaet")} · {item.Text("slug")}" + (item.Text("commit") is { } commit ? $" · Commit {commit[..Math.Min(7, commit.Length)]}" : string.Empty), cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteReportsAsync(SqliteCompanyLedger ledger, string folder, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        foreach (var report in await ledger.ListAsync(CompanyKinds.Bericht, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            var name = CompanyDirectory.Slug(report.Title) + ".md";
            var path = Path.Combine(folder, name);
            if (File.Exists(path)) continue;
            await File.WriteAllTextAsync(path, Generated + "# " + report.Title + "\n\n" + report.Text("text") + "\n", new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<string?> DailyProtocolAsync(SqliteCompanyLedger ledger, DateOnly day, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var entries = await EntriesAsync(ledger, day, day, cancellationToken).ConfigureAwait(false);
        if (entries.Count == 0) return null;
        return Summary(entries, "Tagesprotokoll " + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    public static async Task<string> WeekSummaryAsync(SqliteCompanyLedger ledger, DateOnly day, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var entries = await EntriesAsync(ledger, day.AddDays(-7), day.AddDays(-1), cancellationToken).ConfigureAwait(false);
        return Summary(entries, "Vergangene Woche");
    }

    private static async Task<List<CompanyJournalEntry>> EntriesAsync(SqliteCompanyLedger ledger, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var all = await ledger.JournalAsync(0, 200_000, cancellationToken: cancellationToken).ConfigureAwait(false);
        return all.Where(entry => DateOnly.FromDateTime(entry.At.LocalDateTime) is var date && date >= from && date <= to).ToList();
    }

    private static string Summary(List<CompanyJournalEntry> entries, string title)
    {
        var text = new StringBuilder("# ").Append(title).Append("\n\n");
        text.Append("- Einträge: ").Append(entries.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var group in entries.GroupBy(static entry => entry.ActorClass))
            text.Append("- ").Append(group.Key switch { CompanyActorClass.Owner => "Inhaber", CompanyActorClass.Model => "Modell", _ => "Host" }).Append(": ").Append(group.Count().ToString(CultureInfo.InvariantCulture)).Append('\n');
        var notable = entries.Where(static entry => entry.ActorClass != CompanyActorClass.Host || entry.Operation.StartsWith("status:", StringComparison.Ordinal))
            .Where(static entry => entry.Kind is not (CompanyKinds.Schritt or CompanyKinds.Lauf or CompanyKinds.Beleg or CompanyKinds.Quelle)).TakeLast(60);
        text.Append("\n## Wichtige Vorgänge\n");
        foreach (var entry in notable)
        {
            var titleText = entry.AfterJson is { } after && JsonNode.Parse(after) is JsonObject snapshot ? snapshot["titel"]?.ToString() : null;
            text.Append("- ").Append(entry.At.ToLocalTime().ToString("dd.MM. HH:mm", CultureInfo.InvariantCulture)).Append(' ').Append(entry.ObjectId).Append(' ')
                .Append(entry.Operation).Append(titleText is null ? string.Empty : " – " + titleText).Append('\n');
        }
        return text.ToString();
    }

    private static async Task Kind(StringBuilder text, SqliteCompanyLedger ledger, string title, string kind, Func<CompanyObject, string?> describe, CancellationToken cancellationToken)
    {
        var items = await ledger.ListAsync(kind, cancellationToken: cancellationToken).ConfigureAwait(false);
        text.Append("\n## ").Append(title).Append("\n\n");
        if (items.Count == 0) { text.Append("- keine\n"); return; }
        foreach (var item in items) text.Append("- **").Append(item.Id).Append(' ').Append(item.Title).Append("** [").Append(item.Status).Append("] ").Append(describe(item)).Append('\n');
    }

    private static async Task WriteListAsync(SqliteCompanyLedger ledger, string path, string title, string kind, Func<CompanyObject, string?> describe, CancellationToken cancellationToken)
    {
        var text = new StringBuilder(Generated).Append("# ").Append(title).Append("\n\n");
        var items = await ledger.ListAsync(kind, includeArchived: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (items.Count == 0) text.Append("Noch keine Einträge.\n");
        foreach (var item in items)
        {
            text.Append("## ").Append(item.Id).Append(' ').Append(item.Title).Append("\n\n");
            text.Append("Status: ").Append(item.Status).Append(item.Archived ? " (archiviert)" : string.Empty).Append(" · angelegt ").Append(item.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("\n\n");
            text.Append(describe(item)).Append("\n\n");
        }
        await File.WriteAllTextAsync(path, text.ToString(), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
    }

    private static void Field(StringBuilder text, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) text.Append("**").Append(label).Append(":** ").Append(value).Append("\n\n");
    }

    internal static JsonSerializerOptions Options { get; } = new() { WriteIndented = false };
}
