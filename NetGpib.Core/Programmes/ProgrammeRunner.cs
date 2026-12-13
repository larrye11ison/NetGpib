
using NetGpib.Core.Discovery;
using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments;
using NetGpib.Core.Instruments.Catalog;
using NetGpib.Core.Instruments.Streaming;
using NetGpib.Core.Programmes.Storage;

namespace NetGpib.Core.Programmes;

public sealed class ProgrammeStartException(IReadOnlyList<string> problems, IReadOnlyList<StartConfirmation>? confirmations = null)
    : Exception(string.Join(" ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;

    // Instruments that are only likely to be the ones the programme uses: confirming them (with
    // GpibBusScanner.Confirm) lets it start.
    public IReadOnlyList<StartConfirmation> Confirmations { get; } = confirmations ?? [];
}

// "The instrument at Address is Instrument", for the user to confirm before a programme starts.
public sealed record StartConfirmation(int Address, Guid Instrument, string Label);

// Where a programme's instrument is now (Address), or why it can't be used.
public sealed record InstrumentLocation(int? Address, string? ProblemText, StartConfirmation? Confirmation)
{
    public static InstrumentLocation Problem(string text) => new(null, text, null);
}

// Runs programmes in the background, one at a time (they'd fight over shared instruments
// otherwise). Each run writes everything as it goes - readings, results, events - to a run.db
// in its own folder, so an hours-long test isn't lost if the app or browser goes away, and past
// runs are loaded back from there when the app starts.
public sealed class ProgrammeRunner
{
    // A run gives up when this many readings in a row fail (each already retried).
    private const int MaxConsecutiveFailures = 5;

    private readonly string _runsDirectory;
    private readonly Func<InstrumentRef, Task<InstrumentLocation>> _locate;
    private readonly Func<InstrumentRef, int, IInstrumentDriver> _createDriver;
    private readonly Func<IInstrumentDriver, InstrumentStream?> _streamFor;
    private readonly Func<InstrumentRef, int, RunInstrument>? _describe;
    private readonly object _gate = new();
    private readonly List<ProgrammeRun> _runs = new();
    private ProgrammeRun? _active;
    private bool _starting;

    // locate finds where an instrument is now (or why it can't be used); createDriver makes the
    // driver a run talks to it through, at that address; streamFor gives the instrument's reading
    // stream, for those that push readings (null = read by querying it); describe says which
    // physical instrument it is, for the run's record. ForBus wires them to the GPIB buses.
    public ProgrammeRunner(string runsDirectory, Func<InstrumentRef, Task<InstrumentLocation>> locate,
        Func<InstrumentRef, int, IInstrumentDriver> createDriver, Func<IInstrumentDriver, InstrumentStream?>? streamFor = null,
        Func<InstrumentRef, int, RunInstrument>? describe = null)
    {
        _runsDirectory = runsDirectory;
        _locate = locate;
        _createDriver = createDriver;
        _streamFor = streamFor ?? (_ => null);
        _describe = describe;
        _runs.AddRange(RunHistory.Load(runsDirectory, message => Console.Error.WriteLine(message)));
    }

    public static ProgrammeRunner ForBus(GpibTransport transport, GpibBusScanner scanner, InstrumentStreams streams,
        string runsDirectory) =>
        new(runsDirectory,
            instrument => LocateAsync(transport, scanner, instrument),
            (instrument, address) => instrument.Definition!.CreateDriver(transport, address),
            streams.For,
            (instrument, address) => Describe(scanner, instrument, address));

    // Where the named instrument is now: where it was last found (or confirmed), or else at the
    // GPIB address it's expected at, on any adapter. Only an instrument that's known for sure
    // (by serial number, or confirmed by the user) is used: a likely match has to be confirmed.
    private static async Task<InstrumentLocation> LocateAsync(GpibTransport transport, GpibBusScanner scanner, InstrumentRef instrument)
    {
        var id = instrument.Instrument;
        var record = scanner.Book.Find(id);
        if (record is null)
            return InstrumentLocation.Problem($"The programme uses an instrument that has been forgotten ({instrument.ShortLabel}). Choose another one in the programme.");
        if (record.DefinitionKey != instrument.DefinitionKey)
            return InstrumentLocation.Problem($"{record.Nickname} is now a {record.Definition?.DisplayName ?? record.DefinitionKey}, but the programme uses it as a {instrument.Definition?.DisplayName ?? instrument.DefinitionKey}.");
        var name = $"{record.Nickname} ({record.Definition?.DisplayName ?? record.DefinitionKey})";

        static bool Is(DiscoveredInstrument d, Guid id) => d.InstrumentId == id || d.Candidates.Contains(id);
        var places = scanner.KnownInstruments.Where(d => Is(d, id)).Select(d => d.Address).ToList();
        if (record.Confirmed is { } confirmed && !places.Contains(confirmed.Address))
            places.Insert(0, confirmed.Address);
        if (places.Count == 0)
            places = transport.Buses.Select(b => GpibAddress.Of(b.Id, record.Pad)).ToList();

        var found = new List<DiscoveredInstrument>();
        string? lastError = null;
        foreach (var address in places.Distinct())
        {
            try
            {
                if (!await transport.CheckListenerAsync(address))
                    continue;
                var d = await scanner.ClassifyAsync(address);
                if (Is(d, id))
                    found.Add(d);
            }
            catch (Exception ex) when (ex is GpibException or GpibBusUnavailableException or InvalidOperationException or ObjectDisposedException)
            {
                lastError = ex.Message;
            }
        }

        if (found.FirstOrDefault(d => d.IsSure && d.InstrumentId == id) is { } sure)
            return new InstrumentLocation(sure.Address, null, null);
        if (found.FirstOrDefault() is { } maybe)
        {
            var where = GpibAddress.Label(maybe.Address);
            return maybe.Match == InstrumentMatch.Ambiguous
                ? new InstrumentLocation(null, $"Several of your instruments could be the {maybe.DisplayName} at {where}: say which one it is.", new StartConfirmation(maybe.Address, id, $"It's {record.Nickname}"))
                : new InstrumentLocation(null, $"The {maybe.DisplayName} at {where} is probably {record.Nickname}, but it can't say so itself: confirm it.", new StartConfirmation(maybe.Address, id, $"Yes, it's {record.Nickname}"));
        }
        return InstrumentLocation.Problem($"{name} wasn't found: nothing answers as it at GPIB {record.Pad} on any adapter{(lastError is null ? "" : $" ({lastError})")}.");
    }

    // Which physical instrument it is, as the start-up check (ClassifyAsync) just found it.
    private static RunInstrument Describe(GpibBusScanner scanner, InstrumentRef instrument, int address)
    {
        var found = scanner.Known(address);
        var record = scanner.Book.Find(instrument.Instrument);
        return new RunInstrument(
            record?.Nickname ?? found?.Nickname,
            found?.DisplayName ?? instrument.Definition?.DisplayName ?? instrument.DefinitionKey,
            found?.Serial ?? record?.Serial,
            found?.RawIdn,
            GpibAddress.Adapter(address),
            GpibAddress.BusOf(address), GpibAddress.PadOf(address), address,
            found?.Match switch
            {
                InstrumentMatch.BySerial => "serial number",
                InstrumentMatch.Confirmed => "confirmed",
                InstrumentMatch.Likely => "unconfirmed",
                InstrumentMatch.Ambiguous => "ambiguous",
                _ => "unnamed",
            });
    }

    // Raised when a run starts or ends.
    public event Action? RunsChanged;

    // Runs since the app started, newest first.
    public IReadOnlyList<ProgrammeRun> Runs
    {
        get { lock (_gate) return _runs.ToList(); }
    }

    public ProgrammeRun? Active
    {
        get { lock (_gate) return _active; }
    }

    public ProgrammeRun? Find(Guid id)
    {
        lock (_gate) return _runs.FirstOrDefault(r => r.Id == id);
    }

    public bool IsInUse(int address) => Active?.UsesAddress(address) == true;

    // For app shutdown: stop the running programme and give it time to make its instruments
    // safe. Returns false if it didn't finish in time.
    public bool StopAndWait(TimeSpan timeout)
    {
        var run = Active;
        if (run is null)
            return true;
        run.Stop();
        var deadline = DateTime.UtcNow + timeout;
        while (run.State == RunState.Running && DateTime.UtcNow < deadline)
            Thread.Sleep(100);
        return run.State != RunState.Running;
    }

    // Checks the programme and that its instruments are on the bus, then starts it in the
    // background. Throws ProgrammeStartException listing what's wrong.
    public async Task<ProgrammeRun> StartAsync(ProgrammeDefinition definition)
    {
        var snapshot = definition.Clone();
        // Saved before followed channels existed, or edited elsewhere: measure what the roles say.
        ProgrammeTemplates.Find(snapshot.TemplateKey)?.SyncFollowedChannels(snapshot);
        lock (_gate)
        {
            if (_active is not null || _starting)
                throw new ProgrammeStartException(["Another programme is already running."]);
            _starting = true;
        }

        try
        {
            var problems = ProgrammeValidator.Validate(snapshot).ToList();
            var located = new Dictionary<Guid, int>();
            var confirmations = new List<StartConfirmation>();
            if (problems.Count == 0)
                problems.AddRange(await LocateInstrumentsAsync(snapshot, located, confirmations));
            if (problems.Count > 0)
                throw new ProgrammeStartException(problems, confirmations);

            var template = ProgrammeTemplates.Find(snapshot.TemplateKey)!;
            var used = snapshot.UsedInstruments().DistinctBy(i => i.Instrument).ToList();
            var drivers = used.ToDictionary(i => i.Instrument, i => _createDriver(i, located[i.Instrument]));

            var started = DateTimeOffset.Now;
            var directory = Path.Combine(_runsDirectory, $"{started:yyyy-MM-dd HHmmss} {FileSafe(snapshot.Name)}");
            Directory.CreateDirectory(directory);

            var run = new ProgrammeRun(Guid.NewGuid(), snapshot, template, directory, started)
            {
                SamplesInMemory = true,
                Settings = LabelledValue.FromSettings(template.ProgrammeArgs(snapshot.Settings)),
                Instruments = _describe is null ? [] : used.OrderBy(i => located[i.Instrument]).Select(i => _describe(i, located[i.Instrument])).ToList(),
                UsedAddresses = located.Values.ToHashSet(),
            };
            run.Database = RunDatabase.Create(run.DatabasePath, run);
            lock (_gate)
            {
                _runs.Insert(0, run);
                _active = run;
            }
            _ = Task.Run(() => ExecuteAsync(run, drivers));
            RunsChanged?.Invoke();
            return run;
        }
        finally
        {
            lock (_gate)
                _starting = false;
        }
    }

    // Everything the programme uses must be found, and known for sure to be that instrument.
    private async Task<List<string>> LocateInstrumentsAsync(ProgrammeDefinition programme, Dictionary<Guid, int> located,
        List<StartConfirmation> confirmations)
    {
        var problems = new List<string>();
        foreach (var instrument in programme.UsedInstruments().DistinctBy(i => i.Instrument).OrderBy(i => i.ShortLabel, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var location = await _locate(instrument);
                if (location.Address is { } address && location.ProblemText is null)
                {
                    if (located.ContainsValue(address))
                        problems.Add($"{instrument.ShortLabel} is at {GpibAddress.Label(address)}, where another of the programme's instruments is too.");
                    located[instrument.Instrument] = address;
                }
                else
                {
                    problems.Add(location.ProblemText ?? $"{instrument.ShortLabel} wasn't found.");
                    if (location.Confirmation is { } confirmation)
                        confirmations.Add(confirmation);
                }
            }
            catch (Exception ex)
            {
                problems.Add($"{instrument.ShortLabel}: {ex.Message}");
            }
        }
        return problems;
    }

    private async Task ExecuteAsync(ProgrammeRun run, Dictionary<Guid, IInstrumentDriver> drivers)
    {
        var programme = run.Definition;
        var template = run.Template;
        IInstrumentDriver? Role(string key) =>
            programme.Roles.GetValueOrDefault(key) is { } r ? drivers.GetValueOrDefault(r.Instrument) : null;

        PhaseRecord? current = null;
        var final = RunState.Completed;
        string? error = null;
        run.Log($"Started \"{programme.Name}\".");
        if (template.Settings.Count > 0)
            run.Log($"Settings: {template.ProgrammeArgs(programme.Settings).Describe()}.");

        // Instruments that push readings are kept in triggered mode for the whole run: each
        // sample triggers them all at once and collects the readings as they arrive.
        var streams = new Dictionary<Guid, InstrumentStream>();
        var holds = new List<InstrumentStream.Lease>();
        try
        {
            foreach (var instrument in programme.UsedInstruments())
                if (instrument.Definition?.Catalog.Prepare is { } prepare)
                    await prepare(drivers[instrument.Instrument]);

            var measured = programme.Phases.Where(p => p.Enabled)
                .SelectMany(p => p.Channels)
                .Where(c => c.Instrument is not null)
                .Select(c => c.Instrument!.Instrument)
                .ToHashSet();
            foreach (var (instrumentId, driver) in drivers.Where(d => measured.Contains(d.Key)))
                if (_streamFor(driver) is { } stream)
                {
                    streams[instrumentId] = stream;
                    holds.Add(stream.Hold());
                }

            var index = 0;
            foreach (var phase in programme.Phases.Where(p => p.Enabled))
            {
                run.StopToken.ThrowIfCancellationRequested();
                var type = template.FindPhaseType(phase.TypeKey)!;
                var settings = template.PhaseArgs(type, phase.Settings, template.ProgrammeArgs(programme.Settings));
                var name = string.IsNullOrWhiteSpace(phase.Name) ? type.DisplayName : phase.Name;
                using var scope = run.BeginPhaseScope();

                var channels = phase.Channels.Select((binding, i) => new ActiveChannel(
                    binding,
                    new PhaseChannel(binding.Key, ChannelLabel(template, binding), ChannelUnit(template, binding), i),
                    drivers[binding.Instrument!.Instrument],
                    binding.Instrument.Definition!.Catalog.FindMeasurement(binding.MeasurementKey)!,
                    streams.GetValueOrDefault(binding.Instrument.Instrument))).ToList();

                var description = type.Summarize(settings);
                current = run.AddPhase(new PhaseRecord(index, name, type.Key, type.DisplayName, description,
                    channels.Select(c => c.Channel).ToList(), DateTimeOffset.Now)
                {
                    Settings = LabelledValue.FromSettings(settings),
                });
                run.Log($"Phase {index + 1} of {run.TotalPhases}: {name} - {description}.");

                var context = new PhaseContext(run, current, programme, template, settings, channels, Role, scope.Token);
                try
                {
                    foreach (var step in phase.Setup)
                    {
                        var command = ProgrammeCommands.For(step.Instrument).FindCommand(step.CommandKey)!;
                        var args = command.Arguments(step.Arguments);
                        var detail = command.Parameters.Count > 0 ? $" - {args.Describe()}" : "";
                        run.Log($"{step.Instrument?.ShortLabel ?? "Programme"}: {command.Label}{detail}.");
                        await command.Execute(step.Instrument is { } i ? drivers[i.Instrument] : null!, args, scope.Token);
                    }

                    context.StartClock();
                    var reason = await type.RunAsync(context);
                    current.End(PhaseOutcome.Completed, reason);
                    run.Log($"{name} finished: {reason}");
                }
                catch (OperationCanceledException) when (!run.StopRequested)
                {
                    current.End(PhaseOutcome.Skipped, "Skipped.");
                    run.Log($"{name} skipped.");
                }
                SavePhase(run, current);
                index++;
            }
        }
        catch (OperationCanceledException) when (run.StopRequested)
        {
            final = RunState.Stopped;
            EndIfRunning(run, current, PhaseOutcome.Stopped, "Programme stopped.");
            run.Log("Stopped.");
        }
        catch (Exception ex)
        {
            final = RunState.Failed;
            error = ex.Message;
            EndIfRunning(run, current, PhaseOutcome.Failed, ex.Message);
            run.Log(ex is ProgrammeAbortException ? $"Aborted: {ex.Message}" : $"Failed: {ex.Message}", isError: true);
        }

        try
        {
            await template.SafeStateAsync(Role);
            run.Log("Instruments put in their safe state.");
        }
        catch (Exception ex)
        {
            run.Log($"Couldn't put the instruments in their safe state: {ex.Message}", isError: true);
            if (final == RunState.Completed)
            {
                final = RunState.Failed;
                error = ex.Message;
            }
        }

        // Meters back to their normal trigger mode (unless a bench card is still streaming).
        foreach (var hold in holds)
        {
            try
            {
                await hold.DisposeAsync();
            }
            catch (Exception ex)
            {
                run.Log($"Couldn't stop readings from {GpibAddress.Label(hold.Stream.Address)}: {ex.Message}", isError: true);
            }
        }

        lock (_gate)
            _active = null;
        run.Finish(final, error);
        try
        {
            run.Database?.Finish(run);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Couldn't record the end of run {run.Id}: {ex.Message}");
        }
        run.Database?.Dispose();
        run.Database = null;
        RunsChanged?.Invoke();
    }

    private static void EndIfRunning(ProgrammeRun run, PhaseRecord? phase, PhaseOutcome outcome, string reason)
    {
        if (phase?.Outcome != PhaseOutcome.Running)
            return;
        phase.End(outcome, reason);
        SavePhase(run, phase);
    }

    private static void SavePhase(ProgrammeRun run, PhaseRecord phase)
    {
        try
        {
            run.Database?.UpdatePhase(phase);
        }
        catch (Exception ex)
        {
            run.Log($"Couldn't save the results of {phase.Name}: {ex.Message}", isError: true);
        }
    }

    private static string ChannelLabel(ProgrammeTemplate template, ChannelBinding b) =>
        b.IsExtra ? b.Label ?? "Extra" : template.FindChannel(b.Key)?.RunLabel(b.Instrument) ?? b.Key;

    private static string ChannelUnit(ProgrammeTemplate template, ChannelBinding b) =>
        b.IsExtra ? b.Unit ?? "" : template.FindChannel(b.Key)?.Unit ?? "";

    private static string FileSafe(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var safe = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return safe.Length == 0 ? "programme" : safe;
    }

    private sealed record ActiveChannel(ChannelBinding Binding, PhaseChannel Channel, IInstrumentDriver Driver,
        InstrumentMeasurement Measurement, InstrumentStream? Stream)
    {
        public double? Scaled(double? raw) => raw is { } v ? v * Binding.Scale + Binding.Offset : null;
    }

    // A triggered reading can take a while (the Keithley 199 needs ~0.7 s; the Fluke 45 on slow
    // rate up to two conversions, ~0.8 s); this is for one that never comes.
    private static readonly TimeSpan StreamReadingTimeout = TimeSpan.FromSeconds(10);

    private sealed class PhaseContext : IPhaseContext
    {
        private readonly ProgrammeRun _run;
        private readonly PhaseRecord _record;
        private readonly IReadOnlyList<ActiveChannel> _channels;
        private readonly Func<string, IInstrumentDriver?> _role;
        private readonly TimeSpan _interval;
        private readonly TimeSpan _firstReadingDelay;
        private DateTimeOffset _start = DateTimeOffset.Now;
        private DateTimeOffset? _lastSample;
        private int _failures;

        public PhaseContext(ProgrammeRun run, PhaseRecord record, ProgrammeDefinition programme, ProgrammeTemplate template,
            ArgumentValues settings, IReadOnlyList<ActiveChannel> channels, Func<string, IInstrumentDriver?> role,
            CancellationToken cancellation)
        {
            _run = run;
            _record = record;
            _channels = channels;
            _role = role;
            _interval = TimeSpan.FromSeconds(programme.SampleIntervalSeconds);
            _firstReadingDelay = TimeSpan.FromSeconds(Math.Max(0, programme.FirstReadingDelaySeconds));
            Settings = settings;
            ProgrammeSettings = template.ProgrammeArgs(programme.Settings);
            Cancellation = cancellation;
        }

        public ArgumentValues Settings { get; }
        public ArgumentValues ProgrammeSettings { get; }
        public CancellationToken Cancellation { get; }
        public TimeSpan Elapsed => DateTimeOffset.Now - _start;

        public void StartClock() => _start = DateTimeOffset.Now;

        public T Role<T>(string key) where T : class =>
            _role(key) as T ?? throw new InvalidOperationException($"No suitable instrument for the '{key}' role.");

        public T? OptionalRole<T>(string key) where T : class => _role(key) as T;

        public async Task<Sample> NextSampleAsync()
        {
            while (true)
            {
                // The phase has just switched outputs on or off before asking for its first reading:
                // give the supply time to settle rather than record it mid-ramp.
                var wait = _lastSample is { } last ? last + _interval - DateTimeOffset.Now : _firstReadingDelay;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, Cancellation);
                Cancellation.ThrowIfCancellationRequested();

                var time = DateTimeOffset.Now;
                _lastSample = time;

                // Every instrument at once: each measures while the others do, and the bus is
                // only busy while a finished reading is transferred.
                var results = await Task.WhenAll(_channels
                    .GroupBy(c => c.Driver.Address)
                    .Select(g => ReadInstrumentAsync(g.ToList())));
                Cancellation.ThrowIfCancellationRequested();

                var values = new Dictionary<string, double?>();
                string? failure = null;
                foreach (var result in results)
                {
                    failure ??= result.Failure;
                    foreach (var (key, value) in result.Values)
                        values[key] = value;
                }

                if (failure is null)
                {
                    _failures = 0;
                    Record(time, values);
                    return new Sample(time, time - _start, values);
                }

                _failures++;
                _run.Log($"Reading failed - {failure}", isError: true);
                if (_failures >= MaxConsecutiveFailures)
                    throw new ProgrammeAbortException($"{_failures} readings in a row failed; the last: {failure}");
            }
        }

        private sealed record InstrumentResult(Dictionary<string, double?> Values, string? Failure);

        // The channels of one instrument: a single pushed reading covers them all; otherwise
        // each is queried in turn.
        private async Task<InstrumentResult> ReadInstrumentAsync(List<ActiveChannel> channels)
        {
            var values = new Dictionary<string, double?>();
            var current = channels[0];
            try
            {
                if (current.Stream is { } stream)
                {
                    var reading = await RetryAsync(() => stream.ReadAsync(StreamReadingTimeout > stream.Patience ? StreamReadingTimeout : stream.Patience, Cancellation));
                    foreach (var channel in channels)
                    {
                        current = channel;
                        var value = reading.Find(channel.Measurement.Key)
                            ?? throw new InvalidOperationException($"the instrument's readings have no {channel.Measurement.Label.ToLowerInvariant()} (is it switched on?)");
                        values[channel.Binding.Key] = channel.Scaled(value.Value);
                    }
                }
                else
                {
                    foreach (var channel in channels)
                    {
                        current = channel;
                        values[channel.Binding.Key] = channel.Scaled(await RetryAsync(() => channel.Measurement.Read(channel.Driver)));
                    }
                }
                return new InstrumentResult(values, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new InstrumentResult(values, $"{current.Channel.Label}: {ex.Message}");
            }
        }

        // A couple of quick retries ride out a one-off bus hiccup.
        private async Task<T> RetryAsync<T>(Func<Task<T>> read)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await read();
                }
                catch (Exception) when (attempt < 3 && !Cancellation.IsCancellationRequested)
                {
                    await Task.Delay(300, Cancellation);
                }
            }
        }

        // Saved before it's shown: if the database can't be written the phase fails (and the run
        // makes its instruments safe) rather than carrying on unrecorded.
        private void Record(DateTimeOffset time, Dictionary<string, double?> values)
        {
            var ordered = _channels.Select(c => values[c.Binding.Key]).ToList();
            _record.SampleCount++;
            _run.Database?.AddSample(_record, time, (time - _start).TotalSeconds, ordered);

            var unix = time.ToUnixTimeMilliseconds() / 1000.0;
            for (var i = 0; i < _channels.Count; i++)
                _channels[i].Channel.Add(unix, ordered[i]);
            _run.RaiseChanged();
        }

        public void SetStatus(string text, double? progress = null)
        {
            _record.Status = text;
            _record.Progress = progress;
            _run.RaiseChanged();
        }

        public void SetSummary(LabelledValue value) => _record.SetSummary(value);

        public void SetTable(ResultTable table)
        {
            _record.SetTable(table);
            _run.RaiseChanged();
        }

        public void Log(string message) => _run.Log(message);
    }
}
