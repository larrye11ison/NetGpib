using System.Globalization;
using System.Text.RegularExpressions;
using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Errors;
using NetGpib.Core.Instruments.Streaming;

namespace NetGpib.Core.Instruments;

// The Keithley SCPI multimeters (2001, 2002, 2700) share a command layout, checked on the
// user's 2001 and 2002:
//   - Every function has its own range, digits, NPLC and filter settings, kept across
//     function changes, so each command names the function (":SENS:VOLT:DC:DIG 8").
//   - The front panel normally free-runs (INIT:CONT ON). READ? needs that off (it starts a
//     measurement itself, and is refused with -213 "Init ignored" otherwise), so streaming
//     turns it off and back on afterwards; FETC? returns the latest free-running reading.
//   - Overflow reads back as +9.9E37.
public enum KeithleyDmmFunction
{
    DcVoltage,
    AcVoltage,
    DcCurrent,
    AcCurrent,
    Resistance2Wire,
    Resistance4Wire,
}

public static class KeithleyDmmRanges
{
    public static IReadOnlyList<MeterRange> For(KeithleyDmmFunction function) => function switch
    {
        KeithleyDmmFunction.DcVoltage =>
            [new(0.2, "200 mV"), new(2, "2 V"), new(20, "20 V"), new(200, "200 V"), new(1000, "1000 V")],
        KeithleyDmmFunction.AcVoltage =>
            [new(0.2, "200 mV"), new(2, "2 V"), new(20, "20 V"), new(200, "200 V"), new(750, "750 V")],
        KeithleyDmmFunction.DcCurrent or KeithleyDmmFunction.AcCurrent =>
            [new(200e-6, "200 µA"), new(2e-3, "2 mA"), new(20e-3, "20 mA"), new(200e-3, "200 mA"), new(2, "2 A")],
        KeithleyDmmFunction.Resistance2Wire =>
        [
            new(20, "20 Ω"), new(200, "200 Ω"), new(2e3, "2 kΩ"), new(20e3, "20 kΩ"), new(200e3, "200 kΩ"),
            new(2e6, "2 MΩ"), new(20e6, "20 MΩ"), new(200e6, "200 MΩ"), new(1e9, "1 GΩ"),
        ],
        KeithleyDmmFunction.Resistance4Wire =>
            [new(20, "20 Ω"), new(200, "200 Ω"), new(2e3, "2 kΩ"), new(20e3, "20 kΩ"), new(200e3, "200 kΩ")],
        _ => [],
    };
}

// Moving: each reading is the average of the last Count conversions (a reading per conversion
// once the window is full). Repeating: Count new conversions are averaged for each reading.
public enum KeithleyFilterType
{
    Moving,
    Repeating,
}

// The averaging filter of one function. Advanced: conversions further than NoiseWindow (% of
// range) from the average restart it, so a step in the input comes through at once.
public sealed record KeithleyFilter(bool Enabled, KeithleyFilterType Type, int Count, bool Advanced, double NoiseWindow)
{
    public const int MinCount = 1;
    public const int MaxCount = 100;
    public const double MaxNoiseWindow = 100;
}

public sealed record KeithleyDmmState(
    KeithleyDmmFunction Function,
    bool AutoRange,
    double Range,
    int Digits,
    double? Nplc,
    KeithleyFilter Filter,
    bool Autozero,
    double? Bandwidth = null);

// What the Keithley SCPI multimeters have in common: the same SENSe
// command layout, per-function settings, trigger model and reading format. Where they differ
// (ranges, resolution, integration times, the filter's noise window, AC bandwidth) is in the
// virtual members below.
public abstract class KeithleyDmm : ScpiInstrumentDriver, IMultimeter, IStreamingInstrument
{
    private static readonly Regex ValueToken = new(@"[+-]?\d+(\.\d*)?[Ee][+-]?\d+", RegexOptions.Compiled);

    protected KeithleyDmm(GpibTransport transport, int address) : base(transport, address)
    {
    }

    // ":DIG" setting n means n-1½ digits: 4 = 3½ ... 7 = 6½ (2700), 8 = 7½ (2001), 9 = 8½ (2002).
    public const int MinDigits = 4;
    public abstract int MaxDigits { get; }

    // *OPC? never answers while the meter free-runs (see ScpiErrorReporter.SyncQuery).
    private static readonly ScpiErrorReporter Reporter = new() { SyncQuery = "*STB?" };

    protected override IErrorReporter? ErrorReporter => Reporter;

    public virtual IReadOnlyList<MeterRange> Ranges(KeithleyDmmFunction function) => KeithleyDmmRanges.For(function);

    // The listed range a range query's answer corresponds to, if any.
    public MeterRange? MatchRange(KeithleyDmmFunction function, double fullScale) =>
        MeterRange.Match(Ranges(function), fullScale);

    // Integration time in power-line cycles: the speed/noise trade-off.
    public static IReadOnlyList<double> DefaultNplcs { get; } = [0.01, 0.1, 1, 10];
    public virtual IReadOnlyList<double> NplcChoices => DefaultNplcs;

    // False where the function has no integration time setting (AC on the 2700).
    public virtual bool HasNplc(KeithleyDmmFunction function) => true;

    // 2001/2002: the filter's noise window is switched on and off on its own (AVER:ADV:STAT),
    // 0-100 %. 2700: it is always in force (AVER:WIND), 0-10 %.
    public virtual bool HasAdvancedFilterSwitch => true;
    public virtual double MaxNoiseWindow => KeithleyFilter.MaxNoiseWindow;
    protected virtual string NoiseWindowHeader => "AVER:ADV:NTOL";

    // AC detector bandwidth choices (Hz); empty where the meter has no such setting.
    public virtual IReadOnlyList<double> BandwidthChoices => [];

    // The step a reading is shown to for this setup, or null where the meter already sends
    // its readings rounded to its digits setting (2001/2002: "+5.0043300E+00").
    public virtual double? ReadingStep(KeithleyDmmState state, double reading) => null;

    public bool HasBandwidth(KeithleyDmmFunction function) =>
        BandwidthChoices.Count > 0 && function is KeithleyDmmFunction.AcVoltage or KeithleyDmmFunction.AcCurrent;

    public static string Mnemonic(KeithleyDmmFunction f) => f switch
    {
        KeithleyDmmFunction.DcVoltage => "VOLT:DC",
        KeithleyDmmFunction.AcVoltage => "VOLT:AC",
        KeithleyDmmFunction.DcCurrent => "CURR:DC",
        KeithleyDmmFunction.AcCurrent => "CURR:AC",
        KeithleyDmmFunction.Resistance2Wire => "RES",
        KeithleyDmmFunction.Resistance4Wire => "FRES",
        _ => throw new ArgumentOutOfRangeException(nameof(f)),
    };

    private static KeithleyDmmFunction? ParseFunction(string answer)
    {
        var m = answer.Trim().Trim('"').ToUpperInvariant();
        foreach (var f in Enum.GetValues<KeithleyDmmFunction>())
            if (Mnemonic(f) == m)
                return f;
        return null;
    }

    // The meter's setup for its current function. Null when it's on a function this driver
    // doesn't cover (frequency, temperature, ...).
    public async Task<KeithleyDmmState?> GetStateAsync()
    {
        var answer = await QueryAsync(":SENS:FUNC?");
        if (ParseFunction(answer) is not { } f)
            return null;
        var m = Mnemonic(f);
        return new KeithleyDmmState(
            f,
            await QueryBoolAsync($":SENS:{m}:RANG:AUTO?"),
            await QueryDoubleAsync($":SENS:{m}:RANG?"),
            (int)Math.Round(await QueryDoubleAsync($":SENS:{m}:DIG?")),
            HasNplc(f) ? await QueryDoubleAsync($":SENS:{m}:NPLC?") : null,
            await GetFilterAsync(f),
            await QueryBoolAsync(":SYST:AZER:STAT?"),
            HasBandwidth(f) ? await QueryDoubleAsync($":SENS:{m}:DET:BAND?") : null);
    }

    public Task SetBandwidthAsync(KeithleyDmmFunction function, double hertz) => !HasBandwidth(function)
        ? throw new NotSupportedException($"This meter has no bandwidth setting for {function}.")
        : SendCommandAsync($":SENS:{Mnemonic(function)}:DET:BAND {FormatNumber(hertz)}");

    // The raw answer to ":SENS:FUNC?", for showing which unsupported function it's on.
    public Task<string> GetFunctionNameAsync() => QueryAsync(":SENS:FUNC?");

    public Task SetFunctionAsync(KeithleyDmmFunction function) =>
        SendCommandAsync($":SENS:FUNC '{Mnemonic(function)}'");

    public Task SetAutoRangeAsync(KeithleyDmmFunction function) =>
        SendCommandAsync($":SENS:{Mnemonic(function)}:RANG:AUTO ON");

    public Task SetRangeAsync(KeithleyDmmFunction function, double fullScale) =>
        SendCommandAsync($":SENS:{Mnemonic(function)}:RANG {FormatNumber(fullScale)}");

    public Task SetDigitsAsync(KeithleyDmmFunction function, int digits)
    {
        if (digits < MinDigits || digits > MaxDigits)
            throw new ArgumentOutOfRangeException(nameof(digits), $"Digits must be {MinDigits} to {MaxDigits}.");
        return SendCommandAsync($":SENS:{Mnemonic(function)}:DIG {digits}");
    }

    public Task SetNplcAsync(KeithleyDmmFunction function, double nplc) => !HasNplc(function)
        ? throw new NotSupportedException($"This meter has no integration time setting for {function}.")
        : SendCommandAsync($":SENS:{Mnemonic(function)}:NPLC {FormatNumber(nplc)}");

    public Task SetFilterAsync(KeithleyDmmFunction function, bool enabled) =>
        SendCommandAsync($":SENS:{Mnemonic(function)}:AVER:STAT {(enabled ? "ON" : "OFF")}");

    public async Task<KeithleyFilter> GetFilterAsync(KeithleyDmmFunction function)
    {
        var p = $":SENS:{Mnemonic(function)}:AVER";
        return new KeithleyFilter(
            await QueryBoolAsync($"{p}:STAT?"),
            (await QueryAsync($"{p}:TCON?")).Trim().StartsWith("REP", StringComparison.OrdinalIgnoreCase)
                ? KeithleyFilterType.Repeating : KeithleyFilterType.Moving,
            (int)Math.Round(await QueryDoubleAsync($"{p}:COUN?")),
            !HasAdvancedFilterSwitch || await QueryBoolAsync($"{p}:ADV:STAT?"),
            await QueryDoubleAsync($":SENS:{Mnemonic(function)}:{NoiseWindowHeader}?"));
    }

    public Task SetFilterTypeAsync(KeithleyDmmFunction function, KeithleyFilterType type) =>
        SendCommandAsync($":SENS:{Mnemonic(function)}:AVER:TCON {(type == KeithleyFilterType.Repeating ? "REP" : "MOV")}");

    public Task SetFilterCountAsync(KeithleyDmmFunction function, int count)
    {
        if (count is < KeithleyFilter.MinCount or > KeithleyFilter.MaxCount)
            throw new ArgumentOutOfRangeException(nameof(count), $"Filter count must be {KeithleyFilter.MinCount} to {KeithleyFilter.MaxCount}.");
        return SendCommandAsync($":SENS:{Mnemonic(function)}:AVER:COUN {count}");
    }

    public Task SetAdvancedFilterAsync(KeithleyDmmFunction function, bool enabled) => !HasAdvancedFilterSwitch
        ? throw new NotSupportedException("This meter's noise window can't be switched off.")
        : SendCommandAsync($":SENS:{Mnemonic(function)}:AVER:ADV:STAT {(enabled ? "ON" : "OFF")}");

    public Task SetNoiseWindowAsync(KeithleyDmmFunction function, double percent)
    {
        if (percent < 0 || percent > MaxNoiseWindow)
            throw new ArgumentOutOfRangeException(nameof(percent), $"Noise window must be 0 to {MaxNoiseWindow} %.");
        return SendCommandAsync($":SENS:{Mnemonic(function)}:{NoiseWindowHeader} {FormatNumber(percent)}");
    }

    public Task SetAutozeroAsync(bool enabled) =>
        SendCommandAsync($":SYST:AZER:STAT {(enabled ? "ON" : "OFF")}");

    // ---- IMultimeter

    private KeithleyDmmFunction ToKeithley(MultimeterFunction function) => function switch
    {
        MultimeterFunction.DcVoltage => KeithleyDmmFunction.DcVoltage,
        MultimeterFunction.AcVoltage => KeithleyDmmFunction.AcVoltage,
        MultimeterFunction.DcCurrent => KeithleyDmmFunction.DcCurrent,
        MultimeterFunction.AcCurrent => KeithleyDmmFunction.AcCurrent,
        MultimeterFunction.Resistance => KeithleyDmmFunction.Resistance2Wire,
        _ => throw new NotSupportedException($"{GetType().Name} does not support {function}"),
    };

    public Task SetFunctionAsync(MultimeterFunction function) => SetFunctionAsync(ToKeithley(function));

    public IReadOnlyList<MeterRange> Ranges(MultimeterFunction function) => Ranges(ToKeithley(function));

    // 2001/2002: 5 % over range (210 mV on the 200 mV range).
    public virtual double OverRange => 1.05;

    public Task SetRangeAsync(MultimeterFunction function, double fullScale) => SetRangeAsync(ToKeithley(function), fullScale);

    public Task SetAutoRangeAsync(MultimeterFunction function) => SetAutoRangeAsync(ToKeithley(function));

    // Quick: 1 NPLC. Standard: the longest up to 10 (10 on the 2001/2002, 5 on the 2700).
    // Best: that and the repeating filter averaging 10 conversions per reading.
    public async Task<string> PrepareForPrecisionAsync(MultimeterFunction function, MeasurementCare care)
    {
        var f = ToKeithley(function);
        await SetFunctionAsync(f);
        string autozero;
        // Seen refused with -221 "Settings conflict" on a later phase although it was accepted
        // (and stays on) from the first; not worth failing a run over.
        try
        {
            await SetAutozeroAsync(true);
            autozero = "autozero on";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            autozero = $"autozero not changed ({ex.Message})";
        }
        await SetDigitsAsync(f, MaxDigits);
        var done = new List<string> { $"{MaxDigits - 1}½ digits" };
        if (HasNplc(f))
        {
            var nplc = care == MeasurementCare.Quick ? 1 : NplcChoices.Where(n => n <= 10).Max();
            await SetNplcAsync(f, nplc);
            done.Add($"NPLC {nplc.ToString(CultureInfo.InvariantCulture)}");
        }
        var filter = care == MeasurementCare.Best;
        if (filter)
        {
            await SetFilterTypeAsync(f, KeithleyFilterType.Repeating);
            await SetFilterCountAsync(f, 10);
        }
        await SetFilterAsync(f, filter);
        done.Add(autozero);
        done.Add(filter ? "filter repeating ×10" : "filter off");
        return string.Join(", ", done);
    }

    // PrepareForPrecisionAsync sets the most digits.
    public double Resolution(MultimeterFunction function, double fullScale, MeasurementCare care) =>
        MeterRange.Step(fullScale, MaxDigits);

    public abstract MeterAccuracy DcVoltsAccuracy(double fullScale);

    // Free-running (the front panel's normal state): the latest reading. Otherwise one taken
    // now. Long timeout: the repeating filter at 100 conversions and 10 NPLC takes about a minute.
    public async Task<double> MeasureAsync()
    {
        var query = await QueryBoolAsync(":INIT:CONT?") ? ":FETC?" : ":READ?";
        return ParseReading(await QueryAsync(query, GpibTimeout.T100s)) ?? throw new MultimeterOverloadException();
    }

    // The first number in the answer, whatever data elements (units, timestamp, reading
    // number) the meter is set to add after it. null = overflow.
    public static double? ParseReading(string raw)
    {
        var match = ValueToken.Match(raw);
        if (!match.Success)
            throw new IOException($"Could not parse a reading from the Keithley: '{raw}'");
        var value = double.Parse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture);
        return Math.Abs(value) >= 9e37 ? null : value;
    }

    public StreamProtocol CreateStreamProtocol() => new KeithleyDmmStreamProtocol(Address);
}

// Push readings: free-running off, then READ? (one fresh measurement), answered via SRQ on MAV
// like the Fluke 45 - the bus is free while it integrates. Continuous mode re-sends READ? as
// soon as each answer is read. Device clear only flushes I/O on these (IEEE 488.2).
// Patience 150 s: the repeating filter at its 100-conversion maximum and 10 NPLC takes about a
// minute a reading.
public sealed class KeithleyDmmStreamProtocol(int address)
    : DeferredQueryProtocol(address, ":READ?", Parse, TimeSpan.FromSeconds(150))
{
    private bool _wasFreeRunning = true;
    private string? _triggerSource;
    private string? _triggerCount;

    private static InstrumentReading Parse(int address, string raw) =>
        InstrumentReading.Single(address, "reading", KeithleyDmm.ParseReading(raw), raw.Trim());

    // READ? only answers once the trigger model finishes, so it needs one immediate trigger.
    // Free-running from the front panel, the trigger count is usually infinite (the 2002 came
    // with "+9.9e37"): READ? then never answers, and every query after it is refused with
    // -410 "Query interrupted". So note the trigger setup here and put it back in Unprepare.
    protected override void OnFirstStart(GpibSession session)
    {
        _wasFreeRunning = session.Query(":INIT:CONT?").Trim() is "1" or "ON";
        _triggerSource = session.Query(":TRIG:SOUR?").Trim();
        _triggerCount = session.Query(":TRIG:COUN?").Trim();
    }

    protected override void Prepare(GpibSession session)
    {
        session.Write(":INIT:CONT OFF");
        session.Write(":ABOR");
        session.Write(":TRIG:SOUR IMM");
        session.Write(":TRIG:COUN 1");
    }

    protected override void Unprepare(GpibSession session)
    {
        if (_triggerSource is { Length: > 0 } source)
            session.Write($":TRIG:SOUR {source}");
        if (_triggerCount is { Length: > 0 } count)
            session.Write($":TRIG:COUN {count}");
        if (_wasFreeRunning)
            session.Write(":INIT:CONT ON");
    }
}
