using System.Globalization;
using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Errors;
using NetGpib.Core.Instruments.Streaming;

namespace NetGpib.Core.Instruments;

// HP / Agilent / Keysight 34401A 6½-digit multimeter. Written from the 34401A User's Guide
// (chapter 4 "Remote Interface Reference" and the SCPI command summary) - NOT YET TRIED on a
// real meter:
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

// A range by its full scale as sent to ":RANG".
public readonly record struct Agilent34401aRange(double FullScale, string Label);

public static class Agilent34401aRanges
{
    public static IReadOnlyList<Agilent34401aRange> For(Agilent34401aFunction function) => function switch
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

    public static Agilent34401aRange? Match(Agilent34401aFunction function, double fullScale) =>
        For(function).Cast<Agilent34401aRange?>()
            .FirstOrDefault(r => Math.Abs(Math.Log10(r!.Value.FullScale / fullScale)) < 0.1);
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

    public Task SetFunctionAsync(MultimeterFunction function) => SetFunctionAsync(function switch
    {
        MultimeterFunction.DcVoltage => Agilent34401aFunction.DcVoltage,
        MultimeterFunction.AcVoltage => Agilent34401aFunction.AcVoltage,
        MultimeterFunction.DcCurrent => Agilent34401aFunction.DcCurrent,
        MultimeterFunction.AcCurrent => Agilent34401aFunction.AcCurrent,
        MultimeterFunction.Resistance => Agilent34401aFunction.Resistance2Wire,
        _ => throw new NotSupportedException($"34401A does not support {function}"),
    });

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

// Push readings: READ? answered via SRQ on MAV, like the Fluke 45 and the Keithleys. The meter
// must take exactly one immediate reading per READ?, so the trigger setup is noted on the
// first start, set to that, and put back afterwards.
public sealed class Agilent34401aStreamProtocol(int address)
    : DeferredQueryProtocol(address, ":READ?", Parse, TimeSpan.FromSeconds(30))
{
    private string? _triggerSource;
    private string? _triggerCount;
    private string? _sampleCount;

    private static InstrumentReading Parse(int address, string raw) =>
        InstrumentReading.Single(address, "reading", Agilent34401A.ParseReading(raw), raw.Trim());

    protected override void OnFirstStart(GpibSession session)
    {
        _triggerSource = session.Query(":TRIG:SOUR?").Trim();
        _triggerCount = session.Query(":TRIG:COUN?").Trim();
        _sampleCount = session.Query(":SAMP:COUN?").Trim();
    }

    protected override void Prepare(GpibSession session)
    {
        session.Write(":TRIG:SOUR IMM");
        session.Write(":TRIG:COUN 1");
        session.Write(":SAMP:COUN 1");
    }

    protected override void Unprepare(GpibSession session)
    {
        if (_triggerSource is { Length: > 0 } source)
            session.Write($":TRIG:SOUR {source}");
        if (_triggerCount is { Length: > 0 } triggers)
            session.Write($":TRIG:COUN {triggers}");
        if (_sampleCount is { Length: > 0 } samples)
            session.Write($":SAMP:COUN {samples}");
    }
}
