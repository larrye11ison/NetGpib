using System.Globalization;
using Microsoft.Data.Sqlite;

namespace NetGpib.Core.Programmes.Storage;

// One SQLite file per run (run.db in the run's folder) holding everything about it: the
// programme as run, the settings as worked out, each phase with its results, the event log,
// and every reading. Readings go in one table per phase ("phase_1", ...) whose columns are
// named after the measurements, so the file reads well in any SQLite browser.
//
// Written as the run goes (one small transaction per reading), so a crash loses at most the
// reading in flight. WAL mode lets the downloads read it while the run is still writing.
public sealed class RunDatabase : IDisposable
{
    public const string FileName = "run.db";
    // 2: result_tables (a phase's results as tables, one JSON document each).
    // 3: instruments (which physical instruments were used: name, serial number, *IDN?, where).
    private const int SchemaVersion = 3;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly SqliteConnection _connection;
    private readonly object _gate = new();
    private readonly Dictionary<int, (string Table, int Columns)> _sampleTables = new();
    private readonly Dictionary<int, DateTime> _summaryWritten = new();

    private RunDatabase(SqliteConnection connection) => _connection = connection;

    private static string ConnectionString(string path, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString();

    // ------------------------------------------------------------------ writing

    internal static RunDatabase Create(string path, ProgrammeRun run)
    {
        var connection = new SqliteConnection(ConnectionString(path, SqliteOpenMode.ReadWriteCreate));
        connection.Open();
        Execute(connection, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
        Execute(connection, $"""
            PRAGMA user_version = {SchemaVersion};
            CREATE TABLE run (
                id TEXT NOT NULL, name TEXT NOT NULL, description TEXT, template_key TEXT NOT NULL,
                started TEXT NOT NULL, ended TEXT, state TEXT NOT NULL, error TEXT,
                sample_interval_s REAL, first_reading_delay_s REAL, programme_json TEXT NOT NULL);
            -- phase NULL = a programme-level setting
            CREATE TABLE settings (phase INTEGER, ord INTEGER NOT NULL, label TEXT NOT NULL, text TEXT, number REAL, unit TEXT);
            CREATE TABLE phases (
                idx INTEGER PRIMARY KEY, name TEXT NOT NULL, type_key TEXT NOT NULL, type_name TEXT NOT NULL,
                description TEXT, started TEXT NOT NULL, ended TEXT, outcome TEXT NOT NULL, end_reason TEXT,
                readings INTEGER NOT NULL DEFAULT 0, sample_table TEXT NOT NULL);
            CREATE TABLE channels (
                phase INTEGER NOT NULL, ord INTEGER NOT NULL, key TEXT NOT NULL, label TEXT NOT NULL,
                unit TEXT NOT NULL, column_name TEXT NOT NULL, PRIMARY KEY (phase, ord));
            CREATE TABLE summary (phase INTEGER NOT NULL, ord INTEGER NOT NULL, label TEXT NOT NULL, text TEXT, number REAL, unit TEXT);
            CREATE TABLE result_tables (phase INTEGER NOT NULL, ord INTEGER NOT NULL, key TEXT NOT NULL, title TEXT NOT NULL, json TEXT NOT NULL);
            CREATE TABLE events (time TEXT NOT NULL, is_error INTEGER NOT NULL, message TEXT NOT NULL);
            CREATE TABLE instruments (
                ord INTEGER NOT NULL, nickname TEXT, model TEXT NOT NULL, serial TEXT, idn TEXT,
                adapter TEXT, bus INTEGER NOT NULL, pad INTEGER NOT NULL, address INTEGER NOT NULL, identified_by TEXT NOT NULL);
            """);

        var p = run.Definition;
        Execute(connection, """
            INSERT INTO run (id, name, description, template_key, started, state, sample_interval_s, first_reading_delay_s, programme_json)
            VALUES ($id, $name, $description, $template, $started, $state, $interval, $delay, $json)
            """,
            ("$id", run.Id.ToString()), ("$name", p.Name), ("$description", p.Description), ("$template", p.TemplateKey),
            ("$started", Time(run.StartedAt)), ("$state", run.State.ToString()), ("$interval", p.SampleIntervalSeconds),
            ("$delay", p.FirstReadingDelaySeconds), ("$json", ProgrammeJson.Serialize(p)));
        var db = new RunDatabase(connection);
        db.WriteSettings(null, run.Settings);
        var ord = 0;
        foreach (var i in run.Instruments)
        {
            Execute(connection, """
                INSERT INTO instruments (ord, nickname, model, serial, idn, adapter, bus, pad, address, identified_by)
                VALUES ($ord, $nickname, $model, $serial, $idn, $adapter, $bus, $pad, $address, $by)
                """,
                ("$ord", ord++), ("$nickname", i.Nickname), ("$model", i.Model), ("$serial", i.Serial), ("$idn", i.Idn),
                ("$adapter", i.Adapter), ("$bus", i.Bus), ("$pad", i.Pad), ("$address", i.Address), ("$by", i.IdentifiedBy));
        }
        return db;
    }

    internal void AddPhase(PhaseRecord phase)
    {
        lock (_gate)
        {
            var table = $"phase_{phase.Index + 1}";
            var columns = UniqueColumns(phase.Channels.Select(c => string.IsNullOrEmpty(c.Unit) ? c.Label : $"{c.Label} ({c.Unit})"));
            using var tx = _connection.BeginTransaction();
            Execute(_connection, $"CREATE TABLE {Quote(table)} (time TEXT NOT NULL, unix_time REAL NOT NULL, elapsed_s REAL NOT NULL{string.Concat(columns.Select(c => $", {Quote(c)} REAL"))})", tx);
            Execute(_connection, """
                INSERT INTO phases (idx, name, type_key, type_name, description, started, outcome, sample_table)
                VALUES ($idx, $name, $typeKey, $typeName, $description, $started, $outcome, $table)
                """, tx,
                ("$idx", phase.Index), ("$name", phase.Name), ("$typeKey", phase.TypeKey), ("$typeName", phase.TypeName),
                ("$description", phase.Description), ("$started", Time(phase.StartedAt)), ("$outcome", phase.Outcome.ToString()),
                ("$table", table));
            for (var i = 0; i < phase.Channels.Count; i++)
            {
                var c = phase.Channels[i];
                Execute(_connection, "INSERT INTO channels VALUES ($phase, $ord, $key, $label, $unit, $column)", tx,
                    ("$phase", phase.Index), ("$ord", i), ("$key", c.Key), ("$label", c.Label), ("$unit", c.Unit), ("$column", columns[i]));
            }
            WriteSettings(phase.Index, phase.Settings, tx);
            tx.Commit();
            _sampleTables[phase.Index] = (table, columns.Count);
            _summaryWritten[phase.Index] = DateTime.UtcNow;
        }
    }

    internal void AddSample(PhaseRecord phase, DateTimeOffset time, double elapsedSeconds, IReadOnlyList<double?> values)
    {
        lock (_gate)
        {
            var (table, count) = _sampleTables[phase.Index];
            using var command = _connection.CreateCommand();
            command.CommandText = $"INSERT INTO {Quote(table)} VALUES ($time, $unix, $elapsed{string.Concat(Enumerable.Range(0, count).Select(i => $", $v{i}"))})";
            command.Parameters.AddWithValue("$time", time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", Inv));
            command.Parameters.AddWithValue("$unix", time.ToUnixTimeMilliseconds() / 1000.0);
            command.Parameters.AddWithValue("$elapsed", Math.Round(elapsedSeconds, 3));
            for (var i = 0; i < count; i++)
                command.Parameters.AddWithValue($"$v{i}", i < values.Count && values[i] is { } v ? v : DBNull.Value);
            command.ExecuteNonQuery();

            // Results change with every reading; saving them every half minute (and when the phase
            // ends) is plenty to survive a crash.
            if (DateTime.UtcNow - _summaryWritten.GetValueOrDefault(phase.Index) > TimeSpan.FromSeconds(30))
                UpdatePhaseLocked(phase);
        }
    }

    // Many readings in one transaction (importing a CSV-era run).
    internal void AddSamples(PhaseRecord phase, IEnumerable<(DateTimeOffset Time, double Elapsed, IReadOnlyList<double?> Values)> rows)
    {
        lock (_gate)
        {
            var (table, count) = _sampleTables[phase.Index];
            using var tx = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = $"INSERT INTO {Quote(table)} VALUES ($time, $unix, $elapsed{string.Concat(Enumerable.Range(0, count).Select(i => $", $v{i}"))})";
            foreach (var (time, elapsed, values) in rows)
            {
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$time", time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", Inv));
                command.Parameters.AddWithValue("$unix", time.ToUnixTimeMilliseconds() / 1000.0);
                command.Parameters.AddWithValue("$elapsed", Math.Round(elapsed, 3));
                for (var i = 0; i < count; i++)
                    command.Parameters.AddWithValue($"$v{i}", i < values.Count && values[i] is { } v ? v : DBNull.Value);
                command.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    // Phase end, results and reading count.
    internal void UpdatePhase(PhaseRecord phase)
    {
        lock (_gate)
            UpdatePhaseLocked(phase);
    }

    private void UpdatePhaseLocked(PhaseRecord phase)
    {
        using var tx = _connection.BeginTransaction();
        Execute(_connection, "UPDATE phases SET ended = $ended, outcome = $outcome, end_reason = $reason, readings = $readings WHERE idx = $idx", tx,
            ("$ended", phase.EndedAt is { } e ? Time(e) : null), ("$outcome", phase.Outcome.ToString()),
            ("$reason", phase.EndReason), ("$readings", phase.SampleCount), ("$idx", phase.Index));
        Execute(_connection, "DELETE FROM summary WHERE phase = $phase", tx, ("$phase", phase.Index));
        var summary = phase.Summary;
        for (var i = 0; i < summary.Count; i++)
            InsertValue("summary", phase.Index, i, summary[i], tx);
        Execute(_connection, "DELETE FROM result_tables WHERE phase = $phase", tx, ("$phase", phase.Index));
        var tables = phase.Tables;
        for (var i = 0; i < tables.Count; i++)
            Execute(_connection, "INSERT INTO result_tables VALUES ($phase, $ord, $key, $title, $json)", tx,
                ("$phase", phase.Index), ("$ord", i), ("$key", tables[i].Key), ("$title", tables[i].Title),
                ("$json", ProgrammeJson.Serialize(tables[i])));
        tx.Commit();
        _summaryWritten[phase.Index] = DateTime.UtcNow;
    }

    internal void AddEvent(RunEvent e)
    {
        lock (_gate)
            Execute(_connection, "INSERT INTO events VALUES ($time, $error, $message)",
                ("$time", Time(e.Time)), ("$error", e.IsError ? 1 : 0), ("$message", e.Message));
    }

    internal void Finish(ProgrammeRun run)
    {
        lock (_gate)
            Execute(_connection, "UPDATE run SET ended = $ended, state = $state, error = $error",
                ("$ended", run.EndedAt is { } e ? Time(e) : null), ("$state", run.State.ToString()), ("$error", run.Error));
    }

    private void WriteSettings(int? phase, IReadOnlyList<LabelledValue> values, SqliteTransaction? tx = null)
    {
        for (var i = 0; i < values.Count; i++)
            InsertValue("settings", phase, i, values[i], tx);
    }

    private void InsertValue(string table, int? phase, int ord, LabelledValue value, SqliteTransaction? tx) =>
        Execute(_connection, $"INSERT INTO {table} (phase, ord, label, text, number, unit) VALUES ($phase, $ord, $label, $text, $number, $unit)", tx,
            ("$phase", phase), ("$ord", ord), ("$label", value.Label), ("$text", value.Text), ("$number", value.Number), ("$unit", value.Unit));

    // Once the run is over nothing writes to it again: leave it as a single ordinary file (WAL
    // checkpointed in, no -wal/-shm beside it, which readers would otherwise keep recreating).
    public void Dispose()
    {
        lock (_gate)
        {
            try
            {
                Execute(_connection, "PRAGMA journal_mode=DELETE;");
            }
            catch (SqliteException)
            {
                // Busy (a download reading it): stays in WAL mode, which is still a valid database.
            }
            _connection.Dispose();
        }
    }

    // ------------------------------------------------------------------ reading

    public static StoredRun Load(string path)
    {
        using var c = OpenRead(path);
        StoredRun run;
        using (var r = Query(c, "SELECT id, name, description, template_key, started, ended, state, error, sample_interval_s, first_reading_delay_s, programme_json FROM run"))
        {
            if (!r.Read())
                throw new InvalidDataException("The run table is empty.");
            run = new StoredRun
            {
                Id = Guid.Parse(r.GetString(0)),
                Name = r.GetString(1),
                Description = r.IsDBNull(2) ? null : r.GetString(2),
                TemplateKey = r.GetString(3),
                Started = ParseTime(r.GetString(4)),
                Ended = r.IsDBNull(5) ? null : ParseTime(r.GetString(5)),
                State = Enum.Parse<RunState>(r.GetString(6)),
                Error = r.IsDBNull(7) ? null : r.GetString(7),
                SampleIntervalSeconds = r.IsDBNull(8) ? 0 : r.GetDouble(8),
                FirstReadingDelaySeconds = r.IsDBNull(9) ? 0 : r.GetDouble(9),
                ProgrammeJson = r.GetString(10),
            };
        }

        var settings = ReadValues(c, "settings");
        var summaries = ReadValues(c, "summary");
        var tables = ReadTables(c);
        var channels = new Dictionary<int, List<StoredChannel>>();
        using (var r = Query(c, "SELECT phase, key, label, unit, column_name FROM channels ORDER BY phase, ord"))
            while (r.Read())
                (channels.TryGetValue(r.GetInt32(0), out var list) ? list : channels[r.GetInt32(0)] = [])
                    .Add(new StoredChannel(r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));

        using (var r = Query(c, "SELECT idx, name, type_key, type_name, description, started, ended, outcome, end_reason, readings, sample_table FROM phases ORDER BY idx"))
            while (r.Read())
            {
                var idx = r.GetInt32(0);
                run.Phases.Add(new StoredPhase
                {
                    Index = idx,
                    Name = r.GetString(1),
                    TypeKey = r.GetString(2),
                    TypeName = r.GetString(3),
                    Description = r.IsDBNull(4) ? "" : r.GetString(4),
                    Started = ParseTime(r.GetString(5)),
                    Ended = r.IsDBNull(6) ? null : ParseTime(r.GetString(6)),
                    Outcome = Enum.Parse<PhaseOutcome>(r.GetString(7)),
                    EndReason = r.IsDBNull(8) ? null : r.GetString(8),
                    Readings = CountRows(c, r.GetString(10)),
                    SampleTable = r.GetString(10),
                    Channels = channels.GetValueOrDefault(idx) ?? [],
                    Settings = settings.GetValueOrDefault(idx) ?? [],
                    Summary = summaries.GetValueOrDefault(idx) ?? [],
                    Tables = tables.GetValueOrDefault(idx) ?? [],
                });
            }
        run.Settings = settings.GetValueOrDefault(-1) ?? [];
        run.Instruments = ReadInstruments(c);

        using (var r = Query(c, "SELECT time, is_error, message FROM events ORDER BY rowid"))
            while (r.Read())
                run.Events.Add(new RunEvent(ParseTime(r.GetString(0)), r.GetString(2), r.GetInt32(1) != 0));
        return run;
    }

    // A phase's readings: (unix time, elapsed seconds, one value per channel).
    public static IEnumerable<(double Unix, double Elapsed, double?[] Values)> ReadSamples(string path, StoredPhase phase)
    {
        using var c = OpenRead(path);
        var columns = string.Concat(phase.Channels.Select(ch => ", " + Quote(ch.Column)));
        using var r = Query(c, $"SELECT unix_time, elapsed_s{columns} FROM {Quote(phase.SampleTable)} ORDER BY rowid");
        while (r.Read())
        {
            var values = new double?[phase.Channels.Count];
            for (var i = 0; i < values.Length; i++)
                values[i] = r.IsDBNull(i + 2) ? null : r.GetDouble(i + 2);
            yield return (r.GetDouble(0), r.GetDouble(1), values);
        }
    }

    // Fills a loaded phase's channels (for the graphs).
    internal static void LoadSamples(string path, PhaseRecord phase)
    {
        var stored = Load(path).Phases.FirstOrDefault(p => p.Index == phase.Index);
        if (stored is null)
            return;
        foreach (var channel in phase.Channels)
            channel.Clear();
        foreach (var (unix, _, values) in ReadSamples(path, stored))
            for (var i = 0; i < phase.Channels.Count && i < values.Length; i++)
                phase.Channels[i].Add(unix, values[i]);
    }

    // A consistent stand-alone copy, safe to take while the run is still writing.
    public static void Backup(string path, string destination)
    {
        using var source = OpenRead(path);
        using (var target = new SqliteConnection(ConnectionString(destination, SqliteOpenMode.ReadWriteCreate)))
        {
            target.Open();
            source.BackupDatabase(target);
            Execute(target, "PRAGMA journal_mode=DELETE;");
        }
    }

    // A run that was still "Running" in its file when the app started was cut off by a crash or
    // power cut (a normal shutdown stops it first).
    internal static void MarkInterrupted(string path, DateTimeOffset at, string error)
    {
        using var c = new SqliteConnection(ConnectionString(path, SqliteOpenMode.ReadWrite));
        c.Open();
        Execute(c, "UPDATE run SET state = $state, ended = COALESCE(ended, $ended), error = $error",
            ("$state", RunState.Failed.ToString()), ("$ended", Time(at)), ("$error", error));
        Execute(c, "UPDATE phases SET outcome = $outcome, ended = COALESCE(ended, $ended), end_reason = COALESCE(end_reason, $error) WHERE outcome = $running",
            ("$outcome", PhaseOutcome.Failed.ToString()), ("$ended", Time(at)), ("$error", error), ("$running", PhaseOutcome.Running.ToString()));
        Execute(c, "PRAGMA journal_mode=DELETE;");
    }

    // Time of the last reading or event, for when a run was cut off.
    internal static DateTimeOffset? LastActivity(string path)
    {
        var run = Load(path);
        DateTimeOffset? last = run.Events.Count > 0 ? run.Events[^1].Time : null;
        using var c = OpenRead(path);
        foreach (var phase in run.Phases)
        {
            using var r = Query(c, $"SELECT MAX(unix_time) FROM {Quote(phase.SampleTable)}");
            if (r.Read() && !r.IsDBNull(0))
            {
                var t = DateTimeOffset.FromUnixTimeMilliseconds((long)(r.GetDouble(0) * 1000)).ToLocalTime();
                if (last is null || t > last)
                    last = t;
            }
        }
        return last;
    }

    // The readings actually stored (the count in the phases table is only saved now and then).
    private static int CountRows(SqliteConnection c, string table)
    {
        using var r = Query(c, $"SELECT COUNT(*) FROM {Quote(table)}");
        return r.Read() ? r.GetInt32(0) : 0;
    }

    private static Dictionary<int, List<LabelledValue>> ReadValues(SqliteConnection c, string table)
    {
        var result = new Dictionary<int, List<LabelledValue>>();
        using var r = Query(c, $"SELECT phase, label, text, number, unit FROM {table} ORDER BY phase, ord");
        while (r.Read())
        {
            var phase = r.IsDBNull(0) ? -1 : r.GetInt32(0);
            (result.TryGetValue(phase, out var list) ? list : result[phase] = []).Add(new LabelledValue(
                r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetDouble(3), r.IsDBNull(4) ? null : r.GetString(4)));
        }
        return result;
    }

    // Runs from before schema 3 have no instruments table.
    private static List<RunInstrument> ReadInstruments(SqliteConnection c)
    {
        var result = new List<RunInstrument>();
        using (var check = Query(c, "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'instruments'"))
            if (!check.Read())
                return result;
        using var r = Query(c, "SELECT nickname, model, serial, idn, adapter, bus, pad, address, identified_by FROM instruments ORDER BY ord");
        while (r.Read())
            result.Add(new RunInstrument(r.IsDBNull(0) ? null : r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetString(8)));
        return result;
    }

    // Runs from before schema 2 have no result_tables.
    private static Dictionary<int, List<ResultTable>> ReadTables(SqliteConnection c)
    {
        var result = new Dictionary<int, List<ResultTable>>();
        using (var check = Query(c, "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'result_tables'"))
            if (!check.Read())
                return result;
        using var r = Query(c, "SELECT phase, json FROM result_tables ORDER BY phase, ord");
        while (r.Read())
            if (ProgrammeJson.Deserialize<ResultTable>(r.GetString(1)) is { } table)
                (result.TryGetValue(r.GetInt32(0), out var list) ? list : result[r.GetInt32(0)] = []).Add(table);
        return result;
    }

    // ------------------------------------------------------------------ helpers

    private static SqliteConnection OpenRead(string path)
    {
        var c = new SqliteConnection(ConnectionString(path, SqliteOpenMode.ReadOnly));
        c.Open();
        return c;
    }

    private static string Time(DateTimeOffset t) => t.ToString("o", Inv);

    private static DateTimeOffset ParseTime(string s) => DateTimeOffset.Parse(s, Inv, DateTimeStyles.RoundtripKind);

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    private static List<string> UniqueColumns(IEnumerable<string> names)
    {
        var reserved = new HashSet<string>(["time", "unix_time", "elapsed_s"], StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var name in names)
        {
            var candidate = string.IsNullOrWhiteSpace(name) ? "value" : name.Trim();
            var unique = candidate;
            for (var n = 2; !reserved.Add(unique); n++)
                unique = $"{candidate} {n}";
            result.Add(unique);
        }
        return result;
    }

    private static SqliteDataReader Query(SqliteConnection c, string sql)
    {
        var command = c.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteReader(System.Data.CommandBehavior.Default);
    }

    private static void Execute(SqliteConnection c, string sql, params (string Name, object? Value)[] parameters) =>
        Execute(c, sql, null, parameters);

    private static void Execute(SqliteConnection c, string sql, SqliteTransaction? tx, params (string Name, object? Value)[] parameters)
    {
        using var command = c.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }
}

// One instrument a run used, as it was when the run started: its name, what it said it was
// (*IDN?, which includes the firmware version), and where it was. IdentifiedBy: how it was known
// to be that instrument ("serial number", "confirmed", "unconfirmed", "unnamed").
public sealed record RunInstrument(string? Nickname, string Model, string? Serial, string? Idn, string? Adapter, int Bus, int Pad, int Address, string IdentifiedBy);

public sealed class StoredRun
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required string TemplateKey { get; init; }
    public DateTimeOffset Started { get; init; }
    public DateTimeOffset? Ended { get; init; }
    public RunState State { get; init; }
    public string? Error { get; init; }
    public double SampleIntervalSeconds { get; init; }
    public double FirstReadingDelaySeconds { get; init; }
    public required string ProgrammeJson { get; init; }
    public List<LabelledValue> Settings { get; set; } = [];
    public List<RunInstrument> Instruments { get; set; } = [];
    public List<StoredPhase> Phases { get; } = [];
    public List<RunEvent> Events { get; } = [];
}

public sealed class StoredPhase
{
    public int Index { get; init; }
    public required string Name { get; init; }
    public required string TypeKey { get; init; }
    public required string TypeName { get; init; }
    public required string Description { get; init; }
    public DateTimeOffset Started { get; init; }
    public DateTimeOffset? Ended { get; init; }
    public PhaseOutcome Outcome { get; init; }
    public string? EndReason { get; init; }
    public int Readings { get; init; }
    public required string SampleTable { get; init; }
    public required List<StoredChannel> Channels { get; init; }
    public required List<LabelledValue> Settings { get; init; }
    public required List<LabelledValue> Summary { get; init; }
    public List<ResultTable> Tables { get; init; } = [];
}

public sealed record StoredChannel(string Key, string Label, string Unit, string Column);
