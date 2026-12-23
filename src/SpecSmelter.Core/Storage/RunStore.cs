using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SpecSmelter.Core.Domain;

namespace SpecSmelter.Core.Storage;

/// <summary>
/// The run records: SpecSmelter's own state, kept in SQLite. Trackers and T3 Code only show it.
/// After a restart the engine continues every run from here instead of starting from scratch.
/// </summary>
public sealed class RunStore
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _connectionString;

    public RunStore(string databaseFile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databaseFile))!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databaseFile,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 15,
        }.ToString();
        Migrate();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private void Migrate()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS runs (
                run_id TEXT PRIMARY KEY,
                project TEXT NOT NULL,
                work_item_id TEXT NOT NULL,
                state TEXT NOT NULL,
                data TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_runs_item ON runs(project, work_item_id);
            CREATE INDEX IF NOT EXISTS ix_runs_state ON runs(state);
            CREATE TABLE IF NOT EXISTS run_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                run_id TEXT NOT NULL,
                at TEXT NOT NULL,
                kind TEXT NOT NULL,
                message TEXT NOT NULL,
                from_state TEXT NULL,
                to_state TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_events_run ON run_events(run_id, id);
            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    public void Save(RunRecord run)
    {
        run.UpdatedAt = DateTimeOffset.UtcNow;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO runs (run_id, project, work_item_id, state, data, created_at, updated_at)
            VALUES ($id, $project, $item, $state, $data, $created, $updated)
            ON CONFLICT(run_id) DO UPDATE SET state = excluded.state, data = excluded.data, updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$id", run.RunId);
        command.Parameters.AddWithValue("$project", run.Project);
        command.Parameters.AddWithValue("$item", run.WorkItemId);
        command.Parameters.AddWithValue("$state", run.State.ToString());
        command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(run, Json));
        command.Parameters.AddWithValue("$created", run.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$updated", run.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public RunRecord? Get(string runId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT data FROM runs WHERE run_id = $id";
        command.Parameters.AddWithValue("$id", runId);
        return command.ExecuteScalar() is string data ? Deserialize(data) : null;
    }

    /// <summary>Runs that are not done or cancelled.</summary>
    public IReadOnlyList<RunRecord> OpenRuns() => Query("SELECT data FROM runs WHERE state NOT IN ('Done', 'Cancelled') ORDER BY created_at");

    /// <summary>Ended runs whose agent could not be stopped and may still work.</summary>
    public IReadOnlyList<RunRecord> LeftoverRuns() => Query("SELECT data FROM runs WHERE json_extract(data, '$.leftoverThreadId') IS NOT NULL ORDER BY created_at");

    /// <summary>Runs whose ticket still misses a signal or a comment, also ended ones.</summary>
    public IReadOnlyList<RunRecord> UnsentRuns() =>
        Query("SELECT data FROM runs WHERE json_extract(data, '$.signalUnsent') = 1 OR json_array_length(data, '$.unsentComments') > 0 ORDER BY created_at");

    public IReadOnlyList<RunRecord> Since(DateTimeOffset time) =>
        Query("SELECT data FROM runs WHERE created_at >= $since ORDER BY created_at", ("$since", time.ToString("O", CultureInfo.InvariantCulture)));

    public IReadOnlyList<RunRecord> Recent(int limit = 50) =>
        Query("SELECT data FROM runs ORDER BY updated_at DESC LIMIT $limit", ("$limit", limit));

    public RunRecord? OpenRunFor(string project, string workItemId) =>
        Query(
            "SELECT data FROM runs WHERE project = $project AND work_item_id = $item AND state NOT IN ('Done', 'Cancelled') ORDER BY created_at DESC LIMIT 1",
            ("$project", project),
            ("$item", workItemId)).FirstOrDefault();

    public IReadOnlyDictionary<FactoryState, int> CountByState()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state, COUNT(*) FROM runs GROUP BY state";
        using var reader = command.ExecuteReader();
        var result = new Dictionary<FactoryState, int>();
        while (reader.Read())
        {
            if (Enum.TryParse<FactoryState>(reader.GetString(0), out var state))
            {
                result[state] = reader.GetInt32(1);
            }
        }

        return result;
    }

    public void AddEvent(string runId, string kind, string message, FactoryState? from = null, FactoryState? to = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO run_events (run_id, at, kind, message, from_state, to_state) VALUES ($run, $at, $kind, $message, $from, $to)";
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$message", message);
        command.Parameters.AddWithValue("$from", (object?)from?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$to", (object?)to?.ToString() ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<RunEvent> Events(string runId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, run_id, at, kind, message, from_state, to_state FROM run_events WHERE run_id = $run ORDER BY id";
        command.Parameters.AddWithValue("$run", runId);
        using var reader = command.ExecuteReader();
        var events = new List<RunEvent>();
        while (reader.Read())
        {
            events.Add(new RunEvent(
                reader.GetInt64(0),
                reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : Enum.Parse<FactoryState>(reader.GetString(5)),
                reader.IsDBNull(6) ? null : Enum.Parse<FactoryState>(reader.GetString(6))));
        }

        return events;
    }

    public string? GetSetting(string key)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    public void SetSetting(string key, string? value)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        if (value is null)
        {
            command.CommandText = "DELETE FROM settings WHERE key = $key";
        }
        else
        {
            command.CommandText = "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
            command.Parameters.AddWithValue("$value", value);
        }

        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
    }

    private List<RunRecord> Query(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        using var reader = command.ExecuteReader();
        var runs = new List<RunRecord>();
        while (reader.Read())
        {
            var run = Deserialize(reader.GetString(0));
            if (run is not null)
            {
                runs.Add(run);
            }
        }

        return runs;
    }

    private static RunRecord? Deserialize(string data) => JsonSerializer.Deserialize<RunRecord>(data, Json);
}
