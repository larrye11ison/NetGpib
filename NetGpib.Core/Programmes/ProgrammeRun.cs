using System.Globalization;
using NetGpib.Core.Instruments.Catalog;
using NetGpib.Core.Programmes.Storage;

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

// A setting or result: how it reads ("0.9823 Ah") plus, when it's a number, the number and its
// unit so exports can keep it numeric.
public sealed record LabelledValue(string Label, string Text, double? Number = null, string? Unit = null)
{
    public static LabelledValue Of(string label, double value, string unit, string text) => new(label, text, value, unit);

    // Settings as they're actually used (auto values worked out), skipping ones that don't apply.
    public static IReadOnlyList<LabelledValue> FromSettings(ArgumentValues args) =>
        args.Definitions.Where(d => d.AppliesTo(args)).Select(d =>
        {
            double? number = d.Kind == ParameterKind.Number
                && double.TryParse(args[d.Key], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
            return new LabelledValue(d.Label, args.DisplayValue(d), number, number is null ? null : d.Unit);
        }).ToList();
}

// One execution of a programme. Lives in ProgrammeRunner (a singleton), not in a browser
// session, so a test keeps running - and keeps its data - when the page is closed. Readers on
// other threads (the UI) get snapshots; Changed fires on every reading and state change.
//
// Everything is also written to the run's database (run.db in its folder) as it happens; runs
// from before the app last started are loaded back from there.
public sealed class ProgrammeRun
{
    private readonly object _gate = new();
    private readonly List<PhaseRecord> _phases = new();
    private readonly List<RunEvent> _events = new();
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _phaseCts;
    private Task? _loadSamples;

    internal ProgrammeRun(Guid id, ProgrammeDefinition definition, ProgrammeTemplate template, string directory,
        DateTimeOffset startedAt)
    {
        Id = id;
        Definition = definition;
        Template = template;
        Directory = directory;
        StartedAt = startedAt;
        TotalPhases = definition.Phases.Count(p => p.Enabled);
    }

    public Guid Id { get; }

    // Snapshot of the programme as it was when started.
    public ProgrammeDefinition Definition { get; }
    public ProgrammeTemplate Template { get; }

    // The run's folder: run.db and a plain-text events.log.
    public string Directory { get; }
    public string DatabasePath => Path.Combine(Directory, RunDatabase.FileName);

    // Base name for downloads, e.g. "2026-11-24 232013 Battery test".
    public string DownloadName => Path.GetFileName(Directory);

    public DateTimeOffset StartedAt { get; }
    public DateTimeOffset? EndedAt { get; private set; }
    public RunState State { get; private set; } = RunState.Running;
    public string? Error { get; private set; }
    public int TotalPhases { get; internal set; }
    public bool StopRequested => _stop.IsCancellationRequested;

    // Settings as they were worked out when the run started (auto values resolved).
    public IReadOnlyList<LabelledValue> Settings { get; internal set; } = [];

    // The physical instruments it used, as they were when it started.
    public IReadOnlyList<RunInstrument> Instruments { get; internal set; } = [];

    internal RunDatabase? Database { get; set; }

    // True for runs started since the app did: their readings were collected here.
    internal bool SamplesInMemory { get; set; }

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

    // Where its instruments were found when it started.
    internal IReadOnlySet<int> UsedAddresses { get; init; } = new HashSet<int>();

    public bool UsesAddress(int address) =>
        State == RunState.Running && UsedAddresses.Contains(address);

    public void Stop() => _stop.Cancel();

    // Ends the current phase early and moves on to the next.
    public void SkipPhase()
    {
        lock (_gate)
            _phaseCts?.Cancel();
    }

    // A run loaded from disk has its phases but not their readings until something (the graphs)
    // needs them.
    public Task EnsureSamplesLoadedAsync()
    {
        lock (_gate)
        {
            if (SamplesInMemory)
                return Task.CompletedTask;
            return _loadSamples ??= Task.Run(() =>
            {
                foreach (var phase in Phases)
                    RunDatabase.LoadSamples(DatabasePath, phase);
            });
        }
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
        Database?.AddPhase(phase);
        RaiseChanged();
        return phase;
    }

    internal void Log(string message, bool isError = false) => AddEvent(new RunEvent(DateTimeOffset.Now, message, isError), write: true);

    internal void AddEvent(RunEvent e, bool write)
    {
        lock (_gate)
            _events.Add(e);
        if (write)
        {
            try
            {
                File.AppendAllText(Path.Combine(Directory, "events.log"),
                    $"{e.Time:yyyy-MM-dd HH:mm:ss}  {(e.IsError ? "ERROR " : "")}{e.Message}{Environment.NewLine}");
            }
            catch (IOException)
            {
            }
            try
            {
                Database?.AddEvent(e);
            }
            catch (Exception)
            {
                // The log is the last thing that should take a run down.
            }
        }
        RaiseChanged();
    }

    internal void Finish(RunState state, string? error = null, DateTimeOffset? endedAt = null)
    {
        Error = error;
        EndedAt = endedAt ?? DateTimeOffset.Now;
        State = state;
        RaiseChanged();
    }

    internal void RaiseChanged() => Changed?.Invoke();
}

public sealed class PhaseRecord
{
    private readonly object _gate = new();
    private readonly List<LabelledValue> _summary = new();
    private readonly List<ResultTable> _tables = new();

    internal PhaseRecord(int index, string name, string typeKey, string typeName, string description,
        IReadOnlyList<PhaseChannel> channels, DateTimeOffset startedAt)
    {
        Index = index;
        Name = name;
        TypeKey = typeKey;
        TypeName = typeName;
        Description = description;
        Channels = channels;
        StartedAt = startedAt;
    }

    // 0-based position among the phases that actually ran.
    public int Index { get; }
    public string Name { get; }
    public string TypeKey { get; }
    public string TypeName { get; }

    // One line of what the phase was set to do, e.g. "4.2 V, 0.5 A until below 50 mA".
    public string Description { get; }
    public IReadOnlyList<PhaseChannel> Channels { get; }

    // Settings as worked out when the phase started.
    public IReadOnlyList<LabelledValue> Settings { get; internal set; } = [];

    public DateTimeOffset StartedAt { get; }
    public DateTimeOffset? EndedAt { get; private set; }
    public PhaseOutcome Outcome { get; private set; } = PhaseOutcome.Running;
    public string? EndReason { get; private set; }

    public string? Status { get; internal set; }
    public double? Progress { get; internal set; }
    public int SampleCount { get; internal set; }

    public IReadOnlyList<LabelledValue> Summary
    {
        get { lock (_gate) return _summary.ToList(); }
    }

    public IReadOnlyList<ResultTable> Tables
    {
        get { lock (_gate) return _tables.ToList(); }
    }

    internal void SetTable(ResultTable table)
    {
        lock (_gate)
        {
            var i = _tables.FindIndex(t => t.Key == table.Key);
            if (i >= 0)
                _tables[i] = table;
            else
                _tables.Add(table);
        }
    }

    internal void SetSummary(LabelledValue value)
    {
        lock (_gate)
        {
            var i = _summary.FindIndex(s => s.Label == value.Label);
            if (i >= 0)
                _summary[i] = value;
            else
                _summary.Add(value);
        }
    }

    internal void End(PhaseOutcome outcome, string? reason, DateTimeOffset? endedAt = null)
    {
        EndReason = reason;
        EndedAt = endedAt ?? DateTimeOffset.Now;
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

    internal void Clear()
    {
        lock (_gate)
        {
            _t.Clear();
            _v.Clear();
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
