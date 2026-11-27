namespace NetGpib.Web.Components.Graph;

// Every reading the bench has taken, for the graph and the downloads. One for the whole app
// (shared by every browser and tab) and saved to disk (MeasurementStore), so a page reload, a
// second tab or a restart of the service (a deploy) keeps the history.
//
// A series is one (instrument, channel, unit) - e.g. "66332A · Current · A". Changing a meter's
// function starts a new series rather than mixing volts and ohms on one line.
//
// Readings are recorded by the instrument cards while their readback runs; when several tabs
// show the same instrument each reading arrives once per tab, and only the first is kept
// (readings carry the time the instrument's stream received them).
//
// Glitches: each reading is checked against the recent ones (GlitchDetector); one far outside
// them is marked, not removed. The graph can hide marked readings and the downloads can leave
// them out, but they stay recorded, with what the instrument actually sent.
//
// Memory holds the newest MaxPointsPerSeries readings of each series for the graph; the file
// keeps everything (down to the retention setting) for the downloads.
public sealed class MeasurementLog : IDisposable
{
    // ~2.4 MB per series; about 4½ hours at 12 readings/s. Oldest points go first.
    public const int MaxPointsPerSeries = 200_000;

    // Glitches listed per series (the newest), for the graph's note.
    private const int GlitchesKept = 20;

    private readonly object _gate = new();
    private readonly List<GraphSource> _sources = new();
    private readonly List<GraphSeries> _series = new();
    private readonly MeasurementStore? _store;
    private readonly List<MeasurementStore.Op> _pending = new();
    private readonly Timer? _flushTimer;
    private int _nextColor;
    private long _nextSeriesId = 1;

    public MeasurementLog(MeasurementStore? store)
    {
        _store = store;
        if (store is null)
            return;

        var loaded = store.Load(MaxPointsPerSeries);
        Retention = loaded.Retention;
        HideGlitches = loaded.HideGlitches;
        foreach (var source in loaded.Sources)
            _sources.Add(new GraphSource(source.Address) { Name = source.Name, Order = source.Order });
        foreach (var s in loaded.Series)
        {
            var series = new GraphSeries(s.Id, s.Address, s.Instrument, s.Channel, s.Unit, s.Color, s.Order);
            foreach (var p in s.Points)
                series.Load(p.Time, p.Value, p.Glitch, p.Raw, GlitchesKept);
            _series.Add(series);
            _nextColor = Math.Max(_nextColor, s.Color + 1);
            _nextSeriesId = Math.Max(_nextSeriesId, s.Id + 1);
        }
        _flushTimer = new Timer(_ => Flush(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    // null = keep everything.
    public TimeSpan? Retention { get; private set; }

    // Leave glitches off the graph (and out of the downloads by default).
    public bool HideGlitches { get; private set; } = true;

    // Bumped when readings already sent to a graph change: a glitch turned out to be the start
    // of a real change in the input, or HideGlitches was switched. Graphs then reload.
    public long Revision { get; private set; }

    // Raised (outside the lock) when the set of sources or series changes, or Revision does -
    // not per reading.
    public event Action? StructureChanged;

    public IReadOnlyList<GraphSource> Sources
    {
        get { lock (_gate) return _sources.OrderBy(s => s.Order).ToList(); }
    }

    public IReadOnlyList<GraphSeries> AllSeries
    {
        get { lock (_gate) return _series.OrderBy(s => s.Order).ToList(); }
    }

    public IReadOnlyList<GraphSeries> SeriesFor(int address)
    {
        lock (_gate) return _series.Where(s => s.Address == address).ToList();
    }

    // An instrument card appeared: remember its name, so it can be listed before it has readings.
    public void NameSource(int address, string name)
    {
        lock (_gate)
        {
            var existing = _sources.FirstOrDefault(s => s.Address == address);
            if (existing is not null && existing.Name == name)
                return;
            if (existing is not null)
                existing.Name = name;
            else
            {
                existing = new GraphSource(address) { Name = name, Order = _sources.Count == 0 ? 0 : _sources.Max(s => s.Order) + 1 };
                _sources.Add(existing);
            }
            _pending.Add(new MeasurementStore.SetSource(address, name, existing.Order));
        }
        StructureChanged?.Invoke();
    }

    // value null = no number for this reading (overload, under-range): drawn as a gap. raw is
    // what the instrument sent, kept for glitches.
    public void Record(int address, string instrument, string channel, string unit, DateTimeOffset time, double? value, string? raw = null)
    {
        var t = time.ToUnixTimeMilliseconds() / 1000.0;
        var created = false;
        var revised = false;
        lock (_gate)
        {
            var series = _series.FirstOrDefault(s => s.Address == address && s.Channel == channel && s.Unit == unit);
            if (series is null)
            {
                series = new GraphSeries(_nextSeriesId++, address, instrument, channel, unit, _nextColor++,
                    _series.Count == 0 ? 0 : _series.Max(s => s.Order) + 1);
                _series.Add(series);
                _pending.Add(new MeasurementStore.AddSeries(series.Id, address, instrument, channel, unit, series.Color, series.Order));
                created = true;
            }

            // The same reading from another tab (or out of order): already recorded.
            if (series.LastTime is { } last && t <= last)
                return;

            var v = value is { } x && double.IsFinite(x) ? x : (double?)null;
            var (glitch, confirmed) = series.Append(t, v, raw, GlitchesKept);
            _pending.Add(new MeasurementStore.AddPoint(series.Id, t, v, glitch, glitch ? raw : null));
            foreach (var earlier in confirmed)
                _pending.Add(new MeasurementStore.Unflag(series.Id, earlier));
            if (confirmed.Count > 0 && HideGlitches)
            {
                Revision++;
                revised = true;
            }

            if (series.Count > MaxPointsPerSeries)
                series.TrimToCount(MaxPointsPerSeries);
            if (Retention is { } r)
                series.TrimBefore(t - r.TotalSeconds);
        }
        if (created || revised)
            StructureChanged?.Invoke();
    }

    public void SetRetention(TimeSpan? retention)
    {
        lock (_gate)
        {
            Retention = retention;
            _pending.Add(new MeasurementStore.SetSetting(MeasurementStore.RetentionKey,
                retention?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            TrimLocked();
        }
        StructureChanged?.Invoke();
    }

    public void SetHideGlitches(bool hide)
    {
        lock (_gate)
        {
            if (HideGlitches == hide)
                return;
            HideGlitches = hide;
            Revision++;
            _pending.Add(new MeasurementStore.SetSetting(MeasurementStore.HideGlitchesKey, hide ? "1" : "0"));
        }
        StructureChanged?.Invoke();
    }

    // Also applies retention to series that have stopped receiving readings.
    public void TrimNow()
    {
        lock (_gate)
            TrimLocked();
    }

    public void Clear()
    {
        lock (_gate)
        {
            _series.Clear();
            _pending.Add(new MeasurementStore.ClearAll());
        }
        StructureChanged?.Invoke();
    }

    // Copies points appended after `afterSeq` (a value from GraphSeries.TotalAppended), or
    // everything still held if those have been trimmed away, leaving out glitches if they're
    // hidden. Returns the new sequence number.
    public long CopySince(GraphSeries series, long afterSeq, List<double> times, List<double?> values)
    {
        lock (_gate)
            return series.CopySince(afterSeq, times, values, HideGlitches);
    }

    public IReadOnlyList<Glitch> GlitchesOf(GraphSeries series)
    {
        lock (_gate)
            return series.Glitches.ToList();
    }

    // Writes recorded readings to the file (every second anyway; the downloads call it first).
    public void Flush()
    {
        if (_store is null)
            return;
        List<MeasurementStore.Op> ops;
        lock (_gate)
        {
            if (_pending.Count == 0)
                return;
            ops = [.. _pending];
            _pending.Clear();
        }
        try
        {
            _store.Apply(ops);
        }
        catch (Exception ex)
        {
            // Keep recording in memory; the next flush tries again with these first.
            Console.Error.WriteLine($"Couldn't save readings: {ex.Message}");
            lock (_gate)
                _pending.InsertRange(0, ops);
        }
    }

    private void TrimLocked()
    {
        if (Retention is not { } r)
            return;
        var cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - r.TotalSeconds;
        foreach (var s in _series)
            s.TrimBefore(cutoff);
        _pending.Add(new MeasurementStore.TrimBefore(cutoff));
    }

    public void Dispose()
    {
        _flushTimer?.Dispose();
        Flush();
        _store?.Dispose();
    }
}

public sealed class GraphSource(int address)
{
    public int Address { get; } = address;
    public required string Name { get; set; }
    public int Order { get; init; }
}

// A reading marked as a glitch: when, the value, and what the instrument sent.
public sealed record Glitch(double Time, double Value, string? Raw);

public sealed class GraphSeries(long id, int address, string instrument, string channel, string unit, int color, int order)
{
    // Append-only lists with a moving head, so trimming the oldest points and copying the
    // newest ones are both cheap; the dead prefix is compacted away now and then. Values are
    // NaN for a gap.
    private readonly List<double> _t = new();
    private readonly List<double> _v = new();
    private readonly List<bool> _glitch = new();
    private readonly GlitchDetector _detector = new();
    private readonly List<Glitch> _glitches = new();
    private int _head;

    public long Id { get; } = id;
    public int Address { get; } = address;
    public string Instrument { get; } = instrument;
    public string Channel { get; } = channel;
    public string Unit { get; } = unit;
    public int Color { get; } = color;
    public int Order { get; } = order;
    public string Key { get; } = $"{address}|{channel}|{unit}";

    // Total ever appended; the sequence number of the newest point.
    public long TotalAppended { get; private set; }

    public int Count => _t.Count - _head;

    public double? LastTime => _t.Count > _head ? _t[^1] : null;

    // The newest glitches, oldest first.
    internal IReadOnlyList<Glitch> Glitches => _glitches;

    // Returns whether this reading is a glitch, and the times of earlier ones that turned out
    // to be the start of a real change (no longer glitches).
    internal (bool Glitch, IReadOnlyList<double> Confirmed) Append(double t, double? v, string? raw, int glitchesKept)
    {
        var (glitch, confirmed) = v is { } x ? _detector.Check(t, x) : (false, []);
        Add(t, v, glitch);
        if (glitch)
        {
            _glitches.Add(new Glitch(t, v!.Value, raw));
            if (_glitches.Count > glitchesKept)
                _glitches.RemoveAt(0);
        }
        foreach (var earlier in confirmed)
        {
            _glitches.RemoveAll(g => g.Time == earlier);
            var i = _t.LastIndexOf(earlier);
            if (i >= _head)
                _glitch[i] = false;
        }
        return (glitch, confirmed);
    }

    // A point from the file at startup.
    internal void Load(double t, double? v, bool glitch, string? raw, int glitchesKept)
    {
        Add(t, v, glitch);
        if (glitch && v is { } x)
        {
            _glitches.Add(new Glitch(t, x, raw));
            if (_glitches.Count > glitchesKept)
                _glitches.RemoveAt(0);
        }
        else if (v is { } y)
            _detector.Seed(y);
    }

    private void Add(double t, double? v, bool glitch)
    {
        _t.Add(t);
        _v.Add(v ?? double.NaN);
        _glitch.Add(glitch);
        TotalAppended++;
    }

    internal void TrimToCount(int max)
    {
        if (Count > max)
            Advance(Count - max);
    }

    internal void TrimBefore(double cutoff)
    {
        var n = 0;
        while (_head + n < _t.Count && _t[_head + n] < cutoff)
            n++;
        Advance(n);
        _glitches.RemoveAll(g => g.Time < cutoff);
    }

    internal long CopySince(long afterSeq, List<double> times, List<double?> values, bool hideGlitches)
    {
        var newCount = (int)Math.Min(TotalAppended - afterSeq, Count);
        var start = _t.Count - newCount;
        for (var i = start; i < _t.Count; i++)
        {
            if (hideGlitches && _glitch[i])
                continue;
            times.Add(_t[i]);
            values.Add(double.IsNaN(_v[i]) ? null : _v[i]);
        }
        return TotalAppended;
    }

    private void Advance(int n)
    {
        if (n <= 0)
            return;
        _head += n;
        if (_head >= 4096 && _head >= Count)
        {
            _t.RemoveRange(0, _head);
            _v.RemoveRange(0, _head);
            _glitch.RemoveRange(0, _head);
            _head = 0;
        }
    }
}
