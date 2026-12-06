using System.Globalization;
using System.Text.Json.Nodes;
using Missum.Core.Company;
using Missum.Infrastructure.Company;

namespace Missum.App.Services.Company;

/// <summary>
/// Shared logic for cockpit modules: which query fills a module, and the daily check whether it still shows
/// anything. The check writes only on a change (empty since / shows data again), so viewing or routine upkeep
/// never floods the journal; the briefing then names modules that have been empty for a while.
/// </summary>
public static class CompanyModules
{
    public const int StaleDays = 14;

    /// <summary>The query behind a module, or null for modules without data (text, herkunft, aktionen) or without a source.</summary>
    public static async Task<CompanyQuery?> QueryAsync(ICompanyLedger ledger, CompanyObject module, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(module);
        var type = module.Text("typ") ?? "text";
        if (type is "text" or "herkunft" or "aktionen") return null;
        if (module.Data["datenquelle"] is JsonObject source) return CompanyQuery.Parse(source);
        if (module.Text("kennzahl") is { } metricId && await ledger.GetAsync(metricId, cancellationToken).ConfigureAwait(false) is { } metric
            && metric.Data["abfrage"] is JsonObject metricQuery)
        {
            return type == "diagramm"
                ? CompanyQuery.Parse(new JsonObject { ["quelle"] = CompanyQuery.MetricHistorySource, ["kennzahl"] = metricId, ["tage"] = 30 })
                : CompanyQuery.Parse(metricQuery);
        }
        return null;
    }

    /// <summary>Records for every module with a query whether it shows data. Invalid queries become findings.</summary>
    public static async Task CheckAsync(SqliteCompanyLedger ledger, DateOnly today, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var host = CompanyActor.Host("Cockpitpflege");
        foreach (var module in await ledger.ListAsync(CompanyKinds.Modul, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            bool? hasData;
            try
            {
                var query = await QueryAsync(ledger, module, cancellationToken).ConfigureAwait(false);
                if (query is null)
                {
                    hasData = module.Text("typ") is "text" or "herkunft" or "aktionen" ? null : false;
                }
                else
                {
                    var result = await ledger.QueryAsync(query, cancellationToken).ConfigureAwait(false);
                    var type = module.Text("typ");
                    hasData = result.Rows.Count > 0 && (result.Value is null || result.Value != 0 || type is "kennzahl" or "fortschritt");
                }
            }
            catch (CompanyValidationException exception)
            {
                await CompanySitePipeline.RecordFindingAsync(ledger, module.Id, "modul", $"Modul {module.Id} „{module.Title}“ ist nicht darstellbar: {exception.Message}", cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (hasData is null) continue;
            var emptySince = module.Text("leer_seit");
            if (hasData == false && emptySince is null)
            {
                await ledger.UpdateAsync(new CompanyUpdateRequest(module.Id, Data: new JsonObject { ["leer_seit"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
                    Rationale: "Das Modul zeigt keine Daten mehr"), host, cancellationToken).ConfigureAwait(false);
            }
            else if (hasData == true && emptySince is not null)
            {
                await ledger.UpdateAsync(new CompanyUpdateRequest(module.Id, Data: new JsonObject { ["leer_seit"] = null },
                    Rationale: "Das Modul zeigt wieder Daten"), host, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Days a module has shown nothing, or null if it shows data.</summary>
    public static int? EmptyDays(CompanyObject module, DateOnly today) =>
        module.Text("leer_seit") is { } since && DateOnly.TryParseExact(since, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? today.DayNumber - day.DayNumber
            : null;
}
