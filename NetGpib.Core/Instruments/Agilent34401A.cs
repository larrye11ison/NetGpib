using System.Globalization;
using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Errors;
using NetGpib.Core.Instruments.Streaming;

namespace NetGpib.Core.Instruments;

// HP / Agilent / Keysight 34401A 6½-digit multimeter. Written from the 34401A User's Guide
// (chapter 4 "Remote Interface Reference" and the SCPI command summary), checked on the user's
// HP 34401A (firmware 11-5-3):
//   - SCPI, with an error queue (SYST:ERR?). FUNC? answers "VOLT", "VOLT:AC", "CURR",
//     "CURR:AC", "RES", "FRES", ... (DC functions without ":DC").
//   - Resolution follows the integration time: 0.02 / 0.2 / 1 / 10 / 100 NPLC give 4½ / 5½ /
//     5½ / 6½ / 6½ digits (DC volts, DC current and resistance; AC functions have none).
//   - No INIT:CONT: under remote control the meter sits idle until triggered, and READ? takes
//     one reading with the trigger source immediate and trigger/sample counts of 1.
//   - Readings come back in a fixed format ("+5.00432100E+00") whatever the resolution;
//     overload is +9.90000000E+37.
//   - Device clear only flushes I/O and aborts a measurement; settings are kept.
public enum Agilent34401aFunction
{
    DcVoltage,
    AcVoltage,
    DcCurrent,
    AcCurrent,
    Resistance2Wire,
    Resistance4Wire,
}

public static class Agilent34401aRanges
{
    public static IReadOnlyList<MeterRange> For(Agilent34401aFunction function) => function switch
    {
        Agilent34401aFunction.DcVoltage =>
            [new(0.1, "100 mV"), new(1, "1 V"), new(10, "10 V"), new(100, "100 V"), new(1000, "1000 V")],
        Agilent34401aFunction.AcVoltage =>
            [new(0.1, "100 mV"), new(1, "1 V"), new(10, "10 V"), new(100, "100 V"), new(750, "750 V")],
        Agilent34401aFunction.DcCurrent =>
            [new(0.01, "10 mA"), new(0.1, "100 mA"), new(1, "1 A"), new(3, "3 A")],
        Agilent34401aFunction.AcCurrent =>
            [new(1, "1 A"), new(3, "3 A")],
        Agilent34401aFunction.Resistance2Wire or Agilent34401aFunction.Resistance4Wire =>
        [
            new(100, "100 Ω"), new(1e3, "1 kΩ"), new(10e3, "10 kΩ"), new(100e3, "100 kΩ"),
            new(1e6, "1 MΩ"), new(10e6, "10 MΩ"), new(100e6, "100 MΩ"),
        ],
        _ => [],
    };

    public static MeterRange? Match(Agilent34401aFunction function, double fullScale) =>
        MeterRange.Match(For(function), fullScale);
}

// Nplc is null for the AC functions (no integration time setting); InputHighImpedance (10 GΩ
// on the 100 mV - 10 V ranges instead of 10 MΩ) only applies to DC volts.
public sealed record Agilent34401aState(
    Agilent34401aFunction Function,
    bool AutoRange,
    double Range,
    double? Nplc,
    bool Autozero,
    bool InputHighImpedance);

public sealed class Agilent34401A : ScpiInstrumentDriver, IMultimeter, IStreamingInstrument
{
    public Agilent34401A(GpibTransport transport, int address) : base(transport, address)
    {
    }

    // *OPC? would wait for a measurement to finish; if the meter has been left with an
    // infinite trigger count that never happens (as on the Keithley 2001/2002). *STB? doesn't wait.
    private static readonly ScpiErrorReporter Reporter = new() { SyncQuery = "*STB?" };

    protected override IErrorReporter? ErrorReporter => Reporter;

    public static bool MatchesIdn(string idn)
    {
        var fields = idn.Split(',', StringSplitOptions.TrimEntries);
        return fields.Length >= 2 && fields[1].Equals("34401A", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<double> NplcChoices { get; } = [0.02, 0.2, 1, 10, 100];

    // Display digit positions for an integration time: 4½ -> 5, 5½ -> 6, 6½ -> 7.
    public static int DigitPositions(double nplc) => nplc switch
    {
        < 0.1 => 5,
        < 5 => 6,
        _ => 7,
    };

    public static bool HasIntegrationTime(Agilent34401aFunction f) =>
        f is not (Agilent34401aFunction.AcVoltage or Agilent34401aFunction.AcCurrent);

    public static string Mnemonic(Agilent34401aFunction f) => f switch
    {
        Agilent34401aFunction.DcVoltage => "VOLT:DC",
        Agilent34401aFunction.AcVoltage => "VOLT:AC",
        Agilent34401aFunction.DcCurrent => "CURR:DC",
        Agilent34401aFunction.AcCurrent => "CURR:AC",
        Agilent34401aFunction.Resistance2Wire => "RES",
        Agilent34401aFunction.Resistance4Wire => "FRES",
        _ => throw new ArgumentOutOfRangeException(nameof(f)),
    };

    private static Agilent34401aFunction? ParseFunction(string answer) =>
        answer.Trim().Trim('"').ToUpperInvariant() switch
        {
            "VOLT" or "VOLT:DC" => Agilent34401aFunction.DcVoltage,
            "VOLT:AC" => Agilent34401aFunction.AcVoltage,
            "CURR" or "CURR:DC" => Agilent34401aFunction.DcCurrent,
            "CURR:AC" => Agilent34401aFunction.AcCurrent,
            "RES" => Agilent34401aFunction.Resistance2Wire,
            "FRES" => Agilent34401aFunction.Resistance4Wire,
            _ => null,
        };

    // Null when the meter is on a function this driver doesn't cover (frequency, period,
    // continuity, diode, ratio).
    public async Task<Agilent34401aState?> GetStateAsync()
    {
        if (ParseFunction(await QueryAsync(":FUNC?")) is not { } f)
            return null;
        var m = Mnemonic(f);
        return new Agilent34401aState(
            f,
            await QueryBoolAsync($":SENS:{m}:RANG:AUTO?"),
            await QueryDoubleAsync($":SENS:{m}:RANG?"),
            HasIntegrationTime(f) ? await QueryDoubleAsync($":SENS:{m}:NPLC?") : null,
            await QueryBoolAsync(":SENS:ZERO:AUTO?"),
            await QueryBoolAsync(":INP:IMP:AUTO?"));
    }

    public Task<string> GetFunctionNameAsync() => QueryAsync(":FUNC?");

    public Task SetFunctionAsync(Agilent34401aFunction function) =>
        SendCommandAsync($":FUNC \"{Mnemonic(function)}\"");

    public Task SetAutoRangeAsync(Agilent34401aFunction function) =>
        SendCommandAsync($":SENS:{Mnemonic(function)}:RANG:AUTO ON");

    public Task SetRangeAsync(Agilent34401aFunction function, double fullScale) =>
        SendCommandAsync($":SENS:{Mnemonic(function)}:RANG {FormatNumber(fullScale)}");

    public Task SetNplcAsync(Agilent34401aFunction function, double nplc)
    {
        if (!HasIntegrationTime(function))
            throw new InvalidOperationException("The AC functions have no integration time setting.");
        return SendCommandAsync($":SENS:{Mnemonic(function)}:NPLC {FormatNumber(nplc)}");
    }

    public Task SetAutozeroAsync(bool enabled) =>
        SendCommandAsync($":SENS:ZERO:AUTO {(enabled ? "ON" : "OFF")}");

    // 10 GΩ input on the 100 mV, 1 V and 10 V DC ranges (otherwise 10 MΩ).
    public Task SetInputHighImpedanceAsync(bool enabled) =>
        SendCommandAsync($":INP:IMP:AUTO {(enabled ? "ON" : "OFF")}");

    public Task SetDisplayTextAsync(string? text) =>
        string.IsNullOrEmpty(text)
            ? SendCommandAsync(":DISP:TEXT:CLE")
            : SendCommandAsync($":DISP:TEXT \"{text.Replace("\"", "", StringComparison.Ordinal)}\"");

    // ---- IMultimeter

    private static Agilent34401aFunction ToAgilent(MultimeterFunction function) => function switch
    {
        MultimeterFunction.DcVoltage => Agilent34401aFunction.DcVoltage,
        MultimeterFunction.AcVoltage => Agilent34401aFunction.AcVoltage,
        MultimeterFunction.DcCurrent => Agilent34401aFunction.DcCurrent,
        MultimeterFunction.AcCurrent => Agilent34401aFunction.AcCurrent,
        MultimeterFunction.Resistance => Agilent34401aFunction.Resistance2Wire,
        _ => throw new NotSupportedException($"34401A does not support {function}"),
    };

    public Task SetFunctionAsync(MultimeterFunction function) => SetFunctionAsync(ToAgilent(function));

    public IReadOnlyList<MeterRange> Ranges(MultimeterFunction function) => Agilent34401aRanges.For(ToAgilent(function));

    // 120 % of range.
    public double OverRange => 1.2;

    public Task SetRangeAsync(MultimeterFunction function, double fullScale) => SetRangeAsync(ToAgilent(function), fullScale);

    public Task SetAutoRangeAsync(MultimeterFunction function) => SetAutoRangeAsync(ToAgilent(function));

    // No digital filter, so Best is a longer integration (100 NPLC) instead. DC volts also gets
    // the 10 GΩ input, so the meter doesn't load what it measures.
    private static double PrecisionNplc(MeasurementCare care) => care switch
    {
        MeasurementCare.Quick => 1,
        MeasurementCare.Standard => 10,
        _ => 100,
    };

    public async Task<string> PrepareForPrecisionAsync(MultimeterFunction function, MeasurementCare care)
    {
        var f = ToAgilent(function);
        await SetFunctionAsync(f);
        var done = new List<string>();
        if (HasIntegrationTime(f))
        {
            var nplc = PrecisionNplc(care);
            await SetNplcAsync(f, nplc);
            done.Add($"NPLC {nplc.ToString(CultureInfo.InvariantCulture)}");
        }
        if (f == Agilent34401aFunction.DcVoltage)
        {
            await SetInputHighImpedanceAsync(true);
            done.Add("10 GΩ input");
        }
        try
        {
            await SetAutozeroAsync(true);
            done.Add("autozero on");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            done.Add($"autozero not changed ({ex.Message})");
        }
        return string.Join(", ", done);
    }

    public double Resolution(MultimeterFunction function, double fullScale, MeasurementCare care) =>
        MeterRange.Step(fullScale, DigitPositions(PrecisionNplc(care)));

    // DC volts, 1-year spec (ppm of reading + ppm of range), by range full scale, from the
    // DC characteristics table in the 34401A user's guide.
    public MeterAccuracy DcVoltsAccuracy(double fullScale) => fullScale switch
    {
        <= 0.15 => new(50, 35, "1-year"),
        <= 1.5 => new(40, 7, "1-year"),
        <= 15 => new(35, 5, "1-year"),
        <= 150 => new(45, 6, "1-year"),
        _ => new(45, 10, "1-year"),
    };

    // One reading now. Long timeout: at 100 NPLC a reading takes ~2 s (more with autozero).
    public async Task<double> MeasureAsync() =>
        ParseReading(await QueryAsync(":READ?", GpibTimeout.T10s)) ?? throw new MultimeterOverloadException();

    // null = overload.
    public static double? ParseReading(string raw)
    {
        var first = raw.Split(',')[0].Trim();
        var value = double.Parse(first, NumberStyles.Float, CultureInfo.InvariantCulture);
        return Math.Abs(value) >= 9e37 ? null : value;
    }

    public StreamProtocol CreateStreamProtocol() => new Agilent34401aStreamProtocol(Address);
}

// Push readings, without holding the bus while the meter measures. The 34401A can't use READ?
// answered on MAV (as the Fluke 45 and the Keithleys do): it raises MAV ~60 ms after READ?,
// long before it has a reading, then holds off the handshake until the measurement is done -
// so the whole bus is held for each reading, and at 100 NPLC (3.4 s with autozero) the read
// times out. Instead each reading is "INIT;*OPC": the OPC bit, through *ESE and ESB, raises SRQ
// once the reading is in memory, and FETC? then answers at once.
//
// The meter must take exactly one immediate reading per INIT, so the trigger setup is noted on
// the first start, set to that, and put back afterwards.
public sealed class Agilent34401aStreamProtocol(int address) : StreamProtocol(address)
{
    private const byte StatusEsb = 1 << 5;

    // OPC plus the error bits ScpiErrorReporter uses (60), so errors still raise ESB.
    private const int StreamingEse = 61;
    private const int NormalEse = 60;

    private string? _triggerSource;
    private string? _triggerCount;
    private string? _sampleCount;
    private bool _outstanding;
    private bool _resume;

    // 100 NPLC with autozero takes 3.4 s a reading.
    public override TimeSpan Patience => TimeSpan.FromSeconds(30);

    protected override void OnFirstStart(GpibSession session)
    {
        _triggerSource = session.Query(":TRIG:SOUR?").Trim();
        _triggerCount = session.Query(":TRIG:COUN?").Trim();
        _sampleCount = session.Query(":SAMP:COUN?").Trim();
    }

    protected override void Apply(GpibSession session, StreamMode mode)
    {
        Cancel(session);
        session.Write(":TRIG:SOUR IMM");
        session.Write(":TRIG:COUN 1");
        session.Write(":SAMP:COUN 1");
        session.Write("*CLS");
        session.Write("*SRE 32");
        if (mode == StreamMode.Continuous)
            Begin(session);
    }

    protected override void Restore(GpibSession session)
    {
        Cancel(session);
        session.Write("*SRE 0");
        session.Write($"*ESE {NormalEse}");
        if (_triggerSource is { Length: > 0 } source)
            session.Write($":TRIG:SOUR {source}");
        if (_triggerCount is { Length: > 0 } triggers)
            session.Write($":TRIG:COUN {triggers}");
        if (_sampleCount is { Length: > 0 } samples)
            session.Write($":SAMP:COUN {samples}");
    }

    public override void Trigger(GpibSession session)
    {
        if (!_outstanding)
            Begin(session);
    }

    public override InstrumentReading? Service(GpibSession session, byte status)
    {
        if (!_outstanding || (status & StatusEsb) == 0)
            return null;
        _outstanding = false;
        var raw = session.Query(":FETC?").Trim();
        if (Mode == StreamMode.Continuous)
            Begin(session);
        return InstrumentReading.Single(Address, "reading", Agilent34401A.ParseReading(raw), raw);
    }

    public override void BeforeExchange(GpibSession session)
    {
        _resume = _outstanding;
        Cancel(session);
    }

    public override void AfterExchange(GpibSession session)
    {
        if (_resume && Mode != StreamMode.Off)
            Begin(session);
        _resume = false;
    }

    public override void Rearm(GpibSession session)
    {
        var wanted = _outstanding || Mode == StreamMode.Continuous;
        Apply(session, Mode);
        if (wanted && !_outstanding)
            Begin(session);
    }

    private void Begin(GpibSession session)
    {
        // *CLS so ESB can only mean this reading is done (any exchange in between - the only
        // source of errors - is cancelled first and checks its own errors), which saves an *ESR?
        // per reading. *ESE every time: a driver's first exchange (e.g. a page reload while
        // streaming) sets it back to the error bits only.
        session.Write($"*CLS;*ESE {StreamingEse};:INIT;*OPC");
        _outstanding = true;
    }

    // Device clear aborts the measurement; *CLS drops the pending *OPC and clears ESR.
    private void Cancel(GpibSession session)
    {
        if (!_outstanding)
            return;
        _outstanding = false;
        session.Clear();
        session.Write("*CLS");
    }
}
