using System.Globalization;
using System.Text.RegularExpressions;
using NetGpib.Core.Gpib;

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

public sealed class Keithley199 : InstrumentDriverBase, IMultimeter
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

    // IMultimeter's generic function enum maps onto the subset of Keithley199Function that applies.
    public Task SetFunctionAsync(MultimeterFunction function) => SetFunctionAsync(function switch
    {
        MultimeterFunction.DcVoltage => Keithley199Function.DcVoltage,
        MultimeterFunction.AcVoltage => Keithley199Function.AcVoltage,
        MultimeterFunction.Resistance => Keithley199Function.Resistance,
        MultimeterFunction.DcCurrent => Keithley199Function.DcCurrent,
        MultimeterFunction.AcCurrent => Keithley199Function.AcCurrent,
        _ => throw new NotSupportedException($"Keithley 199 does not support {function}"),
    });

    public async Task<double> MeasureAsync()
    {
        var raw = await Transport.ReadAsync(Address);
        var match = ValueToken.Match(raw);
        if (!match.Success)
            throw new IOException($"Could not parse a reading from Keithley 199 response: '{raw}'");

        var value = double.Parse(match.Value, CultureInfo.InvariantCulture);

        // Overflow sentinel TBD empirically - if the magnitude is implausibly large (matching
        // the family of ~9.9E+9-style sentinels used by this era of bench DMM), surface it the
        // same way as the 3478A rather than showing a nonsense number.
        if (Math.Abs(value) >= 9.9e9)
            throw new MultimeterOverloadException();

        return value;
    }
}
