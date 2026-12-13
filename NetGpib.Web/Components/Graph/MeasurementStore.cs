using System.Globalization;
using Microsoft.Data.Sqlite;

namespace NetGpib.Web.Components.Graph;

// The measurement log on disk: one SQLite file (measurements.db next to the app). The log
// queues its changes and applies them about once a second in one transaction, so a crash or a
// restart loses at most the last second of readings. WAL mode lets the downloads read it while
// readings are being written.
public sealed class MeasurementStore : IDisposable
{
    public const string RetentionKey = "retention_s";
    public const string HideGlitchesKey = "hide_glitches";
    // 2: readings are kept per source (SourceKey: a named instrument, or an address) rather than
    // per address, so an instrument's history follows it from adapter to adapter.
    private const int SchemaVersion = 2;

    private readonly string _path;
    private readonly SqliteConnection _connection;
    private readonly object _gate = new();

    // sourceFor (address, instrument name) gives the source that readings recorded at an address
    // before schema 2 belong to.
    public MeasurementStore(string path, Func<int, string, string>? sourceFor = null)
    {
        _path = path;
        _connection = new SqliteConnection(ConnectionString(path, SqliteOpenMode.ReadWriteCreate));
        _connection.Open();
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
        Execute("""
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE IF NOT EXISTS sources (source TEXT PRIMARY KEY, address INTEGER NOT NULL, name TEXT NOT NULL, ord INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS series (
                id INTEGER PRIMARY KEY, source TEXT, address INTEGER NOT NULL, instrument TEXT NOT NULL, channel TEXT NOT NULL,
                unit TEXT NOT NULL, color INTEGER NOT NULL, ord INTEGER NOT NULL);
            -- t: Unix time (s). v NULL: no number (overload). raw: what the instrument sent, for glitches.
            CREATE TABLE IF NOT EXISTS points (series INTEGER NOT NULL, t REAL NOT NULL, v REAL, glitch INTEGER NOT NULL, raw TEXT);
            CREATE INDEX IF NOT EXISTS points_series_t ON points (series, t);
            CREATE INDEX IF NOT EXISTS points_t ON points (t);
            """);
        var seriesHasSource = HasColumn("series", "source");
        var sourcesHasSource = HasColumn("sources", "source");
        if (!seriesHasSource || !sourcesHasSource)
            MigrateToSources(sourceFor ?? ((address, _) => $"a:{address}"), seriesHasSource, sourcesHasSource);
        Execute($"PRAGMA user_version = {SchemaVersion};");
    }

    private bool HasColumn(string table, string column)
    {
        using var cmd = Command($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $c", null, ("$c", column));
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    // Schema 1 -> 2: each address's readings go to the source it maps to now (two addresses
    // can be one instrument, seen on two adapters: their series are merged).
    private void MigrateToSources(Func<int, string, string> sourceFor, bool seriesHasSource, bool sourcesHasSource)
    {
        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            if (!seriesHasSource)
                Execute("ALTER TABLE series ADD COLUMN source TEXT", tx);

            var series = new List<(long Id, int Address, string Instrument, string Channel, string Unit)>();
            using (var cmd = Command("SELECT id, address, instrument, channel, unit FROM series ORDER BY id", tx))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    series.Add((r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4)));

            var oldSources = new List<(int Address, string Name, int Order)>();
            if (!sourcesHasSource)
            {
                using (var cmd = Command("SELECT address, name, ord FROM sources ORDER BY ord", tx))
                using (var r = cmd.ExecuteReader())
                    while (r.Read())
                        oldSources.Add((r.GetInt32(0), r.GetString(1), r.GetInt32(2)));
                Execute("""
                    DROP TABLE sources;
                    CREATE TABLE sources (source TEXT PRIMARY KEY, address INTEGER NOT NULL, name TEXT NOT NULL, ord INTEGER NOT NULL);
                    """, tx);
            }

            var names = oldSources.ToDictionary(s => s.Address, s => s.Name);
            var kept = new Dictionary<(string, string, string), long>();
            foreach (var s in series)
            {
                var source = sourceFor(s.Address, names.GetValueOrDefault(s.Address, s.Instrument));
                if (kept.TryGetValue((source, s.Channel, s.Unit), out var keep))
                {
                    Execute("UPDATE points SET series = $k WHERE series = $s; DELETE FROM series WHERE id = $s", tx, ("$k", keep), ("$s", s.Id));
                    continue;
                }
                kept[(source, s.Channel, s.Unit)] = s.Id;
                Execute("UPDATE series SET source = $src WHERE id = $id", tx, ("$src", source), ("$id", s.Id));
            }
            foreach (var s in oldSources)
                Execute("INSERT OR IGNORE INTO sources (source, address, name, ord) VALUES ($s, $a, $n, $o)", tx,
                    ("$s", sourceFor(s.Address, s.Name)), ("$a", s.Address), ("$n", s.Name), ("$o", s.Order));
            tx.Commit();
        }
    }

    private static string ConnectionString(string path, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString();

    // ------------------------------------------------------------------ changes

    public abstract record Op;
    public sealed record AddSeries(long Id, string Source, int Address, string Instrument, string Channel, string Unit, int Color, int Order) : Op;
    public sealed record AddPoint(long Series, double Time, double? Value, bool Glitch, string? Raw) : Op;
    public sealed record Unflag(long Series, double Time) : Op;
    public sealed record TrimBefore(double Cutoff) : Op;
    public sealed record ClearAll : Op;
    public sealed record SetSetting(string Key, string? Value) : Op;
    public sealed record SetSource(string Source, int Address, string Name, int Order) : Op;

    public void Apply(IReadOnlyList<Op> ops)
    {
        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            using var insert = Command("INSERT INTO points (series, t, v, glitch, raw) VALUES ($s, $t, $v, $g, $r)", tx);
            var ps = insert.Parameters.Add("$s", SqliteType.Integer);
            var pt = insert.Parameters.Add("$t", SqliteType.Real);
            var pv = insert.Parameters.Add("$v", SqliteType.Real);
            var pg = insert.Parameters.Add("$g", SqliteType.Integer);
            var pr = insert.Parameters.Add("$r", SqliteType.Text);
            insert.Prepare();
            double? trim = null;
            foreach (var op in ops)
            {
                switch (op)
                {
                    case AddPoint p:
                        ps.Value = p.Series;
                        pt.Value = p.Time;
                        pv.Value = p.Value is { } v ? v : DBNull.Value;
                        pg.Value = p.Glitch ? 1 : 0;
                        pr.Value = (object?)p.Raw ?? DBNull.Value;
                        insert.ExecuteNonQuery();
                        break;
                    case AddSeries s:
                        Execute("INSERT OR REPLACE INTO series (id, source, address, instrument, channel, unit, color, ord) VALUES ($id, $src, $a, $i, $c, $u, $col, $o)", tx,
                            ("$id", s.Id), ("$src", s.Source), ("$a", s.Address), ("$i", s.Instrument), ("$c", s.Channel), ("$u", s.Unit), ("$col", s.Color), ("$o", s.Order));
                        break;
                    case Unflag u:
                        Execute("UPDATE points SET glitch = 0, raw = NULL WHERE series = $s AND t = $t", tx, ("$s", u.Series), ("$t", u.Time));
                        break;
                    case TrimBefore t:
                        trim = Math.Max(trim ?? double.MinValue, t.Cutoff);
                        break;
                    case ClearAll:
                        Execute("DELETE FROM points; DELETE FROM series;", tx);
                        trim = null;
                        break;
                    case SetSetting s:
                        Execute("INSERT OR REPLACE INTO settings (key, value) VALUES ($k, $v)", tx, ("$k", s.Key), ("$v", s.Value));
                        break;
                    case SetSource s:
                        Execute("INSERT OR REPLACE INTO sources (source, address, name, ord) VALUES ($s, $a, $n, $o)", tx, ("$s", s.Source), ("$a", s.Address), ("$n", s.Name), ("$o", s.Order));
                        break;
                }
            }
            if (trim is { } cutoff)
                Execute("DELETE FROM points WHERE t < $c", tx, ("$c", cutoff));
            tx.Commit();
        }
    }

    // ------------------------------------------------------------------ loading

    public sealed record StoredPoint(double Time, double? Value, bool Glitch, string? Raw);
    public sealed record StoredSeries(long Id, string Source, int Address, string Instrument, string Channel, string Unit, int Color, int Order, List<StoredPoint> Points);
    public sealed record StoredSource(string Source, int Address, string Name, int Order);
    public sealed record Loaded(TimeSpan? Retention, bool HideGlitches, List<StoredSource> Sources, List<StoredSeries> Series);

    // Everything, with the newest maxPoints readings of each series.
    public Loaded Load(int maxPoints)
    {
        lock (_gate)
        {
            var settings = new Dictionary<string, string?>();
            using (var cmd = Command("SELECT key, value FROM settings"))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    settings[r.GetString(0)] = r.IsDBNull(1) ? null : r.GetString(1);

            TimeSpan? retention = settings.GetValueOrDefault(RetentionKey) is { } rs
                && double.TryParse(rs, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                ? TimeSpan.FromSeconds(seconds) : null;
            var hide = settings.GetValueOrDefault(HideGlitchesKey) != "0";

            var sources = new List<StoredSource>();
            using (var cmd = Command("SELECT source, address, name, ord FROM sources ORDER BY ord"))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    sources.Add(new StoredSource(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3)));

            var series = new List<StoredSeries>();
            using (var cmd = Command("SELECT id, source, address, instrument, channel, unit, color, ord FROM series ORDER BY ord"))
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                    series.Add(new StoredSeries(r.GetInt64(0), r.IsDBNull(1) ? $"a:{r.GetInt32(2)}" : r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetInt32(6), r.GetInt32(7), []));

            foreach (var s in series)
            {
                using var cmd = Command("SELECT t, v, glitch, raw FROM points WHERE series = $s ORDER BY t DESC LIMIT $n", null, ("$s", s.Id), ("$n", maxPoints));
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    s.Points.Add(ReadPoint(r));
                s.Points.Reverse();
            }
            return new Loaded(retention, hide, sources, series);
        }
    }

    // Every stored reading of a series, oldest first, on a connection of its own (so a long
    // download doesn't hold up recording).
    public IEnumerable<StoredPoint> ReadPoints(long seriesId, bool includeGlitches)
    {
        using var connection = new SqliteConnection(ConnectionString(_path, SqliteOpenMode.ReadOnly));
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT t, v, glitch, raw FROM points WHERE series = $s" + (includeGlitches ? "" : " AND glitch = 0") + " ORDER BY t";
        cmd.Parameters.AddWithValue("$s", seriesId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            yield return ReadPoint(r);
    }

    private static StoredPoint ReadPoint(SqliteDataReader r) =>
        new(r.GetDouble(0), r.IsDBNull(1) ? null : r.GetDouble(1), r.GetInt64(2) != 0, r.IsDBNull(3) ? null : r.GetString(3));

    // ------------------------------------------------------------------ helpers

    private SqliteCommand Command(string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] parameters)
    {
        var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private void Execute(string sql, SqliteTransaction? tx = null, params (string Name, object? Value)[] parameters)
    {
        using var cmd = Command(sql, tx, parameters);
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        lock (_gate)
            _connection.Dispose();
    }
}
