using NetGpib.Core.Instruments;
using NetGpib.Core.Instruments.Catalog;

namespace NetGpib.Core.Programmes;

// A kind of automated test (battery test, ...). It defines what the test needs, never which
// instrument provides it:
//   - Roles: instruments the phases drive directly, by capability ("a power supply").
//   - Channels: quantities the phases decide on ("battery voltage"), each bound per phase to
//     any instrument's measurement.
//   - Phase types: the steps a programme is built from, with their own settings and logic.
public abstract class ProgrammeTemplate
{
    public abstract string Key { get; }
    public abstract string DisplayName { get; }
    public abstract string Description { get; }

    public virtual IReadOnlyList<ParameterDefinition> Settings => [];
    public virtual IReadOnlyList<RoleDefinition> Roles => [];
    public virtual IReadOnlyList<ChannelDefinition> Channels => [];
    public abstract IReadOnlyList<PhaseType> PhaseTypes { get; }

    public PhaseType? FindPhaseType(string? key) => PhaseTypes.FirstOrDefault(p => p.Key == key);

    public ChannelDefinition? FindChannel(string? key) => Channels.FirstOrDefault(c => c.Key == key);

    // A sensible starting point, bound to whatever suitable instruments are on the bus.
    public abstract ProgrammeDefinition CreateDefault(IReadOnlyList<InstrumentRef> available);

    // A new phase of the given type, measuring from the same places as `like` if given.
    public PhaseDefinition CreatePhase(PhaseType type, PhaseDefinition? like, IReadOnlyList<InstrumentRef> available)
    {
        var phase = new PhaseDefinition { TypeKey = type.Key, Name = type.DisplayName };
        foreach (var channelKey in type.ChannelKeys)
        {
            var existing = like?.Channels.FirstOrDefault(c => c.Key == channelKey);
            phase.Channels.Add(existing is not null
                ? ProgrammeJson.Clone(existing)
                : DefaultBinding(channelKey, available));
        }
        return phase;
    }

    // Default source for a channel: the first instrument with a measurement in the right unit.
    protected ChannelBinding DefaultBinding(string channelKey, IReadOnlyList<InstrumentRef> available)
    {
        var unit = FindChannel(channelKey)?.Unit;
        foreach (var instrument in available)
        {
            var measurement = instrument.Definition?.Catalog.Measurements.FirstOrDefault(m => m.Unit == unit);
            if (measurement is not null)
                return new ChannelBinding { Key = channelKey, Instrument = instrument, MeasurementKey = measurement.Key };
        }
        return new ChannelBinding { Key = channelKey };
    }

    // Leave every role's instrument safe once the programme ends - however it ends (finished,
    // stopped, failed). Must not assume the phase that was running got to clean up.
    public virtual Task SafeStateAsync(Func<string, IInstrumentDriver?> role) => Task.CompletedTask;

    // Points every channel that follows a role at that role's instrument, in every phase. A
    // followed channel the phase type doesn't require (an optional role's) is there only while
    // the role has an instrument. Scale and offset are kept.
    public void SyncFollowedChannels(ProgrammeDefinition programme)
    {
        foreach (var phase in programme.Phases)
        {
            var required = FindPhaseType(phase.TypeKey)?.ChannelKeys ?? [];
            foreach (var channel in Channels.Where(c => c.FollowsRole is not null))
            {
                var instrument = programme.Roles.GetValueOrDefault(channel.FollowsRole!);
                var binding = phase.Channels.FirstOrDefault(c => c.Key == channel.Key);
                if (instrument is null && !required.Contains(channel.Key))
                {
                    phase.Channels.RemoveAll(c => c.Key == channel.Key);
                    continue;
                }
                if (binding is null)
                {
                    binding = new ChannelBinding { Key = channel.Key };
                    phase.Channels.Add(binding);
                }
                binding.Instrument = instrument;
                binding.MeasurementKey = channel.FollowsMeasurement;
            }
        }
    }

    public bool IsFollowed(string? channelKey) => FindChannel(channelKey)?.FollowsRole is not null;

    // Short extra text next to a setting's input, e.g. "0.4 C" next to a charge current.
    public virtual string? Hint(ParameterDefinition setting, ArgumentValues values, ArgumentValues programmeSettings) => null;

    // Settings read through these work out their "auto" values. Always use them rather than
    // constructing ArgumentValues directly for programme or phase settings.
    public ArgumentValues ProgrammeArgs(IReadOnlyDictionary<string, string> settings)
    {
        ArgumentValues? args = null;
        args = new ArgumentValues(Settings, settings, key => AutoSetting(key, args!));
        return args;
    }

    public ArgumentValues PhaseArgs(PhaseType type, IReadOnlyDictionary<string, string> settings, ArgumentValues programme)
    {
        ArgumentValues? args = null;
        args = new ArgumentValues(type.Settings, settings, key => AutoPhaseSetting(type, key, args!, programme));
        return args;
    }

    public ArgumentValues PhaseArgs(PhaseDefinition phase, ProgrammeDefinition programme) =>
        PhaseArgs(FindPhaseType(phase.TypeKey)!, phase.Settings, ProgrammeArgs(programme.Settings));

    // The value of an "auto" programme setting (invariant culture), or null if it can't be worked out.
    protected virtual string? AutoSetting(string key, ArgumentValues programme) => null;

    // The value of an "auto" phase setting, from the phase's other settings and the programme's.
    protected virtual string? AutoPhaseSetting(PhaseType type, string key, ArgumentValues phase, ArgumentValues programme) => null;
}

public sealed class RoleDefinition
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public string? Help { get; init; }

    // Interface (or class) the instrument's driver must implement, e.g. IPowerSupply.
    public required Type Capability { get; init; }

    // Narrower than Capability when only some drivers of it will do (the drivers the template
    // knows how to set up).
    public IReadOnlyList<Type>? AnyOf { get; init; }

    // May be left without an instrument; the template then does without it.
    public bool Optional { get; init; }

    public bool Accepts(InstrumentDefinition? definition) =>
        definition is not null && Capability.IsAssignableFrom(definition.DriverType)
        && (AnyOf is null || AnyOf.Any(t => t.IsAssignableFrom(definition.DriverType)));
}

public sealed class ChannelDefinition
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required string Unit { get; init; }
    public string? Help { get; init; }

    // Always measured on the instrument chosen for this role (with FollowsMeasurement), rather
    // than chosen per phase: for channels the programme's own logic relies on, e.g. a meter it
    // sets the range of. Kept in step by ProgrammeTemplate.SyncFollowedChannels.
    public string? FollowsRole { get; init; }
    public string? FollowsMeasurement { get; init; }

    // In runs (graph legend, workbook columns) named after its instrument rather than Label:
    // a format with {0} = the instrument, e.g. "{0}" → "2001 @17". Null keeps Label.
    public string? InstrumentLabel { get; init; }

    public string RunLabel(InstrumentRef? instrument) =>
        InstrumentLabel is not null && instrument is not null ? string.Format(InstrumentLabel, instrument.ShortLabel) : Label;
}

public abstract class PhaseType
{
    public abstract string Key { get; }
    public abstract string DisplayName { get; }
    public abstract string Description { get; }
    public virtual IReadOnlyList<ParameterDefinition> Settings => [];

    // Template channels this phase reads (and so must be bound).
    public virtual IReadOnlyList<string> ChannelKeys => [];

    // Runs the phase until it's done and returns why it ended ("current fell below 40 mA").
    // Readings come from context.NextSampleAsync(); stop/skip arrive as cancellation of
    // context.Cancellation. Throw ProgrammeAbortException to end the whole programme.
    public abstract Task<string> RunAsync(IPhaseContext context);

    // One line for the editor and run view, e.g. "4.2 V, 0.4 A until below 40 mA".
    public virtual string Summarize(ArgumentValues settings) => "";

    // Results worked out afresh from recorded readings, for runs saved before results were
    // (the CSV-era runs). Same labels as RunAsync uses.
    public virtual IReadOnlyList<LabelledValue> SummarizeReadings(IReadOnlyList<Sample> samples, ArgumentValues settings,
        ArgumentValues programmeSettings) => [];
}

public interface IPhaseContext
{
    ArgumentValues Settings { get; }
    ArgumentValues ProgrammeSettings { get; }

    // Time since the phase started (after its setup commands).
    TimeSpan Elapsed { get; }

    // Cancelled when the user stops the programme or skips to the next phase.
    CancellationToken Cancellation { get; }

    T Role<T>(string key) where T : class;

    // An optional role's instrument, or null when none is assigned.
    T? OptionalRole<T>(string key) where T : class;

    // Waits until the next reading is due, then reads every channel of the phase, records the
    // values (graph and run database) and returns them. Transient read failures are retried here.
    Task<Sample> NextSampleAsync();

    // Shown live while the phase runs; progress is 0..1, null = unknown.
    void SetStatus(string text, double? progress = null);

    // Results kept with the phase, e.g. ("Charge in", 0.982 Ah). Give the number and unit where
    // there is one so exports keep it numeric.
    void SetSummary(LabelledValue value);

    void SetSummary(string label, string value) => SetSummary(new LabelledValue(label, value));

    // A table of results (replacing the phase's table with the same key), for results that are
    // the same few quantities at many points.
    void SetTable(ResultTable table);

    void Log(string message);
}

public sealed class Sample(DateTimeOffset time, TimeSpan elapsed, IReadOnlyDictionary<string, double?> values)
{
    public DateTimeOffset Time { get; } = time;
    public TimeSpan Elapsed { get; } = elapsed;
    public IReadOnlyDictionary<string, double?> Values { get; } = values;

    public double? this[string channelKey] => Values.TryGetValue(channelKey, out var v) ? v : null;
}

// Ends the whole programme (not just the phase), e.g. a battery outside its safe voltage.
public sealed class ProgrammeAbortException(string message) : Exception(message);

public static class ProgrammeTemplates
{
    public static readonly IReadOnlyList<ProgrammeTemplate> All =
    [
        new Battery.BatteryTestTemplate(),
        new Calibrator.CalibratorCheckTemplate(Calibrator.CalibratorCheckTemplate.Flavour.Voltage),
        new Calibrator.CalibratorCheckTemplate(Calibrator.CalibratorCheckTemplate.Flavour.Current),
        new MeterComparison.MeterComparisonTemplate(),
    ];

    public static ProgrammeTemplate? Find(string? key) => All.FirstOrDefault(t => t.Key == key);
}
