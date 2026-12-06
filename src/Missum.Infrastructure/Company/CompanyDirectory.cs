using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Core.Company;

namespace Missum.Infrastructure.Company;

public sealed record CompanyDescriptor(string Id, string Name, string Headquarters, DateTimeOffset CreatedAt);

/// <summary>
/// Locates company records under %LOCALAPPDATA%\Missum\Companies\&lt;id&gt;\. Each folder holds firma.json (a small
/// descriptor read without opening the database), firmenakte.db, belege\ and backups\. A company is bound to
/// its headquarters folder, which is the workspace of the mode's project.
/// </summary>
public sealed class CompanyDirectory
{
    private static readonly JsonSerializerOptions DescriptorOptions = new() { WriteIndented = true };
    private readonly TimeProvider _time;

    public CompanyDirectory(string root, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
        _time = time ?? TimeProvider.System;
    }

    public string Root { get; }

    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Missum", "Companies");

    public IReadOnlyList<CompanyDescriptor> List()
    {
        if (!Directory.Exists(Root)) return [];
        var list = new List<CompanyDescriptor>();
        foreach (var folder in Directory.GetDirectories(Root))
        {
            if (ReadDescriptor(folder) is { } descriptor) list.Add(descriptor);
        }
        return list.OrderBy(static item => item.CreatedAt).ToList();
    }

    public CompanyDescriptor? FindByHeadquarters(string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath)) return null;
        var normalized = Normalize(workspacePath);
        return List().FirstOrDefault(item => string.Equals(Normalize(item.Headquarters), normalized, StringComparison.OrdinalIgnoreCase));
    }

    public Task<SqliteCompanyLedger> OpenAsync(string companyId, CancellationToken cancellationToken = default) =>
        SqliteCompanyLedger.OpenAsync(companyId, FolderFor(companyId), _time, cancellationToken);

    /// <summary>Creates the record folder and descriptor for a new company; returns the open ledger.</summary>
    public async Task<SqliteCompanyLedger> CreateAsync(string name, string headquarters, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(headquarters);
        if (FindByHeadquarters(headquarters) is { } existing)
            throw new CompanyValidationException($"Für {headquarters} gibt es bereits die Firma {existing.Name}.");
        var baseId = Slug(name);
        var id = baseId;
        for (var suffix = 2; Directory.Exists(FolderFor(id)); suffix++) id = baseId + "-" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var folder = FolderFor(id);
        Directory.CreateDirectory(folder);
        var descriptor = new CompanyDescriptor(id, name.Trim(), Normalize(headquarters), _time.GetUtcNow());
        await File.WriteAllTextAsync(Path.Combine(folder, "firma.json"), JsonSerializer.Serialize(descriptor, DescriptorOptions), cancellationToken).ConfigureAwait(false);
        return await SqliteCompanyLedger.OpenAsync(id, folder, _time, cancellationToken).ConfigureAwait(false);
    }

    public string FolderFor(string companyId)
    {
        var slug = Slug(companyId);
        if (!string.Equals(slug, companyId, StringComparison.Ordinal)) throw new ArgumentException("Ungültige Firmen-ID.", nameof(companyId));
        return Path.Combine(Root, slug);
    }

    public static string Slug(string value)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var raw in value.Trim().ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD))
        {
            var c = raw switch { 'ß' => 's', _ => raw };
            if (char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') builder.Append(c);
            else if (builder.Length > 0 && builder[^1] != '-') builder.Append('-');
        }
        var slug = builder.ToString().Trim('-');
        return slug.Length == 0 ? "firma" : slug.Length > 48 ? slug[..48].Trim('-') : slug;
    }

    public static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>The descriptor (firma.json) in a record folder, or null.</summary>
    public static CompanyDescriptor? ReadDescriptor(string folder)
    {
        var file = Path.Combine(folder, "firma.json");
        if (!File.Exists(file)) return null;
        try
        {
            return JsonSerializer.Deserialize<CompanyDescriptor>(File.ReadAllText(file));
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Founding data of a new company. Everything company-specific comes from the owner's founding form; the
    /// defaults are deliberately neutral (no website, no licence, approval before publication).
    /// </summary>
    /// <summary>
    /// The founding record from the owner's choices. Neutral defaults; the company works in projects the owner
    /// approves in the settings and creates new ones in its company repository (one folder per mode).
    /// </summary>
    public static JsonObject FoundingData(string name, string purpose,
        string? author = null, string? legalStatus = null, string? contentLicense = null, string? codeLicense = null, int autonomy = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var data = new JsonObject
        {
            ["zweck"] = purpose,
            ["rechtsstatus"] = string.IsNullOrWhiteSpace(legalStatus) ? "Lokales Projekt ohne Rechtsträger" : legalStatus.Trim(),
            ["autor"] = string.IsNullOrWhiteSpace(author) ? name.Trim() + " AI" : author.Trim(),
            ["autonomiestufe"] = Math.Clamp(autonomy, 0, 2),
            ["totmann_tage"] = 30,
            ["max_eigene_vorhaben"] = 2,
            ["max_module_je_ansicht"] = 12,
            ["veroeffentlichungen_je_woche"] = 20,
        };
        if (!string.IsNullOrWhiteSpace(contentLicense)) data["lizenz_inhalte"] = contentLicense.Trim();
        if (!string.IsNullOrWhiteSpace(codeLicense)) data["lizenz_code"] = codeLicense.Trim();
        return data;
    }
}
