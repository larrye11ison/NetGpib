namespace NetGpib.Core.Programmes;

public enum RunState
{
    Running,
    Completed,
    Stopped,
    Failed,
}

public enum PhaseOutcome
{
    Running,
    Completed,
    Skipped,
    Stopped,
    Failed,
}

public sealed record RunEvent(DateTimeOffset Time, string Message, bool IsError);

// One execution of a programme. Lives in ProgrammeRunner (a singleton), not in a browser
// session, so a test keeps running - and keeps its data - when the page is closed. Readers on
// other threads (the UI) get snapshots; Changed fires on every reading and state change.
public sealed class ProgrammeRun
{
    private readonly object _gate = new();
    private readonly List<PhaseRecord> _phases = new();
    private readonly List<RunEvent> _events = new();
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _phaseCts;

    internal ProgrammeRun(ProgrammeDefinition definition, ProgrammeTemplate template, string directory)
    {
        Definition = definition;
        Template = template;
        Directory = directory;
        TotalPhases = definition.Phases.Count(p => p.Enabled);
    }

    public Guid Id { get; } = Guid.NewGuid();

    // Snapshot of the programme as it was when started.
    public ProgrammeDefinition Definition { get; }
    public ProgrammeTemplate Template { get; }

    // Where the CSV files and event log go.
    public string Directory { get; }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public DateTimeOffset? EndedAt { get; private set; }
    public RunState State { get; private set; } = RunState.Running;
    public string? Error { get; private set; }
    public int TotalPhases { get; }
    public bool StopRequested => _stop.IsCancellationRequested;

    public event Action? Changed;

    public IReadOnlyList<PhaseRecord> Phases
    {
        get { lock (_gate) return _phases.ToList(); }
    }

    public IReadOnlyList<RunEvent> Events
    {
        get { lock (_gate) return _events.ToList(); }
    }

    public PhaseRecord? CurrentPhase
    {
        get { lock (_gate) return _phases.LastOrDefault(p => p.Outcome == PhaseOutcome.Running); }
    }

    public bool UsesAddress(int address) =>
        State == RunState.Running && Definition.UsedInstruments().Any(i => i.Address == address);

    public void Stop() => _stop.Cancel();

    // Ends the current phase early and moves on to the next.
    public void SkipPhase()
    {
        lock (_gate)
            _phaseCts?.Cancel();
    }

    internal CancellationToken StopToken => _stop.Token;

    internal CancellationTokenSource BeginPhaseScope()
    {
        lock (_gate)
            return _phaseCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
    }

    internal PhaseRecord AddPhase(PhaseRecord phase)
    {
        lock (_gate)
            _phases.Add(phase);
        RaiseChanged();
        return phase;
    }

    internal void Log(string message, bool isError = false)
    {
        var e = new RunEvent(DateTimeOffset.Now, message, isError);
        lock (_gate)
            _events.Add(e);
        try
        {
            File.AppendAllText(Path.Combine(Directory, "events.log"), $"{e.Time:yyyy-MM-dd HH:mm:ss}  {(isError ? "ERROR " : "")}{message}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
        RaiseChanged();
    }

    internal void Finish(RunState state, string? error = null)
    {
        Error = error;
        EndedAt = DateTimeOffset.Now;
        State = state;
        RaiseChanged();
    }

    internal void RaiseChanged() => Changed?.Invoke();
}

public sealed class PhaseRecord
{
    private readonly object _gate = new();
    private readonly List<(string Label, string Value)> _summary = new();

    internal PhaseRecord(int index, string name, string typeName, IReadOnlyList<PhaseChannel> channels, string csvFileName)
    {
        Index = index;
        Name = name;
        TypeName = typeName;
        Channels = channels;
        CsvFileName = csvFileName;
    }

    // 0-based position among the phases that actually ran.
    public int Index { get; }
    public string Name { get; }
    public string TypeName { get; }
    public IReadOnlyList<PhaseChannel> Channels { get; }
    public string CsvFileName { get; }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public DateTimeOffset? EndedAt { get; private set; }
    public PhaseOutcome Outcome { get; private set; } = PhaseOutcome.Running;
    public string? EndReason { get; private set; }

    public string? Status { get; internal set; }
    public double? Progress { get; internal set; }
    public int SampleCount { get; internal set; }

    public IReadOnlyList<(string Label, string Value)> Summary
    {
        get { lock (_gate) return _summary.ToList(); }
    }

    internal void SetSummary(string label, string value)
    {
        lock (_gate)
        {
            var i = _summary.FindIndex(s => s.Label == label);
            if (i >= 0)
                _summary[i] = (label, value);
            else
                _summary.Add((label, value));
        }
    }

    internal void End(PhaseOutcome outcome, string? reason)
    {
        EndReason = reason;
        EndedAt = DateTimeOffset.Now;
        Outcome = outcome;
    }
}

// One measured quantity's readings within a phase.
public sealed class PhaseChannel(string key, string label, string unit, int color)
{
    private readonly object _gate = new();
    private readonly List<double> _t = new();
    private readonly List<double?> _v = new();

    public string Key { get; } = key;
    public string Label { get; } = label;
    public string Unit { get; } = unit;
    public int Color { get; } = color;

    public int Count
    {
        get { lock (_gate) return _t.Count; }
    }

    public double? Latest
    {
        get { lock (_gate) return _v.Count > 0 ? _v[^1] : null; }
    }

    // t in unix seconds; value null = no number (overload).
    internal void Add(double t, double? value)
    {
        lock (_gate)
        {
            _t.Add(t);
            _v.Add(value);
        }
    }

    // Copies readings from index `from` on; returns the new count.
    public int CopyFrom(int from, List<double> times, List<double?> values)
    {
        lock (_gate)
        {
            for (var i = from; i < _t.Count; i++)
            {
                times.Add(_t[i]);
                values.Add(_v[i]);
            }
            return _t.Count;
        }
    }
}
