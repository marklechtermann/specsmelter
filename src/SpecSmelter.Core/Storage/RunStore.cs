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

    /// <summary>SQLite takes one writer at a time. Waiting here is shorter than its own tries, which sleep in between.</summary>
    private readonly Lock _writing = new();

    public RunStore(string databaseFile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databaseFile))!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databaseFile,
            Mode = SqliteOpenMode.ReadWriteCreate,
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

    private void Write(SqliteCommand command)
    {
        lock (_writing)
        {
            command.ExecuteNonQuery();
        }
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
            CREATE TABLE IF NOT EXISTS spec_releases (
                project TEXT NOT NULL,
                spec_id TEXT NOT NULL,
                data TEXT NOT NULL,
                PRIMARY KEY (project, spec_id)
            );
            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """;
        Write(command);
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
        Write(command);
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
    public IReadOnlyList<RunRecord> LeftoverRuns() =>
        Query("SELECT data FROM runs WHERE json_array_length(data, '$.leftoverThreads') > 0 OR json_extract(data, '$.leftoverThreadId') IS NOT NULL ORDER BY created_at");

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

    /// <summary>The newest run of a ticket, also an ended one.</summary>
    public RunRecord? LastRunFor(string project, string workItemId) =>
        Query(
            "SELECT data FROM runs WHERE project = $project AND work_item_id = $item ORDER BY created_at DESC LIMIT 1",
            ("$project", project),
            ("$item", workItemId)).FirstOrDefault();

    /// <summary>Saves the release of a spec. A spec has one; a newer release replaces the older one.</summary>
    public void Save(SpecRelease release)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO spec_releases (project, spec_id, data) VALUES ($project, $spec, $data)
            ON CONFLICT(project, spec_id) DO UPDATE SET data = excluded.data;
            """;
        command.Parameters.AddWithValue("$project", release.Project);
        command.Parameters.AddWithValue("$spec", release.SpecId);
        command.Parameters.AddWithValue("$data", JsonSerializer.Serialize(release, Json));
        Write(command);
    }

    public SpecRelease? ReleaseOf(string project, string specId) =>
        Read<SpecRelease>("SELECT data FROM spec_releases WHERE project = $project AND spec_id = $spec", ("$project", project), ("$spec", specId)).FirstOrDefault();

    /// <summary>Releases that still have work to do, or whose spec still misses a signal or a comment.</summary>
    public IReadOnlyList<SpecRelease> OpenReleases(string project) =>
        Read<SpecRelease>(
            """
            SELECT data FROM spec_releases WHERE project = $project
              AND (json_extract(data, '$.finishedAt') IS NULL
                OR json_extract(data, '$.writtenState') IS NOT json_extract(data, '$.state')
                OR json_array_length(data, '$.unsentComments') > 0)
            ORDER BY json_extract(data, '$.releasedAt'), spec_id
            """,
            ("$project", project));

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
        Write(command);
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
        Write(command);
    }

    private List<RunRecord> Query(string sql, params (string Name, object Value)[] parameters) => Read<RunRecord>(sql, parameters);

    private List<T> Read<T>(string sql, params (string Name, object Value)[] parameters)
        where T : class
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        using var reader = command.ExecuteReader();
        var records = new List<T>();
        while (reader.Read())
        {
            if (JsonSerializer.Deserialize<T>(reader.GetString(0), Json) is { } record)
            {
                records.Add(record);
            }
        }

        return records;
    }

    private static RunRecord? Deserialize(string data) => JsonSerializer.Deserialize<RunRecord>(data, Json);
}
