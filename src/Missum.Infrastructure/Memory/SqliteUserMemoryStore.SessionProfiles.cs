using Missum.Core.Memory;

namespace Missum.Infrastructure.Memory;

/// <summary>
/// The profile each chat was evaluated with. It belongs to the chat's native prompt prefix and its
/// KV cache key, so it has to survive a restart of Missum: a changed profile after a restart would
/// otherwise invalidate the whole saved cache of a long session.
/// </summary>
public sealed partial class SqliteProjectMemoryStore
{
    internal const string SessionProfileSchemaSql = """
        CREATE TABLE IF NOT EXISTS user_memory_session_profiles(
            session_id TEXT PRIMARY KEY,
            scope_key TEXT NOT NULL,
            text TEXT NOT NULL,
            revision INTEGER NOT NULL CHECK(revision >= 0),
            fingerprint TEXT NOT NULL,
            estimated_tokens INTEGER NOT NULL CHECK(estimated_tokens >= 0),
            generated_at TEXT NOT NULL
        );
        """;

    public async Task<UserProfileMemory?> GetSessionProfileAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT scope_key,text,revision,fingerprint,estimated_tokens,generated_at
            FROM user_memory_session_profiles WHERE session_id=$session;
            """;
        command.Parameters.AddWithValue("$session", sessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        return new UserProfileMemory(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
            (int)reader.GetInt64(4), ReadDate(reader.GetString(5)), []);
    }

    public Task SaveSessionProfileAsync(string sessionId, UserProfileMemory profile, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(profile);
        return WriteAsync(async (connection, transaction, token) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO user_memory_session_profiles(session_id,scope_key,text,revision,fingerprint,estimated_tokens,generated_at)
                VALUES($session,$scope,$text,$revision,$fingerprint,$tokens,$generated)
                ON CONFLICT(session_id) DO UPDATE SET
                    scope_key=excluded.scope_key,text=excluded.text,revision=excluded.revision,fingerprint=excluded.fingerprint,
                    estimated_tokens=excluded.estimated_tokens,generated_at=excluded.generated_at;
                """;
            command.Parameters.AddWithValue("$session", sessionId);
            command.Parameters.AddWithValue("$scope", profile.ScopeKey);
            command.Parameters.AddWithValue("$text", profile.Text);
            command.Parameters.AddWithValue("$revision", profile.Revision);
            command.Parameters.AddWithValue("$fingerprint", profile.Fingerprint);
            command.Parameters.AddWithValue("$tokens", profile.EstimatedTokens);
            command.Parameters.AddWithValue("$generated", ToDb(profile.GeneratedAt));
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }
}
