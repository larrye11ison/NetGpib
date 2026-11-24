namespace NetGpib.Web.Components.Graph;

// Every reading taken in this browser session (Blazor circuit), for the graph. Registered as
// scoped, so it lives as long as the circuit: navigating between the bench and an instrument
// page keeps the history.
//
// A series is one (instrument, channel, unit) - e.g. "66332A · Current · A". Changing a meter's
// function starts a new series rather than mixing volts and ohms on one line.
//
// Readings are recorded whenever an instrument's readback runs, whether or not the graph is
// shown, so ticking an instrument shows its history. Memory is bounded by the retention window
// and a hard per-series cap.
public sealed class MeasurementLog
{
    // ~3 MB per series; about 9 hours at 6 readings/s. Oldest points go first.
    public const int MaxPointsPerSeries = 200_000;

    private readonly object _gate = new();
    private readonly List<GraphSource> _sources = new();
    private readonly List<GraphSeries> _series = new();
    private int _nextColor;

    // Graph UI state, kept here so it survives navigating between pages. Opt-in: nothing is
    // shown or plotted until the user asks.
    public bool GraphVisible { get; set; }
    public HashSet<int> Plotted { get; } = new();

    // null = keep everything.
    public TimeSpan? Retention { get; private set; }

    // Raised (outside the lock) when the set of sources or series changes - not per reading.
    public event Action? StructureChanged;

    public IReadOnlyList<GraphSource> Sources
    {
        get { lock (_gate) return _sources.OrderBy(s => s.Order).ToList(); }
    }

    public IReadOnlyList<GraphSeries> SeriesFor(int address)
    {
        lock (_gate) return _series.Where(s => s.Address == address).ToList();
    }

    // Called by an instrument card when it appears on the page, so it can be listed in the
    // graph's checklist before it has produced any readings.
    public void RegisterSource(int address, string name)
    {
        lock (_gate)
        {
            var existing = _sources.FirstOrDefault(s => s.Address == address);
            if (existing is not null)
            {
                existing.Name = name;
                existing.Present = true;
            }
            else
            {
                _sources.Add(new GraphSource(address) { Name = name, Present = true, Order = _sources.Count });
            }
        }
        StructureChanged?.Invoke();
    }

    // The card left the page. Its data is kept (it may come back, e.g. bench -> its own page).
    public void UnregisterSource(int address)
    {
        lock (_gate)
        {
            if (_sources.FirstOrDefault(s => s.Address == address) is { } s)
                s.Present = false;
        }
        StructureChanged?.Invoke();
    }

    // value null = no number for this reading (overload, under-range): drawn as a gap.
    public void Record(int address, string instrument, string channel, string unit, double? value)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        var created = false;
        lock (_gate)
        {
            var series = _series.FirstOrDefault(s => s.Address == address && s.Channel == channel && s.Unit == unit);
            if (series is null)
            {
                series = new GraphSeries(address, instrument, channel, unit, _nextColor++, _series.Count);
                _series.Add(series);
                created = true;
            }

            series.Append(now, value is { } v && double.IsFinite(v) ? v : null);
            if (series.Count > MaxPointsPerSeries)
                series.TrimToCount(MaxPointsPerSeries);
            if (Retention is { } r)
                series.TrimBefore(now - r.TotalSeconds);
        }
        if (created)
            StructureChanged?.Invoke();
    }

    public void SetRetention(TimeSpan? retention)
    {
        lock (_gate)
        {
            Retention = retention;
            if (retention is { } r)
                TrimAllLocked(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - r.TotalSeconds);
        }
        StructureChanged?.Invoke();
    }

    // Also applies retention to series that have stopped receiving readings.
    public void TrimNow()
    {
        lock (_gate)
        {
            if (Retention is { } r)
                TrimAllLocked(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - r.TotalSeconds);
        }
    }

    public void Clear()
    {
        lock (_gate)
            _series.Clear();
        StructureChanged?.Invoke();
    }

    // Copies points appended after `afterSeq` (a value from GraphSeries.TotalAppended), or
    // everything still held if those have been trimmed away. Returns the new sequence number.
    public long CopySince(GraphSeries series, long afterSeq, List<double> times, List<double?> values)
    {
        lock (_gate)
            return series.CopySince(afterSeq, times, values);
    }

    private void TrimAllLocked(double cutoff)
    {
        foreach (var s in _series)
            s.TrimBefore(cutoff);
    }
}

public sealed class GraphSource(int address)
{
    public int Address { get; } = address;
    public required string Name { get; set; }
    public bool Present { get; set; }
    public int Order { get; init; }
}

public sealed class GraphSeries(int address, string instrument, string channel, string unit, int color, int order)
{
    // Append-only lists with a moving head, so trimming the oldest points and copying the
    // newest ones are both cheap; the dead prefix is compacted away now and then.
    private readonly List<double> _t = new();
    private readonly List<double?> _v = new();
    private int _head;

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

    internal void Append(double t, double? v)
    {
        _t.Add(t);
        _v.Add(v);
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
    }

    internal long CopySince(long afterSeq, List<double> times, List<double?> values)
    {
        var newCount = (int)Math.Min(TotalAppended - afterSeq, Count);
        var start = _t.Count - newCount;
        for (var i = start; i < _t.Count; i++)
        {
            times.Add(_t[i]);
            values.Add(_v[i]);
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
            _head = 0;
        }
    }
}
