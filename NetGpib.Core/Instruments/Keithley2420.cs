using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Streaming;
using UnitsNet;

namespace NetGpib.Core.Instruments;

// What the 2420 sources; the other quantity is its compliance limit (and measured).
public enum SmuSource
{
    Voltage,
    Current,
}

// What the output does while it's off (OUTP:SMOD), from the 2400-series manual section 13:
//   - Normal: V-source at 0 V, current limit 0.5 % of the current range's full scale. Still
//     connected - a battery left on it slowly discharges into it.
//   - HighImpedance: the output relay opens and disconnects the terminals.
//   - Zero: V-source at 0 V with the full compliance limit (sinks hard from a battery!).
//   - Guard: for 6-wire guarded ohms.
public enum SmuOutputOffState
{
    Normal,
    HighImpedance,
    Zero,
    Guard,
}

// One measurement: both quantities (the sourced one is measured too, at the terminals or
// the sense leads) and whether the output was being held at its limit.
public sealed record SmuReading(double? Voltage, double? Current, bool InCompliance, bool InRangeCompliance);

public sealed record Keithley2420State(
    bool Output,
    SmuSource Source,
    double Level,
    bool SourceAutoRange,
    double SourceRange,
    double Compliance,
    bool FixedMode,
    double Nplc,
    bool RemoteSense,
    bool RearTerminals,
    SmuOutputOffState OffState);

// Keithley 2420 3 A SourceMeter (2400 series): a 4-quadrant source-measure unit, ±63 V / ±3.15 A
// (60 W: 3.15 A up to 21 V, 1.05 A up to 63 V). Checked on the user's unit (firmware C15, 1999):
//   - Measures only while its output is on: READ? with the output off is refused with error
//     803 "Not permitted with OUTPUT off" and never answered.
//   - Range queries answer 105 % of the nominal range ("21.00" for the 20 V range).
//   - Readings come as the elements FORM:ELEM lists; this driver sets VOLT,CURR,STAT and turns
//     on measuring both voltage and current (SENS:FUNC:CONC ON), so every reading has both.
//   - Status element bit 3 = in (real) compliance, bit 16 = in range compliance.
//
// As an IPowerSupply it's a voltage source with a current limit (its compliance) - which,
// being a 4-quadrant SMU, also sinks: 0 V with a 1 A limit discharges a battery at 1 A.
public sealed class Keithley2420 : ScpiInstrumentDriver, IPowerSupply, IVoltageSource, IStreamingInstrument
{
    public Keithley2420(GpibTransport transport, int address) : base(transport, address)
    {
    }

    public static bool MatchesIdn(string idn) => idn.Contains("MODEL 2420", StringComparison.OrdinalIgnoreCase);

    public const double MaxVolts = 63;
    public const double MaxAmps = 3.15;
    public const double MinCurrentLimit = 10e-9;
    public const double MinVoltageLimit = 200e-6;

    public static IReadOnlyList<MeterRange> VoltageRanges { get; } =
        [new(0.2, "200 mV"), new(2, "2 V"), new(20, "20 V"), new(60, "60 V")];

    public static IReadOnlyList<MeterRange> CurrentRanges { get; } =
    [
        new(10e-6, "10 µA"), new(100e-6, "100 µA"), new(1e-3, "1 mA"), new(10e-3, "10 mA"),
        new(100e-3, "100 mA"), new(1, "1 A"), new(3, "3 A"),
    ];

    public static IReadOnlyList<MeterRange> Ranges(SmuSource source) =>
        source == SmuSource.Voltage ? VoltageRanges : CurrentRanges;

    // NPLC is one setting for every function on the 2400 series: 0.01 to 10.
    public static IReadOnlyList<double> Nplcs { get; } = [0.01, 0.1, 1, 10];

    private const int StatusCompliance = 1 << 3;
    private const int StatusRangeCompliance = 1 << 16;

    // Status element bit 3 or 16.
    public static bool IsCompliance(long status) => (status & StatusCompliance) != 0;
    public static bool IsRangeCompliance(long status) => (status & StatusRangeCompliance) != 0;

    // SOUR:VOLT / SOUR:CURR, and the SENSe function whose PROTection is the limit.
    public static string SourceMnemonic(SmuSource s) => s == SmuSource.Voltage ? "VOLT" : "CURR";
    public static string LimitMnemonic(SmuSource s) => s == SmuSource.Voltage ? "CURR" : "VOLT";

    public static string OffStateMnemonic(SmuOutputOffState s) => s switch
    {
        SmuOutputOffState.HighImpedance => "HIMP",
        SmuOutputOffState.Zero => "ZERO",
        SmuOutputOffState.Guard => "GUAR",
        _ => "NORM",
    };

    private static SmuOutputOffState ParseOffState(string answer) => answer.Trim().ToUpperInvariant() switch
    {
        var s when s.StartsWith("HIMP") => SmuOutputOffState.HighImpedance,
        var s when s.StartsWith("ZERO") => SmuOutputOffState.Zero,
        var s when s.StartsWith("GUAR") => SmuOutputOffState.Guard,
        _ => SmuOutputOffState.Normal,
    };

    // ------------------------------------------------------------------ state

    public async Task<Keithley2420State> GetStateAsync()
    {
        var source = (await QueryAsync(":SOUR:FUNC?")).Trim().StartsWith("CURR", StringComparison.OrdinalIgnoreCase)
            ? SmuSource.Current
            : SmuSource.Voltage;
        var s = SourceMnemonic(source);
        return new Keithley2420State(
            await QueryBoolAsync(":OUTP?"),
            source,
            await QueryDoubleAsync($":SOUR:{s}?"),
            await QueryBoolAsync($":SOUR:{s}:RANG:AUTO?"),
            await QueryDoubleAsync($":SOUR:{s}:RANG?"),
            await QueryDoubleAsync($":SENS:{LimitMnemonic(source)}:PROT?"),
            (await QueryAsync($":SOUR:{s}:MODE?")).Trim().StartsWith("FIX", StringComparison.OrdinalIgnoreCase),
            await QueryDoubleAsync(":SENS:CURR:NPLC?"),
            await QueryBoolAsync(":SYST:RSEN?"),
            (await QueryAsync(":ROUT:TERM?")).Trim().StartsWith("REAR", StringComparison.OrdinalIgnoreCase),
            ParseOffState(await QueryAsync(":OUTP:SMOD?")));
    }

    // ------------------------------------------------------------------ source

    // Source function, range (null = auto), level and limit together, in an order the 2420
    // accepts: a fixed range before the level it has to hold; the limit last, as what it may
    // be depends on the source range (1.05 A at most on the 60 V range). Fixed mode, so a
    // reading never runs a sweep left set up on the front panel.
    public async Task SetSourceAsync(SmuSource source, double level, double limit, double? range)
    {
        var s = SourceMnemonic(source);
        await SendCommandAsync($":SOUR:FUNC {s}");
        await SendCommandAsync($":SOUR:{s}:MODE FIX");
        if (range is { } fixedRange)
            await SendCommandAsync($":SOUR:{s}:RANG {FormatNumber(fixedRange)}");
        else
            await SendCommandAsync($":SOUR:{s}:RANG:AUTO ON");
        await SendCommandAsync($":SOUR:{s}:LEV {FormatNumber(level)}");
        await SetLimitAsync(source, limit);
    }

    // The compliance limit on the other quantity. The measurement range of the limited quantity
    // goes to auto: on a fixed range below the limit, the 2420 limits at the range instead
    // ("range compliance").
    public async Task SetLimitAsync(SmuSource source, double limit)
    {
        var l = LimitMnemonic(source);
        await SendCommandAsync($":SENS:{l}:RANG:AUTO ON");
        await SendCommandAsync($":SENS:{l}:PROT {FormatNumber(limit)}");
    }

    public Task SetOutputEnabledAsync(bool enabled) => SendCommandAsync(enabled ? ":OUTP ON" : ":OUTP OFF");

    public Task<bool> GetOutputEnabledAsync() => QueryBoolAsync(":OUTP?");

    public Task SetNplcAsync(double nplc)
    {
        if (nplc is < 0.01 or > 10)
            throw new ArgumentOutOfRangeException(nameof(nplc), "NPLC must be 0.01 to 10.");
        return SendCommandAsync($":SENS:CURR:NPLC {FormatNumber(nplc)}");
    }

    public Task SetRemoteSenseAsync(bool fourWire) => SendCommandAsync($":SYST:RSEN {(fourWire ? "ON" : "OFF")}");

    public Task SetRearTerminalsAsync(bool rear) => SendCommandAsync($":ROUT:TERM {(rear ? "REAR" : "FRON")}");

    public Task SetOutputOffStateAsync(SmuOutputOffState state) => SendCommandAsync($":OUTP:SMOD {OffStateMnemonic(state)}");

    // ------------------------------------------------------------------ measuring

    // The setup every reading needs (see the class comment), sent before taking one. All of
    // it is harmless to repeat, and none of it touches the output.
    internal static readonly string[] ReadingSetup =
    [
        ":SENS:FUNC:CONC ON",
        ":SENS:FUNC:ON \"VOLT\",\"CURR\"",
        ":FORM:ELEM VOLT,CURR,STAT",
        ":ARM:SOUR IMM",
        ":ARM:COUN 1",
        ":TRIG:SOUR IMM",
        ":TRIG:COUN 1",
    ];

    // One reading now. Throws if the output is off (the 2420 can't measure then).
    public Task<SmuReading> MeasureAsync() =>
        ExchangeAsync("READ?", s =>
        {
            if (s.Query(":OUTP?").Trim() is not ("1" or "ON"))
                throw new InvalidOperationException("The 2420's output is off - it only measures while the output is on.");
            foreach (var command in ReadingSetup)
                s.Write(command);
            return ParseSmuReading(s.Query(":READ?"));
        }, GpibTimeout.T100s);

    // "+5.000000E+00,+1.234000E-03,+1.843200E+04": voltage, current, status. Overflow is
    // +9.9E37 (null).
    public static SmuReading ParseSmuReading(string raw)
    {
        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length < 3)
            throw new IOException($"Expected voltage,current,status from the 2420, got '{raw}'");
        var status = (long)ParseDouble(parts[2]);
        return new SmuReading(Value(parts[0]), Value(parts[1]), IsCompliance(status), IsRangeCompliance(status));

        static double? Value(string text)
        {
            var v = ParseDouble(text);
            return Math.Abs(v) >= 9e37 ? null : v;
        }
    }

    // ------------------------------------------------------------------ IPowerSupply

    // A voltage source with a current limit. Switching to the voltage source only happens if
    // it's on the current source; the source range goes to auto so any level fits.
    public async Task SetVoltageAsync(ElectricPotential voltage)
    {
        if (!(await QueryAsync(":SOUR:FUNC?")).Trim().StartsWith("VOLT", StringComparison.OrdinalIgnoreCase))
            await SendCommandAsync(":SOUR:FUNC VOLT");
        await SendCommandAsync(":SOUR:VOLT:MODE FIX");
        await SendCommandAsync(":SOUR:VOLT:RANG:AUTO ON");
        await SendCommandAsync($":SOUR:VOLT:LEV {FormatNumber(voltage.Volts)}");
    }

    public Task SetCurrentAsync(ElectricCurrent current) => SetLimitAsync(SmuSource.Voltage, current.Amperes);

    public async Task<ElectricPotential> MeasureVoltageAsync() =>
        ElectricPotential.FromVolts((await MeasureAsync()).Voltage ?? throw new MultimeterOverloadException());

    public async Task<ElectricCurrent> MeasureCurrentAsync() =>
        ElectricCurrent.FromAmperes((await MeasureAsync()).Current ?? throw new MultimeterOverloadException());

    public async Task<ElectricPotential> GetVoltageSetpointAsync() =>
        ElectricPotential.FromVolts(await QueryDoubleAsync(":SOUR:VOLT?"));

    public async Task<ElectricCurrent> GetCurrentSetpointAsync() =>
        ElectricCurrent.FromAmperes(await QueryDoubleAsync(":SENS:CURR:PROT?"));

    // ------------------------------------------------------------------ IVoltageSource

    // The current limit a voltage is sourced with: plenty for meters' inputs and other
    // high-impedance loads, small enough to be harmless into anything else.
    public const double VoltageSourceCurrentLimit = 1e-3;

    public double MaxSourceVolts => MaxVolts;

    public bool CanSourceNegative => true;

    public async Task SourceVoltsAsync(double volts)
    {
        await SetSourceAsync(SmuSource.Voltage, volts, VoltageSourceCurrentLimit, range: null);
        await SetOutputEnabledAsync(true);
    }

    public Task SourceOffAsync() => SetOutputEnabledAsync(false);

    public StreamProtocol CreateStreamProtocol() => new Keithley2420StreamProtocol(Address);
}

// Push readings: ":OUTP?" first, then - only if the output is on - ":READ?", each answered via
// SRQ on MAV so the bus is free while the 2420 measures. With the output off there's nothing to
// measure: a reading without values (and "output" 0) is published, and the next check is made a
// second later (from Tick) rather than straight away, so an idle SMU doesn't keep the bus busy.
//
// SRQ is also raised on ESB, for the output being switched off (front panel) between the two
// queries: READ? is then refused with error 803 and never answered.
public sealed class Keithley2420StreamProtocol(int address) : StreamProtocol(address)
{
    private const byte StatusMav = 1 << 4;
    private const byte StatusEsb = 1 << 5;
    private static readonly TimeSpan OffRecheck = TimeSpan.FromSeconds(1);

    private enum Waiting
    {
        Nothing,
        Output,
        Reading,
    }

    private Waiting _waiting;
    private bool _resume;
    private DateTimeOffset? _recheckAt;

    // A reading takes at most about a minute (10 NPLC with the filter at 100).
    public override TimeSpan Patience => TimeSpan.FromSeconds(150);

    protected override void Apply(GpibSession session, StreamMode mode)
    {
        Cancel(session);
        // Errors (command, execution, device-dependent, query) raise ESB - as the driver's
        // error reporting sets them, in case the stream starts before the driver's first use.
        session.Write("*ESE 60");
        session.Write("*SRE 48");
        foreach (var command in Keithley2420.ReadingSetup)
            session.Write(command);
        if (mode == StreamMode.Continuous)
            Begin(session);
    }

    protected override void Restore(GpibSession session)
    {
        Cancel(session);
        session.Write("*SRE 0");
    }

    public override void Trigger(GpibSession session)
    {
        if (_waiting == Waiting.Nothing)
            Begin(session);
    }

    public override void Tick(GpibSession session)
    {
        if (_recheckAt is { } at && DateTimeOffset.Now >= at && _waiting == Waiting.Nothing && Mode == StreamMode.Continuous)
            Begin(session);
    }

    public override InstrumentReading? Service(GpibSession session, byte status)
    {
        if (_waiting == Waiting.Nothing)
            return null;

        if ((status & StatusEsb) != 0)
        {
            var errors = DrainErrors(session);
            if ((status & StatusMav) == 0 && errors.Count > 0)
            {
                var wasReading = _waiting == Waiting.Reading;
                _waiting = Waiting.Nothing;
                if (wasReading && errors.Any(e => e.StartsWith("803", StringComparison.Ordinal)))
                    return OutputOff();
                // Nothing is coming: the watchdog sets it up again shortly (see OnFault).
                throw new IOException($"The 2420 refused the query: {string.Join("; ", errors)}");
            }
        }

        if ((status & StatusMav) == 0)
            return null;

        var answer = session.Read().Trim();
        if (_waiting == Waiting.Output)
        {
            if (answer is "1" or "ON")
            {
                session.Write(":READ?");
                _waiting = Waiting.Reading;
                return null;
            }
            _waiting = Waiting.Nothing;
            return OutputOff();
        }

        _waiting = Waiting.Nothing;
        var reading = Keithley2420.ParseSmuReading(answer);
        if (Mode == StreamMode.Continuous)
            Begin(session);
        return new InstrumentReading(Address, DateTimeOffset.Now,
        [
            new ReadingValue("voltage", reading.Voltage, answer.Split(',')[0]),
            new ReadingValue("current", reading.Current, answer.Split(',')[1]),
            new ReadingValue("output", 1, "ON"),
            new ReadingValue("compliance", reading.InCompliance ? 1 : reading.InRangeCompliance ? 2 : 0, ""),
        ]);
    }

    public override void BeforeExchange(GpibSession session)
    {
        _resume = _waiting != Waiting.Nothing;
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
        var wanted = _waiting != Waiting.Nothing || Mode == StreamMode.Continuous;
        Apply(session, Mode);
        if (wanted && _waiting == Waiting.Nothing)
            Begin(session);
    }

    // No measurement possible: published so a display can say so (and a programme gets gaps).
    private InstrumentReading OutputOff()
    {
        _recheckAt = DateTimeOffset.Now + OffRecheck;
        return new InstrumentReading(Address, DateTimeOffset.Now,
        [
            new ReadingValue("voltage", null, "OFF"),
            new ReadingValue("current", null, "OFF"),
            new ReadingValue("output", 0, "OFF"),
        ]);
    }

    private void Begin(GpibSession session)
    {
        _recheckAt = null;
        session.Write(":OUTP?");
        _waiting = Waiting.Output;
    }

    private void Cancel(GpibSession session)
    {
        if (_waiting == Waiting.Nothing)
            return;
        _waiting = Waiting.Nothing;
        session.Clear();
    }

    private static List<string> DrainErrors(GpibSession session)
    {
        var errors = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            var error = session.Query(":SYST:ERR?").Trim();
            if (error.StartsWith('0') || error.StartsWith("+0", StringComparison.Ordinal))
                break;
            errors.Add(error);
        }
        session.Write("*CLS");
        return errors;
    }
}
