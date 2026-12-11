using System.Globalization;

namespace NetGpib.Core.Instruments.Catalog;

// What an instrument can be told to do and what it can measure, described as data so a
// programme can be built from it without knowing the instrument: "pick an instrument, then pick
// one of its commands and fill in the parameters". Each InstrumentDefinition carries one.
public sealed class InstrumentCatalog
{
    public static InstrumentCatalog Empty { get; } = new([], []);

    public InstrumentCatalog(
        IEnumerable<InstrumentCommand> commands,
        IEnumerable<InstrumentMeasurement> measurements,
        Func<IInstrumentDriver, Task>? prepare = null,
        bool includeRawCommand = true)
    {
        var all = commands.ToList();
        if (includeRawCommand)
            all.Add(RawCommand);
        Commands = all;
        Measurements = measurements.ToList();
        Prepare = prepare;
    }

    public IReadOnlyList<InstrumentCommand> Commands { get; }

    public IReadOnlyList<InstrumentMeasurement> Measurements { get; }

    // Run once before a programme first uses the instrument, for anything its measurements
    // depend on (e.g. the Fluke 45 must be on its internal trigger for MEAS? to answer).
    public Func<IInstrumentDriver, Task>? Prepare { get; }

    public InstrumentCommand? FindCommand(string? key) => Commands.FirstOrDefault(c => c.Key == key);

    public InstrumentMeasurement? FindMeasurement(string? key) => Measurements.FirstOrDefault(m => m.Key == key);

    // Escape hatch on every instrument: whatever the catalog doesn't cover can still be sent.
    private static readonly InstrumentCommand RawCommand = new()
    {
        Key = "raw",
        Label = "Raw command",
        Help = "Sent exactly as typed, in the instrument's own command language.",
        Parameters =
        [
            new ParameterDefinition { Key = "text", Label = "Command", Kind = ParameterKind.Text },
        ],
        Execute = (driver, args, _) => driver.SendCommandAsync(args.Text("text")),
    };
}

public sealed class InstrumentCommand
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public string? Help { get; init; }
    public IReadOnlyList<ParameterDefinition> Parameters { get; init; } = [];

    // The driver is null for programme-level commands (e.g. Wait) that don't target an instrument.
    public required Func<IInstrumentDriver, ArgumentValues, CancellationToken, Task> Execute { get; init; }

    public ArgumentValues Arguments(IReadOnlyDictionary<string, string>? values) => new(Parameters, values);
}

public sealed class InstrumentMeasurement
{
    public required string Key { get; init; }
    public required string Label { get; init; }

    // Null when it depends on how the instrument is set up (a DMM's reading is volts, amps or
    // ohms depending on its function); the programme's channel says what it should be.
    public string? Unit { get; init; }

    // Null = a reading without a usable number (overload).
    public required Func<IInstrumentDriver, Task<double?>> Read { get; init; }
}

public enum ParameterKind
{
    Number,
    Choice,
    Toggle,
    Text,
}

public sealed record ParameterChoice(string Value, string Label)
{
    public static IReadOnlyList<ParameterChoice> FromEnum<T>(Func<T, string> label) where T : struct, Enum =>
        Enum.GetValues<T>().Select(v => new ParameterChoice(v.ToString(), label(v))).ToList();
}

// One input: a command parameter, a programme setting or a phase setting.
public sealed class ParameterDefinition
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public ParameterKind Kind { get; init; } = ParameterKind.Number;
    public string? Unit { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public string Default { get; init; } = "";
    public string? Help { get; init; }

    // A programme setting offered again each time the programme is started (e.g. how long a
    // run should take), rather than only in the editor.
    public bool AskAtStart { get; init; }

    // Choice options. They may depend on parameters listed *before* this one (a DMM's ranges
    // depend on the function chosen), which is why they're computed from the current values.
    public Func<ArgumentValues, IReadOnlyList<ParameterChoice>>? Choices { get; init; }

    public IReadOnlyList<ParameterChoice> ChoicesFor(ArgumentValues values) => Choices?.Invoke(values) ?? [];

    // A setting whose default is ArgumentValues.Auto is worked out from other settings (a
    // charge current from the capacity) until the user types their own value.
    public bool CanBeAuto => Default == ArgumentValues.Auto;

    // Hidden (and not validated) when this returns false, e.g. a -dV setting under CC/CV charging.
    public Func<ArgumentValues, bool>? AppliesWhen { get; init; }

    public bool AppliesTo(ArgumentValues values) => AppliesWhen?.Invoke(values) ?? true;

    // A further check of the value (e.g. a list typed as text): what's wrong with it, or null.
    public Func<string, string?>? Check { get; init; }
}

// Stored parameter values (strings, invariant culture) read through their definitions, so
// missing values fall back to defaults and a choice that no longer applies (the range after
// the function changed) falls back to one that does.
public sealed class ArgumentValues
{
    private readonly IReadOnlyList<ParameterDefinition> _definitions;
    private readonly IReadOnlyDictionary<string, string> _values;
    private readonly Func<string, string?>? _resolveAuto;
    private readonly HashSet<string> _resolving = [];

    // Stored in place of a value that is worked out from other settings.
    public const string Auto = "auto";

    public ArgumentValues(IReadOnlyList<ParameterDefinition> definitions, IReadOnlyDictionary<string, string>? values,
        Func<string, string?>? resolveAuto = null)
    {
        _definitions = definitions;
        _values = values ?? new Dictionary<string, string>();
        _resolveAuto = resolveAuto;
    }

    public IReadOnlyList<ParameterDefinition> Definitions => _definitions;

    // True when the value is worked out rather than typed in.
    public bool IsAuto(string key)
    {
        var def = Find(key);
        var raw = _values.TryGetValue(key, out var v) ? v : null;
        return (string.IsNullOrWhiteSpace(raw) ? def.Default : raw.Trim()) == Auto;
    }

    private ParameterDefinition Find(string key) =>
        _definitions.FirstOrDefault(d => d.Key == key) ?? throw new KeyNotFoundException($"No parameter '{key}'.");

    // The worked-out value, or "" if it can't be (a setting it depends on isn't valid).
    private string ResolveAuto(string key)
    {
        if (_resolveAuto is null || !_resolving.Add(key))
            return "";
        try
        {
            return _resolveAuto(key) ?? "";
        }
        catch (FormatException)
        {
            return "";
        }
        finally
        {
            _resolving.Remove(key);
        }
    }

    public string this[string key]
    {
        get
        {
            var def = Find(key);
            var raw = _values.TryGetValue(key, out var v) ? v : null;
            if (IsAuto(key))
                raw = ResolveAuto(key);
            if (def.Kind != ParameterKind.Choice)
                return string.IsNullOrWhiteSpace(raw) && def.Kind != ParameterKind.Text && !def.CanBeAuto ? def.Default : raw ?? def.Default;

            var choices = def.ChoicesFor(this);
            if (raw is not null && choices.Any(c => c.Value == raw))
                return raw;
            if (choices.Any(c => c.Value == def.Default))
                return def.Default;
            return choices.Count > 0 ? choices[0].Value : def.Default;
        }
    }

    public double Number(string key) => double.Parse(this[key].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);

    public int Integer(string key) => int.Parse(this[key].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);

    public bool Toggle(string key) => this[key].Trim() is "true" or "True" or "1";

    public T Enum<T>(string key) where T : struct, Enum => System.Enum.Parse<T>(this[key]);

    public string Text(string key) => this[key];

    // reportUnresolvedAuto: false when the settings auto values depend on are already reported
    // as invalid, so one bad capacity doesn't also flag every value worked out from it.
    public IReadOnlyList<string> Validate(bool reportUnresolvedAuto = true)
    {
        var problems = new List<string>();
        foreach (var def in _definitions)
        {
            if (!def.AppliesTo(this))
                continue;
            var value = this[def.Key];
            if (IsAuto(def.Key) && string.IsNullOrWhiteSpace(value))
            {
                if (reportUnresolvedAuto)
                    problems.Add($"{def.Label}: can't be worked out automatically - check the settings it depends on.");
                continue;
            }
            switch (def.Kind)
            {
                case ParameterKind.Number:
                    if (!double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n))
                        problems.Add($"{def.Label}: enter a number.");
                    else if (def.Min is { } min && n < min)
                        problems.Add($"{def.Label}: must be at least {FormatNumber(min)}{UnitSuffix(def)}.");
                    else if (def.Max is { } max && n > max)
                        problems.Add($"{def.Label}: must be at most {FormatNumber(max)}{UnitSuffix(def)}.");
                    break;
                case ParameterKind.Choice:
                    if (def.ChoicesFor(this).Count == 0)
                        problems.Add($"{def.Label}: nothing to choose from.");
                    break;
            }
            if (def.Check?.Invoke(value) is { } problem)
                problems.Add($"{def.Label}: {problem}");
        }
        return problems;
    }

    // "DC V, 30 V range" style one-liner for logs and summaries.
    public string Describe() => string.Join(", ", _definitions.Where(d => d.AppliesTo(this)).Select(d => $"{d.Label} {DisplayValue(d)}"));

    public string DisplayValue(ParameterDefinition def)
    {
        var value = this[def.Key];
        return def.Kind switch
        {
            ParameterKind.Choice => def.ChoicesFor(this).FirstOrDefault(c => c.Value == value)?.Label ?? value,
            ParameterKind.Toggle => Toggle(def.Key) ? "on" : "off",
            ParameterKind.Number => value + UnitSuffix(def),
            _ => $"\"{value}\"",
        };
    }

    // Writes every parameter's effective value back into `values`, in order, so the stored
    // values are explicit (a saved programme doesn't change if a default does) and a choice
    // that stopped applying is replaced by one that does.
    public static void Normalize(IReadOnlyList<ParameterDefinition> definitions, Dictionary<string, string> values)
    {
        var args = new ArgumentValues(definitions, values);
        foreach (var def in definitions)
            values[def.Key] = args.IsAuto(def.Key) ? Auto : args[def.Key];
    }

    public static string FormatNumber(double value) => value.ToString("G", CultureInfo.InvariantCulture);

    private static string UnitSuffix(ParameterDefinition def) => string.IsNullOrEmpty(def.Unit) ? "" : " " + def.Unit;
}
