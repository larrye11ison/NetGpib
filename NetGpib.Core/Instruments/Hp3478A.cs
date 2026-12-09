using System.Globalization;
using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Streaming;

namespace NetGpib.Core.Instruments;

// Command set verified against the HP 3478A Quick Reference Card
// (http://www.mh-aerotools.de/hp/documents/HP 3478A - Quick-Reference.pdf), cross-checked
// against two independent open-source drivers (PatrickBaus/pyAsyncHP3478A, tymmothy/pyHP3478A).
// Pre-SCPI: single-letter function codes, no *IDN? support. Defaults to internal-trigger
// free-run, so a plain read without writing anything returns the current measurement.
public enum Hp3478aFunction
{
    DcVoltage = 1,
    AcVoltage = 2,
    Resistance2Wire = 3,
    Resistance4Wire = 4,
    DcCurrent = 5,
    AcCurrent = 6,
    ExtendedOhms = 7,
}

public enum Hp3478aTrigger
{
    Internal = 1,
    External = 2,
    Single = 3,
    Hold = 4,
    Fast = 5,
}

public enum Hp3478aDigits
{
    ThreeAndHalf = 3,
    FourAndHalf = 4,
    FiveAndHalf = 5,
}

// A selectable range for a given function. RangeCode is the literal signed code sent as
// "R<code>" (e.g. -2 for 30 mV); null means autorange ("RA").
public readonly record struct Hp3478aRangeOption(int? RangeCode, string Label);

public static class Hp3478aRanges
{
    private static readonly Hp3478aRangeOption Auto = new(null, "Auto");

    // Valid (function, range) combinations per the Quick Reference Card's range table.
    // Combinations not listed there are invalid on real hardware and intentionally omitted.
    public static IReadOnlyList<Hp3478aRangeOption> For(Hp3478aFunction function) => function switch
    {
        Hp3478aFunction.DcVoltage =>
        [
            Auto,
            new Hp3478aRangeOption(-2, "30 mV"),
            new Hp3478aRangeOption(-1, "300 mV"),
            new Hp3478aRangeOption(0, "3 V"),
            new Hp3478aRangeOption(1, "30 V"),
            new Hp3478aRangeOption(2, "300 V"),
        ],
        Hp3478aFunction.AcVoltage =>
        [
            Auto,
            new Hp3478aRangeOption(-1, "300 mV"),
            new Hp3478aRangeOption(0, "3 V"),
            new Hp3478aRangeOption(1, "30 V"),
            new Hp3478aRangeOption(2, "300 V"),
        ],
        Hp3478aFunction.Resistance2Wire or Hp3478aFunction.Resistance4Wire =>
        [
            Auto,
            new Hp3478aRangeOption(1, "30 Ω"),
            new Hp3478aRangeOption(2, "300 Ω"),
            new Hp3478aRangeOption(3, "3 kΩ"),
            new Hp3478aRangeOption(4, "30 kΩ"),
            new Hp3478aRangeOption(5, "300 kΩ"),
            new Hp3478aRangeOption(6, "3 MΩ"),
            new Hp3478aRangeOption(7, "30 MΩ"),
        ],
        Hp3478aFunction.DcCurrent =>
        [
            Auto,
            new Hp3478aRangeOption(-1, "300 mA"),
            new Hp3478aRangeOption(0, "3 A"),
        ],
        Hp3478aFunction.AcCurrent =>
        [
            Auto,
            new Hp3478aRangeOption(-1, "300 mA"),
            new Hp3478aRangeOption(0, "3 A"),
        ],
        // Extended Ohms has no manually-selectable range in the reference table.
        Hp3478aFunction.ExtendedOhms => [Auto],
        _ => [Auto],
    };
}

public sealed class Hp3478A : InstrumentDriver, IMultimeter, IStreamingInstrument
{
    public Hp3478A(GpibTransport transport, int address) : base(transport, address)
    {
    }

    // Function and Range are independent settings on this instrument too - switching function
    // does not reset range back to Auto, which can silently leave a bad range selected for
    // the new function (confirmed as a real issue on the Keithley 199; applying the same safe
    // default here). Always re-engage Auto range alongside the function change; a manual
    // range can still be dialed in afterward.
    public Task SetFunctionAsync(Hp3478aFunction function) =>
        SendCommandAsync($"F{(int)function}RA");

    // null => autorange ("RA"); otherwise the literal signed range code (e.g. -2, 0, 7) for
    // the currently selected function - see Hp3478aRanges.For().
    public Task SetRangeAsync(int? rangeCode) =>
        SendCommandAsync(rangeCode is null ? "RA" : $"R{rangeCode.Value}");

    public Task SetTriggerAsync(Hp3478aTrigger trigger) =>
        SendCommandAsync($"T{(int)trigger}");

    public Task SetDigitsAsync(Hp3478aDigits digits) =>
        SendCommandAsync($"N{(int)digits}");

    public Task SetAutozeroAsync(bool enabled) =>
        SendCommandAsync(enabled ? "Z1" : "Z0");

    // Normal display (measurement readout) when text is null/empty; otherwise shows a custom
    // message on the front-panel LCD (D2<text>). The message MUST be terminated with a control
    // character (manual, page 12) - the GPIB-level EOI on write is not sufficient on its own;
    // omitting this leaves the parser waiting for the terminator and stuck ignoring every
    // subsequent command until a Device Clear is issued.
    public Task SetDisplayTextAsync(string? text) =>
        SendCommandAsync(string.IsNullOrEmpty(text) ? "D1" : $"D2{text}\n");

    // ---- IMultimeter

    // IMultimeter's generic function enum maps onto the subset of Hp3478aFunction that applies.
    private static Hp3478aFunction ToHp(MultimeterFunction function) => function switch
    {
        MultimeterFunction.DcVoltage => Hp3478aFunction.DcVoltage,
        MultimeterFunction.AcVoltage => Hp3478aFunction.AcVoltage,
        MultimeterFunction.Resistance => Hp3478aFunction.Resistance2Wire,
        MultimeterFunction.DcCurrent => Hp3478aFunction.DcCurrent,
        MultimeterFunction.AcCurrent => Hp3478aFunction.AcCurrent,
        _ => throw new NotSupportedException($"HP 3478A does not support {function}"),
    };

    public Task SetFunctionAsync(MultimeterFunction function) => SetFunctionAsync(ToHp(function));

    private static IEnumerable<(int Code, MeterRange Range)> CodedRanges(MultimeterFunction function) =>
        Hp3478aRanges.For(ToHp(function)).Where(o => o.RangeCode is not null)
            .Select(o => (o.RangeCode!.Value, MeterRange.FromLabel(o.Label)));

    public IReadOnlyList<MeterRange> Ranges(MultimeterFunction function) => CodedRanges(function).Select(c => c.Range).ToList();

    // 5½ digits read to 302999 counts, only 1 % over: count on none.
    public double OverRange => 1.0;

    public Task SetRangeAsync(MultimeterFunction function, double fullScale) =>
        SetRangeAsync(CodedRanges(function).Where(c => MeterRange.Match([c.Range], fullScale) is not null)
            .Select(c => (int?)c.Code).FirstOrDefault()
            ?? throw new ArgumentOutOfRangeException(nameof(fullScale), $"The 3478A has no {fullScale} range for {function}."));

    public Task SetAutoRangeAsync(MultimeterFunction function) => SetRangeAsync(null);

    // 5½ digits (its slowest, 10-PLC integration) and autozero, whatever the care asked for:
    // the 3478A has nothing slower or quieter.
    public async Task<string> PrepareForPrecisionAsync(MultimeterFunction function, MeasurementCare care)
    {
        await SetFunctionAsync(ToHp(function));
        await SetDigitsAsync(Hp3478aDigits.FiveAndHalf);
        await SetAutozeroAsync(true);
        return "5½ digits, autozero on";
    }

    public double Resolution(MultimeterFunction function, double fullScale, MeasurementCare care) =>
        MeterRange.Step(fullScale, 6);

    // DC volts, 1-year (cal temp ±5 °C) spec as ±(% of reading + counts) on 5½ digits with
    // autozero on, from Table 4-3 of the 3478A operator's manual.
    public MeterAccuracy DcVoltsAccuracy(double fullScale)
    {
        var step = MeterRange.Step(fullScale, 6);
        return fullScale switch
        {
            <= 0.035 => MeterAccuracy.FromCounts(0.035, 40, step, fullScale, "1-year"),
            <= 0.35 => MeterAccuracy.FromCounts(0.007, 5, step, fullScale, "1-year"),
            <= 3.5 => MeterAccuracy.FromCounts(0.006, 2, step, fullScale, "1-year"),
            <= 35 => MeterAccuracy.FromCounts(0.007, 4, step, fullScale, "1-year"),
            _ => MeterAccuracy.FromCounts(0.007, 2, step, fullScale, "1-year"),
        };
    }

    // The 3478A's documented overload sentinel for whatever function/range is active.
    private const string OverloadSentinel = "+9.99999E+9";

    public async Task<double> MeasureAsync() =>
        ParseReading(await Transport.ReadAsync(Address)) ?? throw new MultimeterOverloadException();

    // null = overload.
    public static double? ParseReading(string raw)
    {
        var trimmed = raw.Trim();
        return trimmed == OverloadSentinel ? null : double.Parse(trimmed, CultureInfo.InvariantCulture);
    }

    public StreamProtocol CreateStreamProtocol() => new Hp3478aStreamProtocol(Address);
}

// Streaming on the 3478A, from the manual's SRQ mask (two octal digits after "M"; 01 = data
// ready) and serial poll byte (bit 0 = data ready), as used by pyAsyncHP3478A. Continuous mode
// is internal trigger (T1); triggered mode holds (T4) and takes a single reading on "T3".
// "K" clears the serial poll register (e.g. the power-on SRQ bit). NOT YET TRIED on the
// user's meter. A device clear resets it to power-on, so the base class sets it up again.
public sealed class Hp3478aStreamProtocol(int address) : StreamProtocol(address)
{
    private const byte StatusRqs = 1 << 6;
    private const byte StatusDataReady = 1 << 0;

    protected override void Apply(GpibSession session, StreamMode mode)
    {
        session.Write("K");
        session.Write("M01");
        session.Write(mode == StreamMode.Continuous ? "T1" : "T4");
    }

    // Internal trigger is what the pull reads (and the front panel) expect.
    protected override void Restore(GpibSession session)
    {
        session.Write("M00");
        session.Write("T1");
        session.Write("K");
    }

    public override void Trigger(GpibSession session) => session.Write("T3");

    public override InstrumentReading? Service(GpibSession session, byte status)
    {
        if ((status & StatusRqs) == 0 || (status & StatusDataReady) == 0)
            return null;
        var raw = session.Read();
        return InstrumentReading.Single(Address, "reading", Hp3478A.ParseReading(raw), raw.Trim());
    }
}
