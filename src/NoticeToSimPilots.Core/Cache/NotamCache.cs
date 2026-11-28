// SQLite cache: airport_fetch(icao PK, fetched_at) and notam(id PK, icao, json). TTL-based freshness.
// Plus the delta mirror (delta_notam, delta_sync) that NotacProvider syncs into.
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Core.Cache;

// One long-lived connection: required for ":memory:" (the database vanishes when its last connection closes).
public sealed class NotamCache : IDisposable
{
    private const string TimeFormat = "o";
    private readonly object _gate = new();
    private readonly SqliteConnection _conn;
    private readonly Func<DateTimeOffset> _now;

    public NotamCache(string dbPath, Func<DateTimeOffset>? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        _now = now ?? (() => DateTimeOffset.UtcNow);
        if (dbPath != ":memory:")
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        _conn = new SqliteConnection("Data Source=" + dbPath);
        _conn.Open();
        Run("""
            CREATE TABLE IF NOT EXISTS airport_fetch (icao TEXT PRIMARY KEY, fetched_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS notam (id TEXT NOT NULL, icao TEXT NOT NULL, json TEXT NOT NULL, PRIMARY KEY (icao, id));
            CREATE TABLE IF NOT EXISTS delta_notam (id TEXT PRIMARY KEY, icao TEXT NOT NULL, json TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS delta_notam_icao ON delta_notam (icao);
            CREATE TABLE IF NOT EXISTS delta_sync (icao TEXT PRIMARY KEY, cursor TEXT NOT NULL, full_sync_at TEXT NOT NULL);
            """, null);
    }

    // Delta mirror (NOTAC): every NOTAM the delta feed delivered, plus the feed position per airport. Separate tables from
    // the TTL snapshot above, so another provider's Store() cannot leave a cursor pointing at rows it did not produce.
    public (string Cursor, DateTimeOffset FullSyncAt)? DeltaState(string icao)
    {
        lock (_gate)
        {
            using var cmd = Cmd("SELECT cursor, full_sync_at FROM delta_sync WHERE icao = $icao", null, ("$icao", Key(icao)));
            using var reader = cmd.ExecuteReader();
            return reader.Read()
                ? (reader.GetString(0), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal))
                : null;
        }
    }

    public IReadOnlyList<Notam> DeltaLoad(string icao)
    {
        lock (_gate)
        {
            using var cmd = Cmd("SELECT json FROM delta_notam WHERE icao = $icao ORDER BY id", null, ("$icao", Key(icao)));
            using var reader = cmd.ExecuteReader();
            var result = new List<Notam>();
            while (reader.Read()) result.Add(JsonSerializer.Deserialize<Notam>(reader.GetString(0))!);
            return result;
        }
    }

    // One transaction. changes is by NOTAM id: a NOTAM is stored, a null is a withdrawal. full = a full sync: the airports'
    // old rows are dropped first and full_sync_at is reset; otherwise the changes are merged and only the cursor moves.
    public void DeltaApply(IReadOnlyList<string> icaos, bool full, IReadOnlyDictionary<string, Notam?> changes, string cursor)
    {
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            if (full)
                foreach (var icao in icaos) Run("DELETE FROM delta_notam WHERE icao = $icao", tx, ("$icao", Key(icao)));
            foreach (var (id, notam) in changes)
            {
                if (notam is null) Run("DELETE FROM delta_notam WHERE id = $id", tx, ("$id", id));
                else Run("INSERT OR REPLACE INTO delta_notam (id, icao, json) VALUES ($id, $icao, $json)", tx,
                    ("$id", id), ("$icao", Key(notam.Icao)), ("$json", JsonSerializer.Serialize(notam)));
            }
            foreach (var icao in icaos)
            {
                if (full)
                    Run("INSERT OR REPLACE INTO delta_sync (icao, cursor, full_sync_at) VALUES ($icao, $c, $at)", tx,
                        ("$icao", Key(icao)), ("$c", cursor), ("$at", _now().ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture)));
                else
                    Run("UPDATE delta_sync SET cursor = $c WHERE icao = $icao", tx, ("$icao", Key(icao)), ("$c", cursor));
            }
            tx.Commit();
        }
    }

    public bool IsFresh(string icao, TimeSpan ttl) => FetchedAt(icao) is { } at && at + ttl > _now();

    public DateTimeOffset? FetchedAt(string icao)
    {
        lock (_gate)
        {
            using var cmd = Cmd("SELECT fetched_at FROM airport_fetch WHERE icao = $icao", null, ("$icao", Key(icao)));
            return cmd.ExecuteScalar() is string text
                ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
                : null;
        }
    }

    public IReadOnlyList<Notam> Load(string icao)
    {
        lock (_gate)
        {
            using var cmd = Cmd("SELECT json FROM notam WHERE icao = $icao ORDER BY id", null, ("$icao", Key(icao)));
            using var reader = cmd.ExecuteReader();
            var result = new List<Notam>();
            while (reader.Read()) result.Add(JsonSerializer.Deserialize<Notam>(reader.GetString(0))!);
            return result;
        }
    }

    // Replaces the airport's rows and records the fetch time, in one transaction.
    public void Store(string icao, IReadOnlyList<Notam> notams)
    {
        ArgumentNullException.ThrowIfNull(notams);
        var key = Key(icao);
        lock (_gate)
        {
            using var tx = _conn.BeginTransaction();
            Run("DELETE FROM notam WHERE icao = $icao", tx, ("$icao", key));
            foreach (var n in notams)
                Run("INSERT OR REPLACE INTO notam (id, icao, json) VALUES ($id, $icao, $json)", tx,
                    ("$id", n.Id), ("$icao", key), ("$json", JsonSerializer.Serialize(n)));
            Run("INSERT OR REPLACE INTO airport_fetch (icao, fetched_at) VALUES ($icao, $at)", tx,
                ("$icao", key), ("$at", _now().ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture)));
            tx.Commit();
        }
    }

    public void Dispose()
    {
        lock (_gate) _conn.Dispose();
    }

    private static string Key(string icao)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(icao);
        return icao.ToUpperInvariant();
    }

    private SqliteCommand Cmd(string sql, SqliteTransaction? tx, params (string Name, object? Value)[] args)
    {
        var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private void Run(string sql, SqliteTransaction? tx, params (string Name, object? Value)[] args)
    {
        using var cmd = Cmd(sql, tx, args);
        cmd.ExecuteNonQuery();
    }
}
