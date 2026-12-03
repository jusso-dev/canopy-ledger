using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Canopy.Core.Config;
using Microsoft.Data.Sqlite;

namespace Canopy.Core.Data;

public static class CanonicalJson
{
    private static readonly JsonSerializerOptions CompactOptions = new() { WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonWriterOptions WriterOptions = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Dump(object? value)
    {
        if (value is null) return "null";
        if (value is IReadOnlyDictionary<string, string> strDict)
        {
            var buf = new ArrayBufferWriter<byte>(Math.Max(64, strDict.Count * 32));
            using var w = new Utf8JsonWriter(buf, WriterOptions);
            w.WriteStartObject();
            foreach (var kvp in strDict.OrderBy(k => k.Key, StringComparer.Ordinal)) w.WriteString(kvp.Key, kvp.Value);
            w.WriteEndObject();
            w.Flush();
            return Encoding.UTF8.GetString(buf.WrittenSpan);
        }

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        using (var doc = JsonSerializer.SerializeToDocument(value, value.GetType(), CompactOptions))
            WriteCanonicalElement(writer, doc.RootElement);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteCanonicalElement(Utf8JsonWriter w, JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            w.WriteStartObject();
            foreach (var p in el.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal)) { w.WritePropertyName(p.Name); WriteCanonicalElement(w, p.Value); }
            w.WriteEndObject();
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            w.WriteStartArray();
            foreach (var item in el.EnumerateArray()) WriteCanonicalElement(w, item);
            w.WriteEndArray();
        }
        else el.WriteTo(w);
    }
}

public sealed class LedgerDatabase(string dbPath)
{
    private readonly string _connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
    private readonly AsyncLocal<SqliteConnection?> _ambientConnection = new();
    private bool _dirEnsured;

    public string DbPath => dbPath;
    public SqliteConnection? AmbientConnection => _ambientConnection.Value;
    public void SetAmbientConnection(SqliteConnection? conn) => _ambientConnection.Value = conn;
    public static string NowIso() => DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss+00:00");

    public SqliteConnection Connect()
    {
        if (!_dirEnsured)
        {
            if (Path.GetDirectoryName(Path.GetFullPath(dbPath)) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            _dirEnsured = true;
        }
        var conn = new SqliteConnection(_connStr);
        conn.Open();
        ExecuteNonQuery(conn, "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY;");
        return conn;
    }

    public void Initialise(CanopyConfig cfg)
    {
        using var conn = Connect();
        ExecuteNonQuery(conn, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS workloads(id TEXT PRIMARY KEY, name TEXT, sub TEXT, revision INTEGER, signature TEXT, team TEXT, classification TEXT, criticality TEXT, confirmed TEXT, reviewer TEXT, exclusions TEXT NOT NULL DEFAULT '[]');
            CREATE TABLE IF NOT EXISTS resources(id TEXT PRIMARY KEY, workload TEXT REFERENCES workloads(id), name TEXT, kind TEXT, tags TEXT, posture TEXT);
            CREATE INDEX IF NOT EXISTS resources_workload ON resources(workload);
            CREATE TABLE IF NOT EXISTS audit(seq INTEGER PRIMARY KEY, at TEXT, actor TEXT, event TEXT, workload TEXT, detail TEXT);
            CREATE TABLE IF NOT EXISTS deliveries(workload TEXT, cycle TEXT, at TEXT, PRIMARY KEY(workload, cycle));
            CREATE TABLE IF NOT EXISTS plans(id TEXT PRIMARY KEY, workload TEXT, revision INTEGER, created TEXT, entries TEXT);
            CREATE TABLE IF NOT EXISTS demo_tags(id TEXT PRIMARY KEY, tags TEXT);
            """);

        if (ExecuteScalar<long>(conn, "SELECT count(*) FROM pragma_table_info('resources') WHERE name='compute'") == 0)
            ExecuteNonQuery(conn, "ALTER TABLE resources ADD COLUMN compute TEXT");

        var realm = $"{cfg.Mode}:{cfg.TenantId ?? "local"}";
        WithImmediateTransaction(conn, () =>
        {
            ExecuteNonQuery(conn, "INSERT OR IGNORE INTO meta VALUES('realm', $realm)", ("$realm", realm));
            if (!string.Equals(ExecuteScalar<string>(conn, "SELECT value FROM meta WHERE key='realm'"), realm, StringComparison.Ordinal))
                throw new ArgumentException("Database belongs to another tenant or mode");
        });
    }

    public string GetOrCreateSessionKey()
    {
        using var conn = Connect();
        return WithImmediateTransaction(conn, () =>
        {
            ExecuteNonQuery(conn, "INSERT OR IGNORE INTO meta VALUES('session_key', $key)", ("$key", Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))));
            return ExecuteScalar<string>(conn, "SELECT value FROM meta WHERE key='session_key'") ?? throw new InvalidOperationException("Session key missing");
        });
    }

    public static void WithImmediateTransaction(SqliteConnection conn, Action action) => WithImmediateTransaction(conn, () => { action(); return 0; });

    public static T WithImmediateTransaction<T>(SqliteConnection conn, Func<T> func)
    {
        ExecuteNonQuery(conn, "BEGIN IMMEDIATE");
        try { var r = func(); ExecuteNonQuery(conn, "COMMIT"); return r; }
        catch { try { ExecuteNonQuery(conn, "ROLLBACK"); } catch { } throw; }
    }

    public async Task<T> RunInTransactionAsync<T>(SqliteConnection conn, Func<Task<T>> func)
    {
        var previous = _ambientConnection.Value;
        _ambientConnection.Value = conn;
        try { return await WithImmediateTransactionAsync(conn, func); }
        finally { _ambientConnection.Value = previous; }
    }

    public static async Task<T> WithImmediateTransactionAsync<T>(SqliteConnection conn, Func<Task<T>> func)
    {
        ExecuteNonQuery(conn, "BEGIN IMMEDIATE");
        try { var r = await func(); ExecuteNonQuery(conn, "COMMIT"); return r; }
        catch { try { ExecuteNonQuery(conn, "ROLLBACK"); } catch { } throw; }
    }

    public static void WriteAudit(SqliteConnection conn, string actor, string evt, string? workload, object detail) =>
        ExecuteNonQuery(conn, "INSERT INTO audit(at, actor, event, workload, detail) VALUES($at, $actor, $event, $workload, $detail)",
            ("$at", NowIso()), ("$actor", actor), ("$event", evt), ("$workload", workload), ("$detail", CanonicalJson.Dump(detail)));

    public static int ExecuteNonQuery(SqliteConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    public static T? ExecuteScalar<T>(SqliteConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = cmd.ExecuteScalar();
        return result is null or DBNull ? default : (T)Convert.ChangeType(result, typeof(T));
    }
}
