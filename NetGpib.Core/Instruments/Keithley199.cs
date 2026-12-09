using System.Globalization;
using System.Text.RegularExpressions;
using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Streaming;

namespace NetGpib.Core.Instruments;

// Command set verified against the official Keithley 199 Instruction Manual
// (Table 3-8 "Device-Dependent Command Summary" and Table 3-9 "Range Command Summary").
// Pre-SCPI, no *IDN? support - confirmed empirically (it ignores *IDN? and just answers
// with a reading, same as the HP 3478A).
public enum Keithley199Function
{
    DcVoltage = 0,
    AcVoltage = 1,
    Resistance = 2,
    DcCurrent = 3,
    AcCurrent = 4,
    AcVoltageDb = 5,
    AcCurrentDb = 6,
}

public enum Keithley199Trigger
{
    ContinuousOnTalk = 0,
    OneShotOnTalk = 1,
    ContinuousOnGet = 2,
    OneShotOnGet = 3,
    ContinuousOnX = 4,
    OneShotOnX = 5,
    ContinuousOnExternal = 6,
    OneShotOnExternal = 7,
}

public enum Keithley199Rate
{
    FourAndHalfDigitFast = 0,
    FiveAndHalfDigitLineCycle = 1,
}

public enum Keithley199Filter
{
    Off = 0,
    Internal = 1,
    FrontPanel = 2,
}

public readonly record struct Keithley199RangeOption(int RangeCode, string Label);

public static class Keithley199Ranges
{
    private static readonly Keithley199RangeOption Auto = new(0, "Auto");

    // Table 3-9: range meaning depends on function. Repeated top-of-table values (e.g.
    // voltage topping out at 300V across R4-R7, which only varies because that column is
    // shared with Ohms going up to 300 MOhm) are de-duplicated here.
    public static IReadOnlyList<Keithley199RangeOption> For(Keithley199Function function) => function switch
    {
        Keithley199Function.DcVoltage or Keithley199Function.AcVoltage =>
        [
            Auto,
            new Keithley199RangeOption(1, "300 mV"),
            new Keithley199RangeOption(2, "3 V"),
            new Keithley199RangeOption(3, "30 V"),
            new Keithley199RangeOption(4, "300 V"),
        ],
        Keithley199Function.DcCurrent or Keithley199Function.AcCurrent =>
        [
            Auto,
            new Keithley199RangeOption(1, "30 mA"),
            new Keithley199RangeOption(2, "3 A"),
        ],
        Keithley199Function.Resistance =>
        [
            Auto,
            new Keithley199RangeOption(1, "300 Ω"),
            new Keithley199RangeOption(2, "3 kΩ"),
            new Keithley199RangeOption(3, "30 kΩ"),
            new Keithley199RangeOption(4, "300 kΩ"),
            new Keithley199RangeOption(5, "3 MΩ"),
            new Keithley199RangeOption(6, "30 MΩ"),
            new Keithley199RangeOption(7, "300 MΩ"),
        ],
        // dB functions: range table collapses to Auto only per the manual.
        _ => [Auto],
    };
}

public sealed class Keithley199 : InstrumentDriver, IMultimeter, IStreamingInstrument
{
    // Pulls the last signed decimal/exponential token out of the response, tolerant of
    // whatever status/function prefix letters precede it (e.g. "NDCV-000.0002E+0") -
    // deliberately not hardcoding the exact prefix format since it wasn't fully nailed down
    // from the manual alone.
    private static readonly Regex ValueToken = new(@"[+-]\d+\.?\d*E[+-]\d+", RegexOptions.Compiled);

    public Keithley199(GpibTransport transport, int address) : base(transport, address)
    {
    }

    // Per the manual (3.9.1 Execute): command strings sent without a trailing "X" are only
    // buffered internally, not actually applied - "X" (Execute) is what commits them. Every
    // settings command below appends it.
    //
    // Function and Range are independent settings on this instrument - switching function
    // does NOT reset range back to Auto (confirmed against real hardware: it stays on
    // whatever range was last selected, which silently produces bad readings if that range
    // doesn't suit the new function). Always re-engage Auto range (R0) alongside the function
    // change as a safe default; a manual range can still be dialed in afterward.
    public Task SetFunctionAsync(Keithley199Function function) =>
        SendCommandAsync($"F{(int)function}R0X");

    public Task SetRangeAsync(int rangeCode) =>
        SendCommandAsync($"R{rangeCode}X");

    public Task SetZeroAsync(bool enabled) =>
        SendCommandAsync(enabled ? "Z1X" : "Z0X");

    public Task SetFilterAsync(Keithley199Filter filter) =>
        SendCommandAsync($"P{(int)filter}X");

    public Task SetRateAsync(Keithley199Rate rate) =>
        SendCommandAsync($"S{(int)rate}X");

    public Task SetTriggerAsync(Keithley199Trigger trigger) =>
        SendCommandAsync($"T{(int)trigger}X");

    // Needed to produce a reading when Trigger is one of the "on X" modes.
    public Task TriggerReadingAsync() => SendCommandAsync("X");

    public Task SetDataFormatAsync(bool includePrefix) =>
        SendCommandAsync(includePrefix ? "G0X" : "G1X");

    // Scanner Setup (N) - Model 1992 scanner card, manual channel control (3.12.1 in the
    // manual). Only one channel is closed at a time; closing a new channel opens whatever was
    // closed before. Channel range is 1-8 in 2-pole wiring, 1-4 in 4-pole wiring - the card
    // itself rejects an out-of-range channel ("CHAN 4 MAX Error") rather than us needing to
    // know which wiring mode is in use.
    public Task OpenAllChannelsAsync() => SendCommandAsync("N0X");

    public Task CloseChannelAsync(int channel)
    {
        if (channel is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(channel), "Channel must be between 1 and 8.");
        return SendCommandAsync($"N{channel}X");
    }

    // ---- IMultimeter

    // IMultimeter's generic function enum maps onto the subset of Keithley199Function that applies.
    private static Keithley199Function To199(MultimeterFunction function) => function switch
    {
        MultimeterFunction.DcVoltage => Keithley199Function.DcVoltage,
        MultimeterFunction.AcVoltage => Keithley199Function.AcVoltage,
        MultimeterFunction.Resistance => Keithley199Function.Resistance,
        MultimeterFunction.DcCurrent => Keithley199Function.DcCurrent,
        MultimeterFunction.AcCurrent => Keithley199Function.AcCurrent,
        _ => throw new NotSupportedException($"Keithley 199 does not support {function}"),
    };

    public Task SetFunctionAsync(MultimeterFunction function) => SetFunctionAsync(To199(function));

    // Code 0 is auto.
    private static IEnumerable<(int Code, MeterRange Range)> CodedRanges(MultimeterFunction function) =>
        Keithley199Ranges.For(To199(function)).Where(o => o.RangeCode != 0)
            .Select(o => (o.RangeCode, MeterRange.FromLabel(o.Label)));

    public IReadOnlyList<MeterRange> Ranges(MultimeterFunction function) => CodedRanges(function).Select(c => c.Range).ToList();

    // Counted on reading to full scale only.
    public double OverRange => 1.0;

    public Task SetRangeAsync(MultimeterFunction function, double fullScale) =>
        SetRangeAsync(CodedRanges(function).Where(c => MeterRange.Match([c.Range], fullScale) is not null)
            .Select(c => (int?)c.Code).FirstOrDefault()
            ?? throw new ArgumentOutOfRangeException(nameof(fullScale), $"The 199 has no {fullScale} range for {function}."));

    public Task SetAutoRangeAsync(MultimeterFunction function) => SetRangeAsync(0);

    // 5½ digits (line-cycle integration), zero (relative reading) off so readings are absolute,
    // and the internal filter for Best.
    public async Task<string> PrepareForPrecisionAsync(MultimeterFunction function, MeasurementCare care)
    {
        await SetFunctionAsync(To199(function));
        await SetRateAsync(Keithley199Rate.FiveAndHalfDigitLineCycle);
        await SetZeroAsync(false);
        var filter = care == MeasurementCare.Best;
        await SetFilterAsync(filter ? Keithley199Filter.Internal : Keithley199Filter.Off);
        return $"5½ digits, zero off, filter {(filter ? "on" : "off")}";
    }

    public double Resolution(MultimeterFunction function, double fullScale, MeasurementCare care) =>
        MeterRange.Step(fullScale, 6);

    // DC volts, 1-year (18-28 °C) spec as ±(% of reading + counts) on 5½ digits, from the 199
    // manual's specification page. The 300 mV figure assumes the meter has been zeroed.
    public MeterAccuracy DcVoltsAccuracy(double fullScale)
    {
        var step = MeterRange.Step(fullScale, 6);
        return fullScale switch
        {
            <= 0.35 => MeterAccuracy.FromCounts(0.012, 3, step, fullScale, "1-year"),
            <= 3.5 => MeterAccuracy.FromCounts(0.007, 2, step, fullScale, "1-year"),
            _ => MeterAccuracy.FromCounts(0.009, 2, step, fullScale, "1-year"),
        };
    }

    public async Task<double> MeasureAsync() =>
        ParseReading(await Transport.ReadAsync(Address)) ?? throw new MultimeterOverloadException();

    // null = overload.
    public static double? ParseReading(string raw)
    {
        var match = ValueToken.Match(raw);
        if (!match.Success)
            throw new IOException($"Could not parse a reading from Keithley 199 response: '{raw}'");

        var value = double.Parse(match.Value, CultureInfo.InvariantCulture);

        // Overflow sentinel TBD empirically - if the magnitude is implausibly large (matching
        // the family of ~9.9E+9-style sentinels used by this era of bench DMM), surface it the
        // same way as the 3478A rather than showing a nonsense number.
        return Math.Abs(value) >= 9.9e9 ? null : value;
    }

    public StreamProtocol CreateStreamProtocol() => new Keithley199StreamProtocol(Address);
}

// Streaming on the 199 (checked on the user's meter): SRQ on "reading done" (M8), status byte
// bit 3. Continuous mode uses T4 (continuous, started by X): the meter converts back to back
// (~175 ms each at 5½ digits) and a read after SRQ takes ~9 ms. The talk-triggered modes it
// would otherwise be in (T0/T1, or the user's T6) hold the bus for the whole ~170 ms
// conversion on every read. Triggered mode is T3 (one-shot on GET): ~0.7 s from GET to SRQ.
//
// A device clear resets the 199 to its defaults, SRQ mask included, so the base class sets it
// up again after one.
public sealed class Keithley199StreamProtocol(int address) : StreamProtocol(address)
{
    private const byte StatusRqs = 1 << 6;
    private const byte StatusReady = 1 << 4;
    private const byte StatusReadingDone = 1 << 3;

    // Position of the trigger mode (T) digit in the U0 machine status word, e.g.
    // "1991000000000010000000160000000001" is T6. Found by setting each mode and reading U0.
    private const int TriggerDigit = 23;

    // The user's setting, and one that plain (pull) reads work with.
    private int _normalTrigger = (int)Keithley199Trigger.ContinuousOnExternal;

    // A triggered reading takes ~0.7 s, so a lost one is retried well within a programme's
    // reading timeout.
    public override TimeSpan Patience => Mode == StreamMode.Triggered ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(10);

    protected override void OnFirstStart(GpibSession session)
    {
        session.Write("U0X");
        var status = session.Read();
        // A reading already waiting in the output buffer comes out first (seen once).
        if (!status.StartsWith("199", StringComparison.Ordinal))
            status = session.Read();
        // T3/T4 are the modes streaming uses: seen if the app stopped without putting the meter
        // back, so not worth restoring.
        if (status.StartsWith("199", StringComparison.Ordinal) && status.Length > TriggerDigit
            && char.IsDigit(status[TriggerDigit]) && status[TriggerDigit] is not ('3' or '4'))
            _normalTrigger = status[TriggerDigit] - '0';
    }

    protected override void Apply(GpibSession session, StreamMode mode)
    {
        session.Write("M8X");
        session.Write(mode == StreamMode.Continuous ? "T4X" : "T3X");
    }

    protected override void Restore(GpibSession session)
    {
        session.Write("M0X");
        session.Write($"T{_normalTrigger}X");
        session.SerialPoll(); // drop the last SRQ
    }

    // A GET that arrives while the meter is still processing a command (e.g. the T3X that put it
    // in this mode) is ignored, so wait for the "ready" status bit first - usually already set.
    public override void Trigger(GpibSession session)
    {
        for (var i = 0; i < 100 && (session.SerialPoll() & StatusReady) == 0; i++)
            Thread.Sleep(10);
        session.Trigger();
    }

    public override InstrumentReading? Service(GpibSession session, byte status)
    {
        if ((status & StatusRqs) == 0 || (status & StatusReadingDone) == 0)
            return null;
        // Read within ~40 ms of the SRQ, a reading takes ~9 ms. Later than that (other
        // instruments serviced first, someone else holding the bus) the 199 holds the read
        // until the conversion in progress finishes and returns that one - and raises SRQ for
        // it, which would make the next read wait a whole conversion too, and so on: the bus
        // held ~95% of the time. So after a slow read, drop that SRQ.
        var started = Environment.TickCount64;
        var raw = session.Read();
        if (Environment.TickCount64 - started > 25)
            session.SerialPoll();
        return InstrumentReading.Single(Address, "reading", Keithley199.ParseReading(raw), raw);
    }
}
