using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SageConnected.Relay.Data;

/// <summary>Agente registrado en el relay. Del secreto solo se guarda el hash y la sal.</summary>
public sealed record AgentRecord(
    string AgentId,
    string DisplayName,
    int Port,
    IReadOnlyList<string> AllowedSources,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastSeen,
    string? LastVersion,
    byte[]? SecretHash,
    byte[]? SecretSalt)
{
    public bool Enrolled => SecretHash is not null;
}

/// <summary>Estado persistente del relay en SQLite: agentes y códigos de alta.</summary>
public sealed class RelayStore
{
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    private readonly string _connectionString;

    public RelayStore(RelayOptions options)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(options.DatabasePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = options.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            ForeignKeys = true,
        }.ToString();
        Initialize();
    }

    public async Task<bool> CreateAgentAsync(AgentRecord agent)
    {
        try
        {
            await ExecuteAsync(
                """
                INSERT INTO agents (agent_id, display_name, port, allowed_sources, enabled, created_at)
                VALUES ($id, $name, $port, $sources, $enabled, $created)
                """,
                ("$id", agent.AgentId), ("$name", agent.DisplayName), ("$port", agent.Port),
                ("$sources", JsonSerializer.Serialize(agent.AllowedSources)), ("$enabled", agent.Enabled ? 1 : 0),
                ("$created", Format(agent.CreatedAt))).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            // Restricción UNIQUE: identificador o puerto ya usados.
            return false;
        }
    }

    public async Task<AgentRecord?> GetAgentAsync(string agentId)
    {
        IReadOnlyList<AgentRecord> agents = await QueryAgentsAsync("WHERE agent_id = $id", ("$id", agentId)).ConfigureAwait(false);
        return agents.Count == 0 ? null : agents[0];
    }

    public async Task<AgentRecord?> GetAgentByPortAsync(int port)
    {
        IReadOnlyList<AgentRecord> agents = await QueryAgentsAsync("WHERE port = $port", ("$port", port)).ConfigureAwait(false);
        return agents.Count == 0 ? null : agents[0];
    }

    public Task<IReadOnlyList<AgentRecord>> ListAgentsAsync() => QueryAgentsAsync("ORDER BY created_at");

    public async Task<bool> UpdateAgentAsync(string agentId, string displayName, IReadOnlyList<string> allowedSources) =>
        await ExecuteAsync(
            "UPDATE agents SET display_name = $name, allowed_sources = $sources WHERE agent_id = $id",
            ("$id", agentId), ("$name", displayName), ("$sources", JsonSerializer.Serialize(allowedSources))).ConfigureAwait(false) == 1;

    public async Task<bool> SetEnabledAsync(string agentId, bool enabled) =>
        await ExecuteAsync(
            "UPDATE agents SET enabled = $enabled WHERE agent_id = $id",
            ("$id", agentId), ("$enabled", enabled ? 1 : 0)).ConfigureAwait(false) == 1;

    public async Task<bool> DeleteAgentAsync(string agentId) =>
        await ExecuteAsync("DELETE FROM agents WHERE agent_id = $id", ("$id", agentId)).ConfigureAwait(false) == 1;

    public Task SetSecretAsync(string agentId, byte[] hash, byte[] salt) =>
        ExecuteAsync(
            "UPDATE agents SET secret_hash = $hash, secret_salt = $salt WHERE agent_id = $id",
            ("$id", agentId), ("$hash", hash), ("$salt", salt));

    public Task TouchAsync(string agentId, DateTimeOffset lastSeen, string? version) =>
        ExecuteAsync(
            "UPDATE agents SET last_seen = $seen, last_version = COALESCE($version, last_version) WHERE agent_id = $id",
            ("$id", agentId), ("$seen", Format(lastSeen)), ("$version", version));

    /// <summary>Sustituye cualquier código de alta pendiente del agente por uno nuevo.</summary>
    public async Task ReplaceEnrollmentCodeAsync(string agentId, byte[] codeHash, DateTimeOffset createdAt, DateTimeOffset expiresAt)
    {
        await using SqliteConnection connection = await OpenAsync().ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync().ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "DELETE FROM enrollment_codes WHERE agent_id = $id AND used_at IS NULL", ("$id", agentId))
            .ConfigureAwait(false);
        await ExecuteAsync(
            connection,
            transaction,
            "INSERT INTO enrollment_codes (code_hash, agent_id, created_at, expires_at) VALUES ($hash, $id, $created, $expires)",
            ("$hash", codeHash), ("$id", agentId), ("$created", Format(createdAt)), ("$expires", Format(expiresAt))).ConfigureAwait(false);
        await transaction.CommitAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Canjea un código de alta de forma atómica: solo funciona una vez, antes de caducar y si el agente
    /// está activado (un agente desactivado no gasta el código).
    /// Devuelve el agente al que pertenece, o <c>null</c>.
    /// </summary>
    public async Task<string?> RedeemEnrollmentCodeAsync(byte[] codeHash, DateTimeOffset now)
    {
        await using SqliteConnection connection = await OpenAsync().ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE enrollment_codes SET used_at = $now
            WHERE code_hash = $hash AND used_at IS NULL AND expires_at > $now
              AND agent_id IN (SELECT agent_id FROM agents WHERE enabled = 1)
            RETURNING agent_id
            """;
        command.Parameters.AddWithValue("$hash", codeHash);
        command.Parameters.AddWithValue("$now", Format(now));
        return await command.ExecuteScalarAsync().ConfigureAwait(false) as string;
    }

    public async Task<HashSet<int>> GetUsedPortsAsync()
    {
        IReadOnlyList<AgentRecord> agents = await ListAgentsAsync().ConfigureAwait(false);
        return agents.Select(a => a.Port).ToHashSet();
    }

    private void Initialize()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS agents (
                agent_id        TEXT PRIMARY KEY,
                display_name    TEXT NOT NULL,
                secret_hash     BLOB NULL,
                secret_salt     BLOB NULL,
                port            INTEGER NOT NULL UNIQUE,
                allowed_sources TEXT NOT NULL,
                created_at      TEXT NOT NULL,
                last_seen       TEXT NULL,
                last_version    TEXT NULL,
                enabled         INTEGER NOT NULL DEFAULT 1
            );
            CREATE TABLE IF NOT EXISTS enrollment_codes (
                code_hash  BLOB PRIMARY KEY,
                agent_id   TEXT NOT NULL REFERENCES agents(agent_id) ON DELETE CASCADE,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                used_at    TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_enrollment_codes_agent ON enrollment_codes(agent_id);
            PRAGMA user_version = 1;
            """;
        command.ExecuteNonQuery();
    }

    private async Task<IReadOnlyList<AgentRecord>> QueryAgentsAsync(string clause, params (string Name, object? Value)[] parameters)
    {
        await using SqliteConnection connection = await OpenAsync().ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT agent_id, display_name, port, allowed_sources, enabled, created_at, last_seen, last_version, secret_hash, secret_salt " +
            $"FROM agents {clause}";
        AddParameters(command, parameters);

        var result = new List<AgentRecord>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            result.Add(new AgentRecord(
                AgentId: reader.GetString(0),
                DisplayName: reader.GetString(1),
                Port: reader.GetInt32(2),
                AllowedSources: JsonSerializer.Deserialize<List<string>>(reader.GetString(3)) ?? [],
                Enabled: reader.GetInt32(4) == 1,
                CreatedAt: Parse(reader.GetString(5)),
                LastSeen: reader.IsDBNull(6) ? null : Parse(reader.GetString(6)),
                LastVersion: reader.IsDBNull(7) ? null : reader.GetString(7),
                SecretHash: reader.IsDBNull(8) ? null : (byte[])reader[8],
                SecretSalt: reader.IsDBNull(9) ? null : (byte[])reader[9]));
        }

        return result;
    }

    private async Task<int> ExecuteAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using SqliteConnection connection = await OpenAsync().ConfigureAwait(false);
        return await ExecuteAsync(connection, null, sql, parameters).ConfigureAwait(false);
    }

    private static async Task<int> ExecuteAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        AddParameters(command, parameters);
        return await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        return connection;
    }

    private static void AddParameters(SqliteCommand command, (string Name, object? Value)[] parameters)
    {
        foreach ((string name, object? value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
    }

    private static string Format(DateTimeOffset value) =>
        value.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string value) =>
        DateTimeOffset.ParseExact(value, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
