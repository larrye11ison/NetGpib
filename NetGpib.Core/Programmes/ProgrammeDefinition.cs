using System.Text.Json;
using System.Text.Json.Serialization;
using NetGpib.Core.Instruments;

namespace NetGpib.Core.Programmes;

// A saved, fully configured programme: which template it is, its settings, which instrument
// plays each role, and per phase the commands to send first and where each measurement comes
// from. This is what the user names and saves; nothing in it is specific to one template
// except the setting values the template interprets.
public sealed class ProgrammeDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string TemplateKey { get; set; } = "";
    public DateTimeOffset Modified { get; set; }

    // Seconds between readings while a phase runs.
    public double SampleIntervalSeconds { get; set; } = 5;

    // Pause before the first reading of each phase, after the phase has changed the instruments
    // (output on/off), so the reading isn't taken while the supply is still ramping.
    public double FirstReadingDelaySeconds { get; set; } = 0.5;

    public Dictionary<string, string> Settings { get; set; } = new();

    // Role key -> instrument (null = not chosen yet).
    public Dictionary<string, InstrumentRef?> Roles { get; set; } = new();

    public List<PhaseDefinition> Phases { get; set; } = new();

    public ProgrammeDefinition Clone() => ProgrammeJson.Clone(this);

    // Every instrument the enabled parts of the programme use.
    public IEnumerable<InstrumentRef> UsedInstruments() =>
        Roles.Values.OfType<InstrumentRef>()
            .Concat(Phases.Where(p => p.Enabled).SelectMany(p =>
                p.Setup.Select(s => s.Instrument).Concat(p.Channels.Select(c => c.Instrument))).OfType<InstrumentRef>())
            .Distinct();

    // Swaps references by address (from before instruments had names) for the named instrument
    // resolve gives (null: left as it was). True if anything changed.
    public bool MigrateAddresses(Func<int, string, Guid?> resolve)
    {
        var changed = false;
        InstrumentRef? Fix(InstrumentRef? r)
        {
            if (r?.LegacyAddress is not { } address || resolve(address, r.DefinitionKey) is not { } id)
                return r;
            changed = true;
            return new InstrumentRef(id, r.DefinitionKey);
        }
        foreach (var key in Roles.Keys.ToList())
            Roles[key] = Fix(Roles[key]);
        foreach (var phase in Phases)
        {
            foreach (var step in phase.Setup)
                step.Instrument = Fix(step.Instrument);
            foreach (var channel in phase.Channels)
                channel.Instrument = Fix(channel.Instrument);
        }
        return changed;
    }
}

// One of the user's named instruments (InstrumentBook), and the model it's used as. The model is
// kept so a saved programme can refuse to run if the instrument has since become something else.
// The programme then runs with that instrument on whichever adapter and address it's found at.
public sealed record InstrumentRef(Guid Instrument, string DefinitionKey)
{
    // Programmes saved before instruments had names referred to them by address (bus x 100 +
    // GPIB address); MigrateAddresses swaps it for the instrument.
    [JsonPropertyName("Address"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyAddress { get; init; }

    [JsonIgnore]
    public InstrumentDefinition? Definition => InstrumentRegistry.FindByKey(DefinitionKey);

    [JsonIgnore]
    public string? Nickname => NetGpib.Core.Discovery.InstrumentBook.Current?.Find(Instrument)?.Nickname;

    // Its name, or for one that's been forgotten, its model.
    [JsonIgnore]
    public string ShortLabel => Nickname
        ?? (LegacyAddress is { } a ? $"{Definition?.ShortName ?? DefinitionKey} @{NetGpib.Core.Gpib.GpibAddress.ShortLabel(a)}"
            : $"{Definition?.ShortName ?? DefinitionKey} (forgotten)");
}

public sealed class PhaseDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string TypeKey { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public Dictionary<string, string> Settings { get; set; } = new();

    // Sent in order before the phase starts, e.g. put a DMM on a different range.
    public List<CommandStep> Setup { get; set; } = new();

    // The template's channels this phase needs, plus any extra ones the user added.
    public List<ChannelBinding> Channels { get; set; } = new();
}

public sealed class CommandStep
{
    // Null for a programme-level command such as Wait.
    public InstrumentRef? Instrument { get; set; }
    public string CommandKey { get; set; } = "";
    public Dictionary<string, string> Arguments { get; set; } = new();
}

// Where one measured quantity comes from. value = reading × Scale + Offset, which covers a DMM
// across a shunt (Scale = 1/R), flipping a sign (Scale = -1) or a known offset.
public sealed class ChannelBinding
{
    // A template channel key, or for an extra channel a generated "x-..." key.
    public string Key { get; set; } = "";

    // Extra channels only - template channels take their label and unit from the template.
    public string? Label { get; set; }
    public string? Unit { get; set; }

    public InstrumentRef? Instrument { get; set; }
    public string? MeasurementKey { get; set; }
    public double Scale { get; set; } = 1;
    public double Offset { get; set; }

    [JsonIgnore]
    public bool IsExtra => Key.StartsWith(ExtraPrefix, StringComparison.Ordinal);

    public const string ExtraPrefix = "x-";

    public static string NewExtraKey() => ExtraPrefix + Guid.NewGuid().ToString("N")[..8];
}

public static class ProgrammeJson
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static T Clone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}
