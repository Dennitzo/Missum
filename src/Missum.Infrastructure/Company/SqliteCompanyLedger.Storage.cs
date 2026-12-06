using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Missum.Core.Company;

namespace Missum.Infrastructure.Company;

public sealed partial class SqliteCompanyLedger
{
    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Run(SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private object? Scalar(SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = command.ExecuteScalar();
        return result is DBNull ? null : result;
    }

    private CompanyObject? Load(SqliteTransaction? transaction, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {ObjectColumns} FROM objects WHERE id=@id;";
        command.Parameters.AddWithValue("@id", id.Trim());
        return ReadObjects(command).FirstOrDefault();
    }

    private static List<CompanyObject> ReadObjects(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var list = new List<CompanyObject>();
        while (reader.Read()) list.Add(ReadObject(reader, 0));
        return list;
    }

    private static CompanyObject ReadObject(SqliteDataReader reader, int offset) => new(
        reader.GetString(offset),
        reader.GetString(offset + 1),
        reader.GetString(offset + 2),
        reader.GetString(offset + 3),
        JsonNode.Parse(reader.GetString(offset + 4)) as JsonObject ?? [],
        reader.GetInt64(offset + 5),
        reader.GetInt64(offset + 6),
        ParseStamp(reader.GetString(offset + 7)),
        ParseStamp(reader.GetString(offset + 8)),
        ParseClass(reader.GetString(offset + 9)),
        reader.GetInt64(offset + 10) == 1);

    private string NextId(SqliteTransaction transaction, string prefix)
    {
        var next = Scalar(transaction, "SELECT next FROM counters WHERE prefix=@p;", ("@p", prefix)) as long? ?? 1;
        Run(transaction, "INSERT INTO counters(prefix,next) VALUES(@p,@n) ON CONFLICT(prefix) DO UPDATE SET next=excluded.next;", ("@p", prefix), ("@n", next + 1));
        return string.Create(CultureInfo.InvariantCulture, $"{prefix}-{next:0000}");
    }

    private long NextSeq(SqliteTransaction transaction) =>
        (Scalar(transaction, "SELECT MAX(seq) FROM journal;") as long? ?? 0) + 1;

    private (CompanyObject Item, long Seq)? ReplayedObject(SqliteTransaction transaction, string key)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT seq,object_id FROM journal WHERE idempotency_key=@k;";
        command.Parameters.AddWithValue("@k", key);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(1)) return null;
        var seq = reader.GetInt64(0);
        var id = reader.GetString(1);
        reader.Close();
        return Load(transaction, id) is { } existing ? (existing, seq) : null;
    }

    private void InsertLink(SqliteTransaction transaction, CompanyLink link, long seq)
    {
        CompanyValidation.ValidateRelation(link.Relation);
        if (link.FromId == link.ToId) throw new CompanyValidationException("Ein Objekt kann nicht mit sich selbst verknüpft werden.");
        if (Load(transaction, link.FromId) is null) throw new CompanyValidationException($"Objekt {link.FromId} gibt es nicht.");
        if (Load(transaction, link.ToId) is null) throw new CompanyValidationException($"Objekt {link.ToId} gibt es nicht.");
        Run(transaction, "INSERT OR IGNORE INTO links(from_id,relation,to_id,created_seq) VALUES(@f,@r,@t,@s);",
            ("@f", link.FromId), ("@r", link.Relation), ("@t", link.ToId), ("@s", seq));
    }

    private void IndexForSearch(SqliteTransaction transaction, CompanyObject value)
    {
        Run(transaction, "DELETE FROM objects_fts WHERE id=@id;", ("@id", value.Id));
        if (value.Archived) return;
        var body = new StringBuilder();
        foreach (var (_, node) in value.Data)
        {
            switch (node)
            {
                case JsonValue item when item.TryGetValue<string>(out var text):
                    body.Append(text).Append('\n');
                    break;
                case JsonArray array:
                    foreach (var entry in array) if (entry is JsonValue listItem && listItem.TryGetValue<string>(out var listText)) body.Append(listText).Append('\n');
                    break;
            }
        }
        Run(transaction, "INSERT INTO objects_fts(id,kind,title,body) VALUES(@id,@k,@t,@b);", ("@id", value.Id), ("@k", value.Kind), ("@t", value.Title), ("@b", body.ToString()));
    }

    private void AppendJournal(SqliteTransaction transaction, long seq, DateTimeOffset at, CompanyActor actor, string? objectId, string? kind, string operation,
        JsonNode? before, JsonNode? after, string? rationale, IReadOnlyList<string>? evidence, string? idempotencyKey)
    {
        var previous = Scalar(transaction, "SELECT hash FROM journal ORDER BY seq DESC LIMIT 1;") as string ?? GenesisHash;
        var stamp = Stamp(at);
        var beforeJson = before is null ? null : CompanyHashing.Canonical(before);
        var afterJson = after is null ? null : CompanyHashing.Canonical(after);
        var evidenceList = (evidence ?? []).Where(static item => !string.IsNullOrWhiteSpace(item)).Select(static item => item.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        var trimmedRationale = string.IsNullOrWhiteSpace(rationale) ? null : rationale.Trim();
        var parsedAt = ParseStamp(stamp);
        var hash = ComputeHash(seq, parsedAt, actor.Class, actor.Role, actor.RunId, actor.SessionId, actor.Model, objectId, kind, operation,
            beforeJson, afterJson, trimmedRationale, evidenceList, idempotencyKey, previous);
        Run(transaction, """
            INSERT INTO journal(seq,at,actor_class,actor_role,run_id,session_id,model,object_id,kind,operation,before_json,after_json,rationale,evidence,idempotency_key,prev_hash,hash)
            VALUES(@seq,@at,@class,@role,@run,@session,@model,@object,@kind,@op,@before,@after,@why,@evidence,@key,@prev,@hash);
            """,
            ("@seq", seq), ("@at", stamp), ("@class", ClassName(actor.Class)), ("@role", actor.Role), ("@run", actor.RunId), ("@session", actor.SessionId),
            ("@model", actor.Model), ("@object", objectId), ("@kind", kind), ("@op", operation), ("@before", beforeJson), ("@after", afterJson),
            ("@why", trimmedRationale), ("@evidence", JsonSerializer.Serialize(evidenceList)), ("@key", idempotencyKey), ("@prev", previous), ("@hash", hash));
    }

    internal static string ComputeHash(long seq, DateTimeOffset at, CompanyActorClass actorClass, string? role, string? runId, string? sessionId, string? model,
        string? objectId, string? kind, string operation, string? beforeJson, string? afterJson, string? rationale, IReadOnlyList<string> evidence,
        string? idempotencyKey, string previous)
    {
        var entry = new JsonObject
        {
            ["seq"] = seq,
            ["at"] = Stamp(at),
            ["actor_class"] = ClassName(actorClass),
            ["actor_role"] = role,
            ["run_id"] = runId,
            ["session_id"] = sessionId,
            ["model"] = model,
            ["object_id"] = objectId,
            ["kind"] = kind,
            ["operation"] = operation,
            ["before"] = beforeJson,
            ["after"] = afterJson,
            ["rationale"] = rationale,
            ["evidence"] = new JsonArray([.. evidence.Select(static item => (JsonNode)JsonValue.Create(item))]),
            ["idempotency_key"] = idempotencyKey,
            ["prev_hash"] = previous,
        };
        return CompanyHashing.Sha256(CompanyHashing.Canonical(entry));
    }

    private static CompanyJournalEntry ReadJournal(SqliteDataReader reader)
    {
        string? Optional(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
        return new CompanyJournalEntry(
            reader.GetInt64(0), ParseStamp(reader.GetString(1)), ParseClass(reader.GetString(2)), Optional(3), Optional(4), Optional(5), Optional(6),
            Optional(7), Optional(8), reader.GetString(9), Optional(10), Optional(11), Optional(12),
            JsonSerializer.Deserialize<string[]>(reader.GetString(13)) ?? [], Optional(14), reader.GetString(15), reader.GetString(16));
    }

    private static JsonObject Snapshot(CompanyObject value) => new()
    {
        ["id"] = value.Id,
        ["art"] = value.Kind,
        ["status"] = value.Status,
        ["titel"] = value.Title,
        ["archiviert"] = value.Archived,
        ["daten"] = value.Data.DeepClone(),
    };

    private List<(DateOnly Day, double Value)> MetricHistory(string metricId, int days)
    {
        var since = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime).AddDays(-Math.Clamp(days, 1, 3650));
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT day,value FROM metric_values WHERE metric_id=@m AND day>=@d ORDER BY day;";
        command.Parameters.AddWithValue("@m", metricId);
        command.Parameters.AddWithValue("@d", since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        using var reader = command.ExecuteReader();
        var list = new List<(DateOnly, double)>();
        while (reader.Read())
            list.Add((DateOnly.ParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture), reader.GetDouble(1)));
        return list;
    }

    internal static string Stamp(DateTimeOffset value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseStamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static string ClassName(CompanyActorClass value) => value switch
    {
        CompanyActorClass.Owner => "owner",
        CompanyActorClass.Model => "model",
        _ => "host",
    };

    private static CompanyActorClass ParseClass(string value) => value switch
    {
        "owner" => CompanyActorClass.Owner,
        "model" => CompanyActorClass.Model,
        _ => CompanyActorClass.Host,
    };
}
