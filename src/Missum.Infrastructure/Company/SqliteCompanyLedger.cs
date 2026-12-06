using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Missum.Core.Company;

namespace Missum.Infrastructure.Company;

/// <summary>
/// SQLite implementation of the company record. One file per company, outside every workspace, WAL with
/// synchronous=FULL and a single writer. Objects are generic rows validated by <see cref="CompanyKinds"/>;
/// the journal is append-only (enforced by triggers) and hash-chained over canonical JSON.
/// </summary>
public sealed partial class SqliteCompanyLedger : ICompanyLedger
{
    public const int SchemaVersion = 1;
    public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";
    private const string ObjectColumns = "id,kind,status,title,data,created_seq,updated_seq,created_at,updated_at,created_by,archived";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SqliteConnection _connection;
    private readonly TimeProvider _time;
    private bool _disposed;

    private SqliteCompanyLedger(string companyId, string directory, SqliteConnection connection, TimeProvider time)
    {
        CompanyId = companyId;
        DirectoryPath = directory;
        _connection = connection;
        _time = time;
    }

    public string CompanyId { get; }

    public string DirectoryPath { get; }

    public string DatabasePath => Path.Combine(DirectoryPath, "firmenakte.db");

    public static async Task<SqliteCompanyLedger> OpenAsync(string companyId, string directory, TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(Path.Combine(directory, "belege"));
        Directory.CreateDirectory(Path.Combine(directory, "backups"));
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "firmenakte.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var ledger = new SqliteCompanyLedger(companyId, directory, connection, time ?? TimeProvider.System);
        try
        {
            await ledger.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await ledger.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return ledger;
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await ExecuteAsync("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;", cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(SchemaSql, cancellationToken).ConfigureAwait(false);
        using var transaction = _connection.BeginTransaction();
        foreach (var spec in CompanyKinds.Specs)
        {
            Run(transaction, "INSERT INTO lookup_kind(kind,prefix,title) VALUES(@k,@p,@t) ON CONFLICT(kind) DO UPDATE SET prefix=excluded.prefix,title=excluded.title;",
                ("@k", spec.Kind), ("@p", spec.Prefix), ("@t", spec.Title));
            foreach (var status in spec.Statuses)
                Run(transaction, "INSERT OR IGNORE INTO lookup_status(kind,status) VALUES(@k,@s);", ("@k", spec.Kind), ("@s", status));
        }
        foreach (var relation in CompanyKinds.Relations)
            Run(transaction, "INSERT OR IGNORE INTO lookup_relation(relation) VALUES(@r);", ("@r", relation));
        Run(transaction, "INSERT OR IGNORE INTO meta(key,value) VALUES('schema_version',@v);", ("@v", SchemaVersion.ToString(CultureInfo.InvariantCulture)));
        Run(transaction, "INSERT OR IGNORE INTO meta(key,value) VALUES('company_id',@v);", ("@v", CompanyId));
        transaction.Commit();
    }

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NULL);
        CREATE TABLE IF NOT EXISTS lookup_kind(kind TEXT PRIMARY KEY, prefix TEXT NOT NULL UNIQUE, title TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS lookup_status(kind TEXT NOT NULL REFERENCES lookup_kind(kind), status TEXT NOT NULL, PRIMARY KEY(kind,status));
        CREATE TABLE IF NOT EXISTS lookup_relation(relation TEXT PRIMARY KEY);
        CREATE TABLE IF NOT EXISTS counters(prefix TEXT PRIMARY KEY, next INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS objects(
            id TEXT PRIMARY KEY,
            kind TEXT NOT NULL REFERENCES lookup_kind(kind),
            status TEXT NOT NULL,
            title TEXT NOT NULL,
            data TEXT NOT NULL,
            created_seq INTEGER NOT NULL,
            updated_seq INTEGER NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            created_by TEXT NOT NULL CHECK(created_by IN ('owner','model','host')),
            archived INTEGER NOT NULL DEFAULT 0 CHECK(archived IN (0,1)),
            FOREIGN KEY(kind,status) REFERENCES lookup_status(kind,status));
        CREATE INDEX IF NOT EXISTS ix_objects_kind ON objects(kind,archived,status);
        CREATE TABLE IF NOT EXISTS links(
            from_id TEXT NOT NULL REFERENCES objects(id),
            relation TEXT NOT NULL REFERENCES lookup_relation(relation),
            to_id TEXT NOT NULL REFERENCES objects(id),
            created_seq INTEGER NOT NULL,
            PRIMARY KEY(from_id,relation,to_id));
        CREATE INDEX IF NOT EXISTS ix_links_to ON links(to_id);
        CREATE TABLE IF NOT EXISTS journal(
            seq INTEGER PRIMARY KEY,
            at TEXT NOT NULL,
            actor_class TEXT NOT NULL CHECK(actor_class IN ('owner','model','host')),
            actor_role TEXT NULL, run_id TEXT NULL, session_id TEXT NULL, model TEXT NULL,
            object_id TEXT NULL, kind TEXT NULL,
            operation TEXT NOT NULL,
            before_json TEXT NULL, after_json TEXT NULL, rationale TEXT NULL,
            evidence TEXT NOT NULL,
            idempotency_key TEXT NULL UNIQUE,
            prev_hash TEXT NOT NULL,
            hash TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_journal_object ON journal(object_id,seq);
        CREATE TRIGGER IF NOT EXISTS journal_append_only_update BEFORE UPDATE ON journal BEGIN SELECT RAISE(ABORT,'Das Journal ist unveränderlich.'); END;
        CREATE TRIGGER IF NOT EXISTS journal_append_only_delete BEFORE DELETE ON journal BEGIN SELECT RAISE(ABORT,'Das Journal ist unveränderlich.'); END;
        CREATE TRIGGER IF NOT EXISTS objects_never_deleted BEFORE DELETE ON objects BEGIN SELECT RAISE(ABORT,'Objekte werden archiviert, nicht gelöscht.'); END;
        CREATE TABLE IF NOT EXISTS evidence(hash TEXT PRIMARY KEY, kind TEXT NOT NULL, path TEXT NOT NULL, size INTEGER NOT NULL, at TEXT NOT NULL, source TEXT NULL);
        CREATE TABLE IF NOT EXISTS metric_values(metric_id TEXT NOT NULL, day TEXT NOT NULL, value REAL NOT NULL, PRIMARY KEY(metric_id,day));
        CREATE TABLE IF NOT EXISTS session_bindings(session_id TEXT PRIMARY KEY, task_id TEXT NOT NULL, area_id TEXT NULL, role TEXT NULL, created_at TEXT NOT NULL);
        CREATE VIRTUAL TABLE IF NOT EXISTS objects_fts USING fts5(id UNINDEXED, kind UNINDEXED, title, body, tokenize='unicode61 remove_diacritics 2');
        """;

    public async Task<CompanyWriteResult> CreateAsync(CompanyCreateRequest request, CompanyActor actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction(deferred: false);
            if (request.IdempotencyKey is { } key && ReplayedObject(transaction, key) is { } replayed)
                return new CompanyWriteResult(replayed.Item, replayed.Seq, true);

            var spec = CompanyKinds.Require(request.Kind);
            var (data, status, title) = CompanyValidation.ValidateCreate(request, actor, id => Load(transaction, id));
            string id;
            if (spec.Singleton)
            {
                id = spec.Prefix;
                if (Load(transaction, id) is not null) throw new CompanyValidationException($"{spec.Title} gibt es bereits ({id}); ändere sie statt sie neu anzulegen.");
            }
            else id = NextId(transaction, spec.Prefix);

            var now = _time.GetUtcNow();
            var seq = NextSeq(transaction);
            var created = new CompanyObject(id, spec.Kind, status, title, data, seq, seq, now, now, actor.Class, false);
            Run(transaction, $"INSERT INTO objects({ObjectColumns}) VALUES(@id,@kind,@status,@title,@data,@seq,@seq,@at,@at,@by,0);",
                ("@id", id), ("@kind", spec.Kind), ("@status", status), ("@title", title), ("@data", CompanyHashing.Canonical(data)),
                ("@seq", seq), ("@at", Stamp(now)), ("@by", ClassName(actor.Class)));
            IndexForSearch(transaction, created);
            // Links are part of the journal entry (and so of the hash chain): provenance is reconstructible and tamper-evident.
            var links = request.Links ?? [];
            foreach (var link in links)
                InsertLink(transaction, new CompanyLink(id, link.Relation, link.ToId), seq);
            AppendJournal(transaction, seq, now, actor, id, spec.Kind, "anlegen", null, WithLinks(Snapshot(created), links), request.Rationale, request.Evidence, request.IdempotencyKey);
            transaction.Commit();
            return new CompanyWriteResult(created, seq, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CompanyWriteResult> UpdateAsync(CompanyUpdateRequest request, CompanyActor actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction(deferred: false);
            if (request.IdempotencyKey is { } key && ReplayedObject(transaction, key) is { } replayed)
                return new CompanyWriteResult(replayed.Item, replayed.Seq, true);
            var current = Load(transaction, request.Id) ?? throw new CompanyValidationException($"Objekt {request.Id} gibt es nicht.");
            var (data, status, title) = CompanyValidation.ValidateUpdate(request, current, actor, id => Load(transaction, id));
            if (request.Restore && actor.Class == CompanyActorClass.Model)
                throw new CompanyValidationException("Archivierte Objekte stellt nur der Inhaber oder Missum wieder her.");
            var archived = request.Restore ? false : current.Archived || request.Archive;
            if (request.Archive && string.IsNullOrWhiteSpace(request.Rationale))
                throw new CompanyValidationException("Archivieren braucht eine Begründung.");
            var unchanged = title == current.Title && status == current.Status && archived == current.Archived
                && CompanyHashing.Canonical(data) == CompanyHashing.Canonical(current.Data) && (request.AddLinks is null || request.AddLinks.Count == 0);
            if (unchanged) return new CompanyWriteResult(current, current.UpdatedSeq, true);

            var now = _time.GetUtcNow();
            var seq = NextSeq(transaction);
            var updated = current with { Status = status, Title = title, Data = data, UpdatedSeq = seq, UpdatedAt = now, Archived = archived };
            Run(transaction, "UPDATE objects SET status=@status,title=@title,data=@data,updated_seq=@seq,updated_at=@at,archived=@archived WHERE id=@id;",
                ("@id", current.Id), ("@status", status), ("@title", title), ("@data", CompanyHashing.Canonical(data)), ("@seq", seq),
                ("@at", Stamp(now)), ("@archived", archived ? 1 : 0));
            IndexForSearch(transaction, updated);
            var operation = request.Archive && !current.Archived ? "archivieren" : request.Restore && current.Archived ? "wiederherstellen" : status != current.Status ? "status:" + status : "aendern";
            var added = request.AddLinks ?? [];
            foreach (var link in added)
                InsertLink(transaction, new CompanyLink(current.Id, link.Relation, link.ToId), seq);
            AppendJournal(transaction, seq, now, actor, current.Id, current.Kind, operation, Snapshot(current), WithLinks(Snapshot(updated), added), request.Rationale, request.Evidence, request.IdempotencyKey);
            transaction.Commit();
            return new CompanyWriteResult(updated, seq, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static JsonObject WithLinks(JsonObject snapshot, IReadOnlyList<CompanyLinkTarget> links)
    {
        if (links.Count > 0)
            snapshot["verknuepfungen"] = new JsonArray([.. links.Select(static link => (JsonNode)new JsonObject { ["beziehung"] = link.Relation, ["ziel"] = link.ToId })]);
        return snapshot;
    }

    public async Task<long> LinkAsync(CompanyLink link, CompanyActor actor, string? rationale = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(actor);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction(deferred: false);
            var now = _time.GetUtcNow();
            var seq = NextSeq(transaction);
            InsertLink(transaction, link, seq);
            var details = new JsonObject { ["von"] = link.FromId, ["beziehung"] = link.Relation, ["zu"] = link.ToId };
            AppendJournal(transaction, seq, now, actor, link.FromId, CompanyKinds.FromId(link.FromId)?.Kind, "verknuepfen", null, details, rationale, null, null);
            transaction.Commit();
            return seq;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<long> RecordAsync(string operation, string? objectId, CompanyActor actor, string? rationale, JsonObject? details = null,
        IReadOnlyList<string>? evidence = null, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(actor);
        if (operation.Length > 60) throw new CompanyValidationException("Operation höchstens 60 Zeichen.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction(deferred: false);
            if (idempotencyKey is not null && Scalar(transaction, "SELECT seq FROM journal WHERE idempotency_key=@k;", ("@k", idempotencyKey)) is long existing)
                return existing;
            var now = _time.GetUtcNow();
            var seq = NextSeq(transaction);
            AppendJournal(transaction, seq, now, actor, objectId, CompanyKinds.FromId(objectId)?.Kind, operation, null, details, rationale, evidence, idempotencyKey);
            transaction.Commit();
            return seq;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CompanyObject?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Load(null, id);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<CompanyObject>> ListAsync(string kind, bool includeArchived = false, string? status = null, int limit = 500, CancellationToken cancellationToken = default)
    {
        var spec = CompanyKinds.Require(kind);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var command = _connection.CreateCommand();
            command.CommandText = $"SELECT {ObjectColumns} FROM objects WHERE kind=@k AND (@a=1 OR archived=0) AND (@s IS NULL OR status=@s) ORDER BY created_seq LIMIT @l;";
            command.Parameters.AddWithValue("@k", spec.Kind);
            command.Parameters.AddWithValue("@a", includeArchived ? 1 : 0);
            command.Parameters.AddWithValue("@s", (object?)status ?? DBNull.Value);
            command.Parameters.AddWithValue("@l", Math.Clamp(limit, 1, 10_000));
            return ReadObjects(command);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<CompanyLink>> LinksAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT from_id,relation,to_id FROM links WHERE from_id=@id OR to_id=@id ORDER BY created_seq;";
            command.Parameters.AddWithValue("@id", id);
            using var reader = command.ExecuteReader();
            var links = new List<CompanyLink>();
            while (reader.Read()) links.Add(new CompanyLink(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            return links;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<CompanyJournalEntry>> JournalAsync(long afterSeq = 0, int limit = 200, string? objectId = null, bool newestFirst = false, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                SELECT seq,at,actor_class,actor_role,run_id,session_id,model,object_id,kind,operation,before_json,after_json,rationale,evidence,idempotency_key,prev_hash,hash
                FROM journal WHERE seq>@after AND (@object IS NULL OR object_id=@object)
                ORDER BY seq {(newestFirst ? "DESC" : "ASC")} LIMIT @limit;
                """;
            command.Parameters.AddWithValue("@after", afterSeq);
            command.Parameters.AddWithValue("@object", (object?)objectId ?? DBNull.Value);
            command.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 100_000));
            using var reader = command.ExecuteReader();
            var entries = new List<CompanyJournalEntry>();
            while (reader.Read()) entries.Add(ReadJournal(reader));
            return entries;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CompanyChainStatus> VerifyChainAsync(CancellationToken cancellationToken = default)
    {
        var previous = GenesisHash;
        long count = 0;
        long after = 0;
        while (true)
        {
            var page = await JournalAsync(after, 5000, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (page.Count == 0) break;
            foreach (var entry in page)
            {
                count++;
                if (entry.PrevHash != previous)
                    return new CompanyChainStatus(false, count, previous, entry.Seq, $"Eintrag {entry.Seq} verweist auf einen anderen Vorgänger.");
                var expected = ComputeHash(entry.Seq, entry.At, entry.ActorClass, entry.ActorRole, entry.RunId, entry.SessionId, entry.Model, entry.ObjectId, entry.Kind,
                    entry.Operation, entry.BeforeJson, entry.AfterJson, entry.Rationale, entry.Evidence, entry.IdempotencyKey, entry.PrevHash);
                if (expected != entry.Hash)
                    return new CompanyChainStatus(false, count, previous, entry.Seq, $"Hash von Eintrag {entry.Seq} stimmt nicht.");
                previous = entry.Hash;
                after = entry.Seq;
            }
        }
        return new CompanyChainStatus(true, count, previous, null, null);
    }

    public async Task<CompanyEvidence> StoreEvidenceAsync(ReadOnlyMemory<byte> content, string kind, string? source, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        var hash = CompanyHashing.Sha256(content.Span);
        var relative = Path.Combine("belege", "sha256", hash[..2], hash);
        var full = Path.Combine(DirectoryPath, relative);
        if (!File.Exists(full))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var temporary = full + ".tmp-" + Guid.NewGuid().ToString("N");
            await File.WriteAllBytesAsync(temporary, content.ToArray(), cancellationToken).ConfigureAwait(false);
            File.Move(temporary, full, overwrite: true);
        }
        var now = _time.GetUtcNow();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var command = _connection.CreateCommand();
            command.CommandText = "INSERT OR IGNORE INTO evidence(hash,kind,path,size,at,source) VALUES(@h,@k,@p,@s,@a,@src);";
            command.Parameters.AddWithValue("@h", hash);
            command.Parameters.AddWithValue("@k", kind);
            command.Parameters.AddWithValue("@p", relative);
            command.Parameters.AddWithValue("@s", content.Length);
            command.Parameters.AddWithValue("@a", Stamp(now));
            command.Parameters.AddWithValue("@src", (object?)source ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        finally
        {
            _gate.Release();
        }
        return new CompanyEvidence(hash, kind, full, content.Length, now, source);
    }

    public async Task<string?> ReadMetaAsync(string key, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Scalar(null, "SELECT value FROM meta WHERE key=@k;", ("@k", key)) as string;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task WriteMetaAsync(string key, string? value, CompanyActor actor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(actor);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction(deferred: false);
            var before = Scalar(transaction, "SELECT value FROM meta WHERE key=@k;", ("@k", key)) as string;
            if (before == value) return;
            Run(transaction, "INSERT INTO meta(key,value) VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value=excluded.value;", ("@k", key), ("@v", value));
            // Keys with a leading underscore are host cursors and timestamps (export position, daily upkeep):
            // journaling them would only record the bookkeeping of the journal itself.
            if (!key.StartsWith('_'))
            {
                var now = _time.GetUtcNow();
                var seq = NextSeq(transaction);
                AppendJournal(transaction, seq, now, actor, null, null, "meta:" + key,
                    before is null ? null : new JsonObject { ["wert"] = before }, new JsonObject { ["wert"] = value }, null, null, null);
            }
            transaction.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordMetricValueAsync(string metricId, DateOnly day, double value, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Run(null, "INSERT INTO metric_values(metric_id,day,value) VALUES(@m,@d,@v) ON CONFLICT(metric_id,day) DO UPDATE SET value=excluded.value;",
                ("@m", metricId), ("@d", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("@v", value));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<(DateOnly Day, double Value)>> MetricHistoryAsync(string metricId, int days, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return MetricHistory(metricId, days);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task BindSessionAsync(string sessionId, string taskId, string? areaId, string? role, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction(deferred: false);
            Run(transaction, "INSERT INTO session_bindings(session_id,task_id,area_id,role,created_at) VALUES(@s,@t,@a,@r,@c) ON CONFLICT(session_id) DO UPDATE SET task_id=excluded.task_id,area_id=excluded.area_id,role=excluded.role;",
                ("@s", sessionId), ("@t", taskId), ("@a", areaId), ("@r", role), ("@c", Stamp(_time.GetUtcNow())));
            var seq = NextSeq(transaction);
            AppendJournal(transaction, seq, _time.GetUtcNow(), CompanyActor.Host(), taskId, CompanyKinds.Aufgabe, "sitzung_binden", null,
                new JsonObject { ["sitzung"] = sessionId, ["bereich"] = areaId, ["rolle"] = role }, null, null, null);
            transaction.Commit();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(string TaskId, string? AreaId, string? Role)?> SessionBindingAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT task_id,area_id,role FROM session_bindings WHERE session_id=@s;";
            command.Parameters.AddWithValue("@s", sessionId);
            using var reader = command.ExecuteReader();
            return reader.Read() ? (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)) : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> BackupAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.Combine(DirectoryPath, "backups");
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, "firmenakte-" + _time.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".db");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (File.Exists(target)) File.Delete(target);
            Run(null, "VACUUM INTO @t;", ("@t", target));
        }
        finally
        {
            _gate.Release();
        }
        foreach (var old in Directory.GetFiles(directory, "firmenakte-*.db").OrderByDescending(static file => file, StringComparer.Ordinal).Skip(14))
            File.Delete(old);
        return target;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        _gate.Dispose();
    }
}
