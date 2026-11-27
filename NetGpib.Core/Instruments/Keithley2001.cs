using System.Globalization;
using System.Text.RegularExpressions;
using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Errors;
using NetGpib.Core.Instruments.Streaming;

namespace NetGpib.Core.Instruments;

// Keithley 2001 (7½ digits) and 2002 (8½ digits) multimeters. Both speak SCPI with the same
// command set, so one driver serves both; they differ in resolution (and in a few ranges the
// common list below leaves out). Written from the 2001/2002 manuals' SCPI command summaries
// (SENSe, INITiate, SYSTem:AZERo, FORMat), checked on the user's meters:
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

// A range by its full scale as sent to ":RANG" (the meter picks the range that covers it).
public readonly record struct KeithleyDmmRange(double FullScale, string Label);

public static class KeithleyDmmRanges
{
    public static IReadOnlyList<KeithleyDmmRange> For(KeithleyDmmFunction function) => function switch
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

    // The listed range a range query's answer corresponds to, if any.
    public static KeithleyDmmRange? Match(KeithleyDmmFunction function, double fullScale) =>
        For(function).Cast<KeithleyDmmRange?>()
            .FirstOrDefault(r => Math.Abs(Math.Log10(r!.Value.FullScale / fullScale)) < 0.1);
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
    double Nplc,
    KeithleyFilter Filter,
    bool Autozero);

public abstract class KeithleyScpiDmm : ScpiInstrumentDriver, IMultimeter, IStreamingInstrument
{
    private static readonly Regex ValueToken = new(@"[+-]?\d+(\.\d*)?[Ee][+-]?\d+", RegexOptions.Compiled);

    protected KeithleyScpiDmm(GpibTransport transport, int address) : base(transport, address)
    {
    }

    // ":DIG" setting n means n-1½ digits: 4 = 3½ ... 8 = 7½ (2001), 9 = 8½ (2002).
    public const int MinDigits = 4;
    public abstract int MaxDigits { get; }

    // *OPC? never answers while the meter free-runs (see ScpiErrorReporter.SyncQuery).
    private static readonly ScpiErrorReporter Reporter = new() { SyncQuery = "*STB?" };

    protected override IErrorReporter? ErrorReporter => Reporter;

    // Integration time in power-line cycles: the speed/noise trade-off.
    public static IReadOnlyList<double> NplcChoices { get; } = [0.01, 0.1, 1, 10];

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
            await QueryDoubleAsync($":SENS:{m}:NPLC?"),
            await GetFilterAsync(f),
            await QueryBoolAsync(":SYST:AZER:STAT?"));
    }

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

    public Task SetNplcAsync(KeithleyDmmFunction function, double nplc) =>
        SendCommandAsync($":SENS:{Mnemonic(function)}:NPLC {FormatNumber(nplc)}");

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
            await QueryBoolAsync($"{p}:ADV:STAT?"),
            await QueryDoubleAsync($"{p}:ADV:NTOL?"));
    }

    public Task SetFilterTypeAsync(KeithleyDmmFunction function, KeithleyFilterType type) =>
        SendCommandAsync($":SENS:{Mnemonic(function)}:AVER:TCON {(type == KeithleyFilterType.Repeating ? "REP" : "MOV")}");

    public Task SetFilterCountAsync(KeithleyDmmFunction function, int count)
    {
        if (count is < KeithleyFilter.MinCount or > KeithleyFilter.MaxCount)
            throw new ArgumentOutOfRangeException(nameof(count), $"Filter count must be {KeithleyFilter.MinCount} to {KeithleyFilter.MaxCount}.");
        return SendCommandAsync($":SENS:{Mnemonic(function)}:AVER:COUN {count}");
    }

    public Task SetAdvancedFilterAsync(KeithleyDmmFunction function, bool enabled) =>
        SendCommandAsync($":SENS:{Mnemonic(function)}:AVER:ADV:STAT {(enabled ? "ON" : "OFF")}");

    public Task SetNoiseWindowAsync(KeithleyDmmFunction function, double percent)
    {
        if (percent is < 0 or > KeithleyFilter.MaxNoiseWindow)
            throw new ArgumentOutOfRangeException(nameof(percent), $"Noise window must be 0 to {KeithleyFilter.MaxNoiseWindow} %.");
        return SendCommandAsync($":SENS:{Mnemonic(function)}:AVER:ADV:NTOL {FormatNumber(percent)}");
    }

    public Task SetAutozeroAsync(bool enabled) =>
        SendCommandAsync($":SYST:AZER:STAT {(enabled ? "ON" : "OFF")}");

    public Task SetFunctionAsync(MultimeterFunction function) => SetFunctionAsync(function switch
    {
        MultimeterFunction.DcVoltage => KeithleyDmmFunction.DcVoltage,
        MultimeterFunction.AcVoltage => KeithleyDmmFunction.AcVoltage,
        MultimeterFunction.DcCurrent => KeithleyDmmFunction.DcCurrent,
        MultimeterFunction.AcCurrent => KeithleyDmmFunction.AcCurrent,
        MultimeterFunction.Resistance => KeithleyDmmFunction.Resistance2Wire,
        _ => throw new NotSupportedException($"{GetType().Name} does not support {function}"),
    });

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

public sealed class Keithley2001 : KeithleyScpiDmm
{
    public Keithley2001(GpibTransport transport, int address) : base(transport, address)
    {
    }

    public override int MaxDigits => 8;

    public static bool MatchesIdn(string idn) => idn.Contains("MODEL 2001", StringComparison.OrdinalIgnoreCase);
}

public sealed class Keithley2002 : KeithleyScpiDmm
{
    public Keithley2002(GpibTransport transport, int address) : base(transport, address)
    {
    }

    public override int MaxDigits => 9;

    public static bool MatchesIdn(string idn) => idn.Contains("MODEL 2002", StringComparison.OrdinalIgnoreCase);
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
        InstrumentReading.Single(address, "reading", KeithleyScpiDmm.ParseReading(raw), raw.Trim());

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
