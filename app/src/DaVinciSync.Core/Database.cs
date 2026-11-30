using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DaVinciSync.Core;

public sealed record Tracked(string DestId, string RelKey, string RelPath, string SourceId,
                             double SrcMtime, long Size, string Sha256);

public sealed record OldVersion(string DestId, string BaseKey, string OldPath, double ReplacedAt);

public sealed record LogEntry(double Ts, string Level, string Code, string Message);

/// <summary>
/// База учёта (SQLite). Постоянная часть (учёт файлов, _OLD, журнал начатых
/// замен, кэш сумм, подавление уведомлений) не чистится; журнал операций
/// хранит 30 дней. Копия учёта по назначению лежит в манифесте в самом назначении.
/// </summary>
public sealed class Database : IDisposable
{
    public const int LogRetentionDays = 30;
    public const string ManifestName = ".davincisync-manifest.json";

    const string Schema = """
        CREATE TABLE IF NOT EXISTS tracked (
            dest_id TEXT NOT NULL, rel_key TEXT NOT NULL, rel_path TEXT NOT NULL,
            source_id TEXT NOT NULL, src_mtime REAL NOT NULL, size INTEGER NOT NULL,
            sha256 TEXT NOT NULL, PRIMARY KEY (dest_id, rel_key));
        CREATE TABLE IF NOT EXISTS old_versions (
            dest_id TEXT NOT NULL, base_key TEXT NOT NULL, old_path TEXT NOT NULL,
            replaced_at REAL NOT NULL, PRIMARY KEY (dest_id, old_path));
        CREATE TABLE IF NOT EXISTS pending (
            id INTEGER PRIMARY KEY AUTOINCREMENT, dest_id TEXT NOT NULL,
            payload TEXT NOT NULL, created REAL NOT NULL);
        CREATE TABLE IF NOT EXISTS hash_cache (
            path TEXT NOT NULL, size INTEGER NOT NULL, mtime REAL NOT NULL,
            algo TEXT NOT NULL, digest TEXT NOT NULL, PRIMARY KEY (path, algo));
        CREATE TABLE IF NOT EXISTS notified (key TEXT PRIMARY KEY, state TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS dest_seen (dest_id TEXT PRIMARY KEY);
        CREATE TABLE IF NOT EXISTS schedule_marks (project_id TEXT PRIMARY KEY, mark REAL NOT NULL);
        CREATE TABLE IF NOT EXISTS log (
            ts REAL NOT NULL, project_id TEXT, level TEXT NOT NULL,
            code TEXT NOT NULL, message TEXT NOT NULL);
        """;

    readonly string _path;
    SqliteConnection _conn;
    readonly object _lock = new();

    public Database(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _conn = Open(path);
    }

    static SqliteConnection Connect(string path)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        c.Open();
        return c;
    }

    SqliteConnection Open(string path)
    {
        var conn = Connect(path);
        bool ok;
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check";
            ok = (cmd.ExecuteScalar() as string) == "ok";
        }
        catch (SqliteException) { ok = false; }

        if (!ok)
        {
            conn.Dispose();
            var broken = path + ".broken-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            File.Move(path, broken, overwrite: true);
            if (File.Exists(path + ".bak")) File.Copy(path + ".bak", path, overwrite: true);
            conn = Connect(path);
        }
        Exec(conn, Schema);
        return conn;
    }

    static void Exec(SqliteConnection c, string sql, params (string, object?)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    void Exec(string sql, params (string, object?)[] ps) { lock (_lock) Exec(_conn, sql, ps); }

    List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string, object?)[] ps)
    {
        lock (_lock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            using var r = cmd.ExecuteReader();
            var list = new List<T>();
            while (r.Read()) list.Add(map(r));
            return list;
        }
    }

    public void Backup()
    {
        lock (_lock)
        {
            using var dst = Connect(_path + ".bak");
            _conn.BackupDatabase(dst);
        }
    }

    public void Dispose() { lock (_lock) _conn.Dispose(); SqliteConnection.ClearAllPools(); }

    // ---- учёт записанных файлов -------------------------------------------

    static Tracked MapTracked(SqliteDataReader r) =>
        new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetDouble(4), r.GetInt64(5), r.GetString(6));

    const string TrackedCols = "dest_id, rel_key, rel_path, source_id, src_mtime, size, sha256";

    public List<Tracked> TrackedForDest(string destId) =>
        Query($"SELECT {TrackedCols} FROM tracked WHERE dest_id=$d", MapTracked, ("$d", destId));

    public void PutTracked(Tracked t) =>
        Exec("INSERT OR REPLACE INTO tracked VALUES ($a,$b,$c,$d,$e,$f,$g)",
             ("$a", t.DestId), ("$b", t.RelKey), ("$c", t.RelPath), ("$d", t.SourceId),
             ("$e", t.SrcMtime), ("$f", t.Size), ("$g", t.Sha256));

    public void DropTracked(string destId, string relKey) =>
        Exec("DELETE FROM tracked WHERE dest_id=$d AND rel_key=$k", ("$d", destId), ("$k", relKey));

    /// <summary>Источник удалён из проекта: записанные из него файлы становятся чужими.</summary>
    public void ForgetSource(string sourceId) =>
        Exec("DELETE FROM tracked WHERE source_id=$s", ("$s", sourceId));

    /// <summary>Знает ли база это назначение. Пустой учёт после удаления источника
    /// из проекта — не потеря базы, поэтому назначение помечается отдельно.</summary>
    public bool HasAnyForDest(string destId) =>
        Query("SELECT 1 FROM dest_seen WHERE dest_id=$d UNION SELECT 1 FROM tracked WHERE dest_id=$d " +
              "UNION SELECT 1 FROM old_versions WHERE dest_id=$d LIMIT 1",
              r => 1, ("$d", destId)).Count > 0;

    /// <summary>Убирает из учёта назначения файлы источников, которых нет в проекте.
    /// Сами файлы остаются в назначении, программа их больше не трогает.</summary>
    public int DropTrackedExcept(string destId, IReadOnlyCollection<string> sourceIds)
    {
        var stale = Query("SELECT rel_key, source_id FROM tracked WHERE dest_id=$d",
                          r => (Key: r.GetString(0), Src: r.GetString(1)), ("$d", destId))
                    .Where(t => !sourceIds.Contains(t.Src)).ToList();
        foreach (var t in stale) DropTracked(destId, t.Key);
        return stale.Count;
    }

    public void MarkDestSeen(string destId) =>
        Exec("INSERT OR IGNORE INTO dest_seen VALUES ($d)", ("$d", destId));

    // ---- версии _OLD --------------------------------------------------------

    public List<OldVersion> OldsFor(string destId, string baseKey) =>
        Query("SELECT dest_id, base_key, old_path, replaced_at FROM old_versions WHERE dest_id=$d AND base_key=$b ORDER BY replaced_at",
              r => new OldVersion(r.GetString(0), r.GetString(1), r.GetString(2), r.GetDouble(3)),
              ("$d", destId), ("$b", baseKey));

    public List<string> AllOldPaths(string destId) =>
        Query("SELECT old_path FROM old_versions WHERE dest_id=$d", r => r.GetString(0), ("$d", destId));

    public void AddOld(OldVersion o) =>
        Exec("INSERT OR REPLACE INTO old_versions VALUES ($a,$b,$c,$d)",
             ("$a", o.DestId), ("$b", o.BaseKey), ("$c", o.OldPath), ("$d", o.ReplacedAt));

    public void DropOld(string destId, string oldPath) =>
        Exec("DELETE FROM old_versions WHERE dest_id=$d AND old_path=$p", ("$d", destId), ("$p", oldPath));

    // ---- журнал начатых замен ---------------------------------------------

    public long Begin(string destId, PendingOp op)
    {
        lock (_lock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "INSERT INTO pending(dest_id, payload, created) VALUES ($d,$p,$c); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$d", destId);
            cmd.Parameters.AddWithValue("$p", JsonSerializer.Serialize(op));
            cmd.Parameters.AddWithValue("$c", Clock.UnixNow());
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public void UpdatePending(long id, PendingOp op) =>
        Exec("UPDATE pending SET payload=$p WHERE id=$i", ("$p", JsonSerializer.Serialize(op)), ("$i", id));

    public void End(long id) => Exec("DELETE FROM pending WHERE id=$i", ("$i", id));

    public List<(long Id, PendingOp Op)> PendingFor(string destId) =>
        Query("SELECT id, payload FROM pending WHERE dest_id=$d ORDER BY id",
              r => (r.GetInt64(0), JsonSerializer.Deserialize<PendingOp>(r.GetString(1))!), ("$d", destId));

    // ---- кэш контрольных сумм ---------------------------------------------

    public string? CachedHash(string path, long size, double mtime, string algo = "sha256") =>
        Query("SELECT digest FROM hash_cache WHERE path=$p AND algo=$a AND size=$s AND mtime=$m",
              r => r.GetString(0), ("$p", path), ("$a", algo), ("$s", size), ("$m", mtime)).FirstOrDefault();

    public void PutHash(string path, long size, double mtime, string digest, string algo = "sha256") =>
        Exec("INSERT OR REPLACE INTO hash_cache VALUES ($p,$s,$m,$a,$d)",
             ("$p", path), ("$s", size), ("$m", mtime), ("$a", algo), ("$d", digest));

    // ---- подавление повторных уведомлений ---------------------------------

    /// <summary>True, если ситуация по ключу новая или изменилась.</summary>
    public bool ShouldNotify(string key, string state)
    {
        var cur = Query("SELECT state FROM notified WHERE key=$k", r => r.GetString(0), ("$k", key)).FirstOrDefault();
        if (cur == state) return false;
        Exec("INSERT OR REPLACE INTO notified VALUES ($k,$s)", ("$k", key), ("$s", state));
        return true;
    }

    public void ClearNotified(string key) => Exec("DELETE FROM notified WHERE key=$k", ("$k", key));

    // ---- метки расписания ---------------------------------------------------

    /// <summary>Момент (unix, с), до которого срабатывания расписания проекта учтены.</summary>
    public double? ScheduleMark(string projectId) =>
        Query("SELECT mark FROM schedule_marks WHERE project_id=$p", r => (double?)r.GetDouble(0), ("$p", projectId)).FirstOrDefault();

    public void SetScheduleMark(string projectId, double mark) =>
        Exec("INSERT OR REPLACE INTO schedule_marks VALUES ($p,$m)", ("$p", projectId), ("$m", mark));

    public void ForgetScheduleMark(string projectId) =>
        Exec("DELETE FROM schedule_marks WHERE project_id=$p", ("$p", projectId));

    // ---- журнал операций (30 дней) -----------------------------------------

    public void Log(string? projectId, string level, string code, string message, double? ts = null) =>
        Exec("INSERT INTO log VALUES ($t,$p,$l,$c,$m)",
             ("$t", ts ?? Clock.UnixNow()), ("$p", projectId), ("$l", level), ("$c", code), ("$m", message));

    public void PurgeLog(double now) =>
        Exec("DELETE FROM log WHERE ts < $t", ("$t", now - LogRetentionDays * 86400.0));

    public List<LogEntry> LogEntries(string? projectId = null) => projectId == null
        ? Query("SELECT ts, level, code, message FROM log ORDER BY ts",
                r => new LogEntry(r.GetDouble(0), r.GetString(1), r.GetString(2), r.GetString(3)))
        : Query("SELECT ts, level, code, message FROM log WHERE project_id=$p ORDER BY ts",
                r => new LogEntry(r.GetDouble(0), r.GetString(1), r.GetString(2), r.GetString(3)), ("$p", projectId));

    // ---- манифест в назначении ---------------------------------------------

    public sealed record Manifest(int V, string DestId, List<Tracked> Tracked, List<OldVersion> Olds);

    public Manifest ExportManifest(string destId) => new(1, destId, TrackedForDest(destId),
        Query("SELECT dest_id, base_key, old_path, replaced_at FROM old_versions WHERE dest_id=$d",
              r => new OldVersion(r.GetString(0), r.GetString(1), r.GetString(2), r.GetDouble(3)), ("$d", destId)));

    /// <summary>Восстанавливает учёт из манифеста. Файлы источников, которых в проекте
    /// уже нет, не восстанавливаются: они стали чужими.</summary>
    public void ImportManifest(Manifest m, ISet<string>? sourceIds = null)
    {
        foreach (var t in m.Tracked)
            if (sourceIds == null || sourceIds.Contains(t.SourceId)) PutTracked(t);
        foreach (var o in m.Olds) AddOld(o);
    }
}

/// <summary>Запись журнала начатых замен (шаги 1–5).</summary>
public sealed class PendingOp
{
    public string Step { get; set; } = "";          // write / verified / old_moved / target_done / delete
    public string? Tmp { get; set; }
    public string Target { get; set; } = "";
    public string? Final { get; set; }
    public string BaseKey { get; set; } = "";
    public string? Old { get; set; }
    public double ReplacedAt { get; set; }
    public Tracked? Tracked { get; set; }
}

public static class Clock
{
    public static double UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
