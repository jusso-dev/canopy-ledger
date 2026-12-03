using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Canopy.Core.Config;
using Microsoft.Data.Sqlite;

namespace Canopy.Core.Data;

public static class CanonicalJson
{
    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Dump(object? value)
    {
        var node = JsonSerializer.SerializeToNode(value, CompactOptions);
        var sorted = SortNode(node);
        return sorted is null ? "null" : sorted.ToJsonString(CompactOptions);
    }

    private static JsonNode? SortNode(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var sorted = new JsonObject();
            foreach (var kvp in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                sorted[kvp.Key] = SortNode(kvp.Value?.DeepClone());
            }
            return sorted;
        }

        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr)
            {
                copy.Add(SortNode(item?.DeepClone()));
            }
            return copy;
        }

        return node;
    }
}

public sealed class LedgerDatabase
{
    private readonly string _dbPath;
    private readonly AsyncLocal<SqliteConnection?> _ambientConnection = new();

    public LedgerDatabase(string dbPath)
    {
        _dbPath = dbPath;
    }

    public string DbPath => _dbPath;

    public SqliteConnection? AmbientConnection => _ambientConnection.Value;

    public void SetAmbientConnection(SqliteConnection? conn) => _ambientConnection.Value = conn;

    public static string NowIso() =>
        DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss+00:00");

    public SqliteConnection Connect()
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(_dbPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };

        var conn = new SqliteConnection(builder.ToString());
        conn.Open();

        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=30000;";
        pragma.ExecuteNonQuery();

        return conn;
    }

    public void Initialise(CanopyConfig cfg)
    {
        using var conn = Connect();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS workloads(
                    id TEXT PRIMARY KEY,
                    name TEXT,
                    sub TEXT,
                    revision INTEGER,
                    signature TEXT,
                    team TEXT,
                    classification TEXT,
                    criticality TEXT,
                    confirmed TEXT,
                    reviewer TEXT,
                    exclusions TEXT NOT NULL DEFAULT '[]'
                );
                CREATE TABLE IF NOT EXISTS resources(
                    id TEXT PRIMARY KEY,
                    workload TEXT REFERENCES workloads(id),
                    name TEXT,
                    kind TEXT,
                    tags TEXT,
                    posture TEXT
                );
                CREATE INDEX IF NOT EXISTS resources_workload ON resources(workload);
                CREATE TABLE IF NOT EXISTS audit(
                    seq INTEGER PRIMARY KEY,
                    at TEXT,
                    actor TEXT,
                    event TEXT,
                    workload TEXT,
                    detail TEXT
                );
                CREATE TABLE IF NOT EXISTS deliveries(
                    workload TEXT,
                    cycle TEXT,
                    at TEXT,
                    PRIMARY KEY(workload, cycle)
                );
                CREATE TABLE IF NOT EXISTS plans(
                    id TEXT PRIMARY KEY,
                    workload TEXT,
                    revision INTEGER,
                    created TEXT,
                    entries TEXT
                );
                CREATE TABLE IF NOT EXISTS demo_tags(
                    id TEXT PRIMARY KEY,
                    tags TEXT
                );
                """;
            cmd.ExecuteNonQuery();
        }

        // Additive migration: compute catalogue column (runtimes, images, network path).
        var hasCompute = ExecuteScalar<long>(conn, "SELECT count(*) FROM pragma_table_info('resources') WHERE name='compute'");
        if (hasCompute == 0)
        {
            ExecuteNonQuery(conn, "ALTER TABLE resources ADD COLUMN compute TEXT");
        }

        // Prevent a live process from opening a fixture database, or crossing tenants.
        var realm = $"{cfg.Mode}:{cfg.TenantId ?? "local"}";
        WithImmediateTransaction(conn, () =>
        {
            ExecuteNonQuery(conn, "INSERT OR IGNORE INTO meta VALUES('realm', $realm)", ("$realm", realm));
            var stored = ExecuteScalar<string>(conn, "SELECT value FROM meta WHERE key='realm'");
            if (!string.Equals(stored, realm, StringComparison.Ordinal))
            {
                throw new ArgumentException("Database belongs to another tenant or mode");
            }
        });
    }

    public string GetOrCreateSessionKey()
    {
        using var conn = Connect();
        return WithImmediateTransaction(conn, () =>
        {
            var generated = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            ExecuteNonQuery(conn, "INSERT OR IGNORE INTO meta VALUES('session_key', $key)", ("$key", generated));
            return ExecuteScalar<string>(conn, "SELECT value FROM meta WHERE key='session_key'")
                ?? throw new InvalidOperationException("Session key missing");
        });
    }

    public static void WithImmediateTransaction(SqliteConnection conn, Action action)
    {
        ExecuteNonQuery(conn, "BEGIN IMMEDIATE");
        try
        {
            action();
            ExecuteNonQuery(conn, "COMMIT");
        }
        catch
        {
            try
            {
                ExecuteNonQuery(conn, "ROLLBACK");
            }
            catch
            {
                // Ignore rollback errors if connection already reset
            }
            throw;
        }
    }

    public static T WithImmediateTransaction<T>(SqliteConnection conn, Func<T> func)
    {
        ExecuteNonQuery(conn, "BEGIN IMMEDIATE");
        try
        {
            var result = func();
            ExecuteNonQuery(conn, "COMMIT");
            return result;
        }
        catch
        {
            try
            {
                ExecuteNonQuery(conn, "ROLLBACK");
            }
            catch
            {
                // Ignore rollback errors
            }
            throw;
        }
    }

    public async Task<T> RunInTransactionAsync<T>(SqliteConnection conn, Func<Task<T>> func)
    {
        var previous = _ambientConnection.Value;
        _ambientConnection.Value = conn;
        try
        {
            return await WithImmediateTransactionAsync(conn, func);
        }
        finally
        {
            _ambientConnection.Value = previous;
        }
    }

    public static async Task<T> WithImmediateTransactionAsync<T>(SqliteConnection conn, Func<Task<T>> func)
    {
        ExecuteNonQuery(conn, "BEGIN IMMEDIATE");
        try
        {
            var result = await func();
            ExecuteNonQuery(conn, "COMMIT");
            return result;
        }
        catch
        {
            try
            {
                ExecuteNonQuery(conn, "ROLLBACK");
            }
            catch
            {
                // Ignore rollback errors
            }
            throw;
        }
    }

    public static void WriteAudit(SqliteConnection conn, string actor, string evt, string? workload, object detail)
    {
        ExecuteNonQuery(
            conn,
            "INSERT INTO audit(at, actor, event, workload, detail) VALUES($at, $actor, $event, $workload, $detail)",
            ("$at", NowIso()),
            ("$actor", actor),
            ("$event", evt),
            ("$workload", workload),
            ("$detail", CanonicalJson.Dump(detail)));
    }

    public static int ExecuteNonQuery(SqliteConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return cmd.ExecuteNonQuery();
    }

    public static T? ExecuteScalar<T>(SqliteConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        var result = cmd.ExecuteScalar();
        if (result is null || result is DBNull)
        {
            return default;
        }
        return (T)Convert.ChangeType(result, typeof(T));
    }
}
