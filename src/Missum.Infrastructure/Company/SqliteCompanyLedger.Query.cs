using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Missum.Core.Company;

namespace Missum.Infrastructure.Company;

public sealed partial class SqliteCompanyLedger
{
    public async Task<IReadOnlyList<CompanyObject>> SearchAsync(string text, string? kind = null, int limit = 10, CancellationToken cancellationToken = default)
    {
        var spec = kind is null ? null : CompanyKinds.Require(kind);
        var tokens = (text ?? string.Empty).Split([' ', '\t', '\n', ',', ';', '.', ':', '"', '\'', '(', ')', '-', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Select(static token => token.Trim()).Where(static token => token.Length > 1).Take(8).ToArray();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (tokens.Length == 0)
            {
                using var recent = _connection.CreateCommand();
                recent.CommandText = $"SELECT {ObjectColumns} FROM objects WHERE archived=0 AND (@k IS NULL OR kind=@k) ORDER BY updated_seq DESC LIMIT @l;";
                recent.Parameters.AddWithValue("@k", (object?)spec?.Kind ?? DBNull.Value);
                recent.Parameters.AddWithValue("@l", Math.Clamp(limit, 1, 50));
                return ReadObjects(recent);
            }
            var match = string.Join(" OR ", tokens.Select(static token => "\"" + token.Replace("\"", string.Empty, StringComparison.Ordinal) + "\"*"));
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT o.id,o.kind,o.status,o.title,o.data,o.created_seq,o.updated_seq,o.created_at,o.updated_at,o.created_by,o.archived
                FROM objects_fts f JOIN objects o ON o.id=f.id
                WHERE objects_fts MATCH @m AND (@k IS NULL OR o.kind=@k)
                ORDER BY bm25(objects_fts, 0, 0, 4.0, 1.0) LIMIT @l;
                """;
            command.Parameters.AddWithValue("@m", match);
            command.Parameters.AddWithValue("@k", (object?)spec?.Kind ?? DBNull.Value);
            command.Parameters.AddWithValue("@l", Math.Clamp(limit, 1, 50));
            var found = ReadObjects(command);
            if (found.Count > 0) return found;
            // Exact IDs (e.g. "AUF-0012") are not tokens the full-text index matches reliably.
            using var byId = _connection.CreateCommand();
            byId.CommandText = $"SELECT {ObjectColumns} FROM objects WHERE id=@id;";
            byId.Parameters.AddWithValue("@id", (text ?? string.Empty).Trim().ToUpperInvariant());
            return ReadObjects(byId);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CompanyQueryResult> QueryAsync(CompanyQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return query.Source switch
            {
                CompanyQuery.MetricHistorySource => MetricResult(query),
                CompanyQuery.JournalSource => RunQuery(query, null),
                _ => RunQuery(query, CompanyKinds.Require(query.Source)),
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private CompanyQueryResult MetricResult(CompanyQuery query)
    {
        var history = MetricHistory(query.MetricId!, query.Days);
        var rows = history.Select(static item => new JsonObject
        {
            ["tag"] = item.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["wert"] = item.Value,
        }).ToList();
        return new CompanyQueryResult(["tag", "wert"], rows, history.Count == 0 ? null : history[^1].Value);
    }

    private CompanyQueryResult RunQuery(CompanyQuery query, CompanyKindSpec? spec)
    {
        var journal = spec is null;
        using var command = _connection.CreateCommand();
        var where = new StringBuilder(journal ? "1=1" : "kind=@kind");
        if (!journal)
        {
            command.Parameters.AddWithValue("@kind", spec!.Kind);
            if (!query.IncludeArchived) where.Append(" AND archived=0");
        }
        var index = 0;
        foreach (var filter in query.Filters)
        {
            var expression = Expression(filter.Field, spec);
            var type = spec is null ? (filter.Field == "seq" ? CompanyFieldType.WholeNumber : (CompanyFieldType?)null) : spec.Field(filter.Field)?.Type;
            var parameter = "@f" + index.ToString(CultureInfo.InvariantCulture);
            index++;
            switch (filter.Op)
            {
                case "ist":
                    where.Append(" AND ").Append(expression).Append('=').Append(parameter);
                    command.Parameters.AddWithValue(parameter, Parameter(filter.Value, type));
                    break;
                case "nicht":
                    where.Append(" AND (").Append(expression).Append(" IS NULL OR ").Append(expression).Append("<>").Append(parameter).Append(')');
                    command.Parameters.AddWithValue(parameter, Parameter(filter.Value, type));
                    break;
                case "enthaelt":
                    where.Append(" AND instr(lower(coalesce(CAST(").Append(expression).Append(" AS TEXT),'')),lower(").Append(parameter).Append("))>0");
                    command.Parameters.AddWithValue(parameter, Parameter(filter.Value)?.ToString() ?? string.Empty);
                    break;
                case "groesser":
                    where.Append(" AND ").Append(expression).Append('>').Append(parameter);
                    command.Parameters.AddWithValue(parameter, Parameter(filter.Value, type));
                    break;
                case "kleiner":
                    where.Append(" AND ").Append(expression).Append('<').Append(parameter);
                    command.Parameters.AddWithValue(parameter, Parameter(filter.Value, type));
                    break;
                case "in":
                    var names = new List<string>();
                    var position = 0;
                    foreach (var item in (JsonArray)filter.Value!)
                    {
                        var name = parameter + "_" + position.ToString(CultureInfo.InvariantCulture);
                        position++;
                        names.Add(name);
                        command.Parameters.AddWithValue(name, Parameter(item, type));
                    }
                    where.Append(" AND ").Append(expression).Append(names.Count == 0 ? " IN (NULL)" : " IN (" + string.Join(',', names) + ")");
                    break;
                case "leer":
                    where.Append(" AND (").Append(expression).Append(" IS NULL OR CAST(").Append(expression).Append(" AS TEXT) IN ('','[]'))");
                    break;
                case "nicht_leer":
                    where.Append(" AND ").Append(expression).Append(" IS NOT NULL AND CAST(").Append(expression).Append(" AS TEXT) NOT IN ('','[]')");
                    break;
                case "letzte_tage":
                    CompanyValidation.TryGetNumber(filter.Value, out var dayCount);
                    var days = (int)dayCount;
                    where.Append(" AND ").Append(expression).Append(">=").Append(parameter);
                    command.Parameters.AddWithValue(parameter, Stamp(_time.GetUtcNow().AddDays(-days))[..10]);
                    break;
            }
        }
        var table = journal ? "journal" : "objects";
        if (query.Group is not null)
        {
            var group = Expression(query.Group, spec);
            var measure = Aggregate(query, spec);
            var order = query.Sort switch
            {
                null => "wert DESC",
                "wert" => "wert" + (query.Descending ? " DESC" : " ASC"),
                _ => "gruppe" + (query.Descending ? " DESC" : " ASC"),
            };
            command.CommandText = $"SELECT {group} AS gruppe, {measure} AS wert FROM {table} WHERE {where} GROUP BY {group} ORDER BY {order} LIMIT @limit;";
            command.Parameters.AddWithValue("@limit", query.Limit);
            using var reader = command.ExecuteReader();
            var rows = new List<JsonObject>();
            while (reader.Read())
            {
                rows.Add(new JsonObject
                {
                    ["gruppe"] = reader.IsDBNull(0) ? "(leer)" : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture),
                    ["wert"] = reader.IsDBNull(1) ? 0 : reader.GetDouble(1),
                });
            }
            return new CompanyQueryResult(["gruppe", "wert"], rows, null);
        }
        if (query.IsAggregate)
        {
            command.CommandText = $"SELECT {Aggregate(query, spec)} FROM {table} WHERE {where};";
            var value = command.ExecuteScalar();
            var number = value is null or DBNull ? 0 : Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return new CompanyQueryResult(["wert"], [new JsonObject { ["wert"] = number }], number);
        }
        var sort = query.Sort is null ? (journal ? "seq DESC" : "updated_seq DESC") : Expression(query.Sort, spec) + (query.Descending ? " DESC" : " ASC");
        command.Parameters.AddWithValue("@limit", query.Limit);
        if (journal)
        {
            command.CommandText = $"SELECT seq,at,actor_class,actor_role,object_id,kind,operation,rationale FROM journal WHERE {where} ORDER BY {sort} LIMIT @limit;";
            using var reader = command.ExecuteReader();
            var rows = new List<JsonObject>();
            while (reader.Read())
            {
                rows.Add(new JsonObject
                {
                    ["seq"] = reader.GetInt64(0), ["zeit"] = reader.GetString(1), ["akteur"] = reader.GetString(2),
                    ["rolle"] = reader.IsDBNull(3) ? null : reader.GetString(3), ["objekt"] = reader.IsDBNull(4) ? null : reader.GetString(4),
                    ["objektart"] = reader.IsDBNull(5) ? null : reader.GetString(5), ["operation"] = reader.GetString(6),
                    ["begruendung"] = reader.IsDBNull(7) ? null : reader.GetString(7),
                });
            }
            return new CompanyQueryResult(CompanyQuery.JournalFields, rows, null);
        }
        command.CommandText = $"SELECT {ObjectColumns} FROM objects WHERE {where} ORDER BY {sort} LIMIT @limit;";
        var objects = ReadObjects(command);
        var columns = CompanyQuery.FieldsFor(spec!.Kind, spec);
        return new CompanyQueryResult(columns, objects.Select(Row).ToList(), null);
    }

    public static JsonObject Row(CompanyObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var row = new JsonObject
        {
            ["id"] = value.Id,
            ["status"] = value.Status,
            ["titel"] = value.Title,
            ["erstellt"] = Stamp(value.CreatedAt),
            ["geaendert"] = Stamp(value.UpdatedAt),
            ["erstellt_von"] = ClassName(value.CreatedBy),
        };
        foreach (var (key, node) in value.Data) row[key] = node?.DeepClone();
        return row;
    }

    private static string Expression(string field, CompanyKindSpec? spec)
    {
        if (spec is null)
        {
            return field switch
            {
                "seq" => "seq",
                "zeit" => "at",
                "akteur" => "actor_class",
                "rolle" => "actor_role",
                "objekt" => "object_id",
                "objektart" => "kind",
                "operation" => "operation",
                "begruendung" => "rationale",
                _ => throw new CompanyValidationException($"Feld {field} gibt es im Journal nicht."),
            };
        }
        return field switch
        {
            "id" => "id",
            "status" => "status",
            "titel" => "title",
            "erstellt" => "created_at",
            "geaendert" => "updated_at",
            "erstellt_von" => "created_by",
            _ when spec.Field(field) is not null => "json_extract(data,'$." + field + "')",
            _ => throw new CompanyValidationException($"Feld {field} gibt es bei {spec.Kind} nicht."),
        };
    }

    private static string Aggregate(CompanyQuery query, CompanyKindSpec? spec) => query.Measure switch
    {
        "anzahl" => "COUNT(*)",
        "summe" => "TOTAL(" + Expression(query.MeasureField!, spec) + ")",
        "mittel" => "AVG(" + Expression(query.MeasureField!, spec) + ")",
        "max" => "MAX(" + Expression(query.MeasureField!, spec) + ")",
        "min" => "MIN(" + Expression(query.MeasureField!, spec) + ")",
        _ => "COUNT(*)",
    };

    /// <summary>
    /// Binds a filter value as the field's declared type: SQLite never treats INTEGER 3 and TEXT '3' as equal, so
    /// "3" for a number field or "true" for a flag must be converted, or the filter silently matches nothing.
    /// </summary>
    private static object? Parameter(JsonNode? node, CompanyFieldType? type = null)
    {
        if (node is JsonValue textValue && textValue.GetValueKind() == JsonValueKind.String && textValue.TryGetValue<string>(out var text))
        {
            // INTEGER and REAL compare numerically in SQLite, so a double fits whole and decimal fields alike.
            if (type is CompanyFieldType.Number or CompanyFieldType.WholeNumber && double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            if (type is CompanyFieldType.Boolean && bool.TryParse(text.Trim(), out var parsedFlag)) return parsedFlag ? 1 : 0;
            return text;
        }
        return node switch
        {
            JsonValue value when value.TryGetValue<bool>(out var flag) => flag ? 1 : 0,
            JsonValue value when CompanyValidation.TryGetNumber(value, out var number) => number,
            null => DBNull.Value,
            _ => node.ToJsonString(),
        };
    }



    public async Task<IReadOnlyList<CompanyTraceStep>> TraceAsync(string id, int maximumDepth = 12, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var start = Load(null, id) ?? throw new CompanyValidationException($"Objekt {id} gibt es nicht.");
            var steps = new List<CompanyTraceStep> { new(start, "start", 0) };
            var seen = new HashSet<string>(StringComparer.Ordinal) { start.Id };
            var frontier = new Queue<(CompanyObject Object, int Depth)>();
            frontier.Enqueue((start, 0));
            while (frontier.Count > 0 && steps.Count < 60)
            {
                var (current, depth) = frontier.Dequeue();
                if (depth >= maximumDepth) continue;
                foreach (var (relation, targetId) in Upward(current))
                {
                    if (!seen.Add(targetId)) continue;
                    if (Load(null, targetId) is not { } target) continue;
                    steps.Add(new CompanyTraceStep(target, relation, depth + 1));
                    frontier.Enqueue((target, depth + 1));
                }
            }
            return steps;
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<(string Relation, string TargetId)> Upward(CompanyObject value)
    {
        var result = new List<(string, string)>();
        var spec = CompanyKinds.Find(value.Kind);
        if (spec is not null)
        {
            foreach (var field in spec.Fields)
            {
                if (field.Type == CompanyFieldType.Reference && value.Text(field.Name) is { } single) result.Add((field.Name, single));
                else if (field.Type == CompanyFieldType.ReferenceList) result.AddRange(value.List(field.Name).Select(item => (field.Name, item)));
                else if (field.Name == "belege") result.AddRange(value.List(field.Name).Where(static item => CompanyKinds.FromId(item) is not null).Select(item => (field.Name, item)));
            }
        }
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT relation,to_id FROM links WHERE from_id=@id ORDER BY created_seq;";
        command.Parameters.AddWithValue("@id", value.Id);
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add((reader.GetString(0), reader.GetString(1)));
        return result;
    }
}
