using System.Globalization;
using System.Text.RegularExpressions;
using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments;

// Keithley 2700 Multimeter/Data Acquisition System: a 6½-digit DMM with two slots for
// switching cards (7700, 7702, 7708, ...). Its SCPI is laid out like the 2001/2002's (per-
// function SENSe settings, INIT:CONT free-running from the front panel, +9.9E37 for overflow,
// READ? needing the trigger set up), so it shares their driver. Written from the 2700 manual's
// SCPI command summary; differences from the 2001/2002:
//   - Ranges are decades: 100 mV ... 1000 V, 20 mA ... 3 A (AC current 1 A and 3 A only),
//     100 Ω ... 100 MΩ (4-wire too).
//   - AC functions have no NPLC; their reading rate is set by the detector bandwidth
//     (3, 30 or 300 Hz: the lowest signal frequency measured accurately).
//   - The filter's noise window (AVER:WIND, 0-10 % of range) has no on/off of its own.
//   - Channels on the cards: ROUT:CLOS closes one channel (opening the others) and switches
//     the meter to the function set up for that channel; ROUT:OPEN:ALL opens them all. A
//     channel is slot * 100 + number (101 = slot 1, channel 1). The front-panel INPUTS switch
//     must be on REAR for card channels to reach the meter; it can't be read over the bus.
public static class Keithley2700Ranges
{
    public static IReadOnlyList<MeterRange> For(KeithleyDmmFunction function) => function switch
    {
        KeithleyDmmFunction.DcVoltage =>
            [new(0.1, "100 mV"), new(1, "1 V"), new(10, "10 V"), new(100, "100 V"), new(1000, "1000 V")],
        KeithleyDmmFunction.AcVoltage =>
            [new(0.1, "100 mV"), new(1, "1 V"), new(10, "10 V"), new(100, "100 V"), new(750, "750 V")],
        KeithleyDmmFunction.DcCurrent =>
            [new(20e-3, "20 mA"), new(100e-3, "100 mA"), new(1, "1 A"), new(3, "3 A")],
        KeithleyDmmFunction.AcCurrent =>
            [new(1, "1 A"), new(3, "3 A")],
        KeithleyDmmFunction.Resistance2Wire or KeithleyDmmFunction.Resistance4Wire =>
        [
            new(100, "100 Ω"), new(1e3, "1 kΩ"), new(10e3, "10 kΩ"), new(100e3, "100 kΩ"),
            new(1e6, "1 MΩ"), new(10e6, "10 MΩ"), new(100e6, "100 MΩ"),
        ],
        _ => [],
    };
}

public sealed class Keithley2700 : KeithleyDmm
{
    private static readonly Regex ChannelToken = new(@"\d{3}", RegexOptions.Compiled);

    public Keithley2700(GpibTransport transport, int address) : base(transport, address)
    {
    }

    public const int MinChannel = 101;
    public const int MaxChannel = 299;

    public override int MaxDigits => 7;

    public override IReadOnlyList<MeterRange> Ranges(KeithleyDmmFunction function) => Keithley2700Ranges.For(function);

    // FAST, MEDium and SLOW on the front panel are 0.1, 1 and 5.
    public static IReadOnlyList<double> Nplcs { get; } = [0.01, 0.1, 1, 5];
    public static IReadOnlyList<double> Bandwidths { get; } = [3, 30, 300];
    public const double NoiseWindowMax = 10;

    public override IReadOnlyList<double> NplcChoices => Nplcs;

    public override bool HasNplc(KeithleyDmmFunction function) =>
        function is not (KeithleyDmmFunction.AcVoltage or KeithleyDmmFunction.AcCurrent);

    public override bool HasAdvancedFilterSwitch => false;
    public override double MaxNoiseWindow => NoiseWindowMax;
    protected override string NoiseWindowHeader => "AVER:WIND";

    public override IReadOnlyList<double> BandwidthChoices => Bandwidths;

    // Readings come over the bus at full precision ("+1.68671992E-04") whatever the digits
    // setting, which only rounds the front panel. So round them here the way the panel does: a
    // full-scale reading shows ":DIG" digit positions (6½ on 1 V: 1.000000, on 100 mV:
    // 100.0000 mV). Under auto-range the range is taken to be the lowest that holds the
    // reading (the 2700 reads to 120 % of range); right after a down-range step that may show
    // one digit fewer than the panel for a reading or two.
    public override double? ReadingStep(KeithleyDmmState state, double reading)
    {
        var fullScale = state.AutoRange ? AutoRangeFor(state.Function, reading) : state.Range;
        return fullScale > 0 ? MeterRange.Step(fullScale, state.Digits) : null;
    }

    public override double OverRange => 1.2;

    // DC volts, 1-year spec (ppm of reading + ppm of range), by range full scale. The 1 V and
    // 10 V figures are confirmed by the user's manual's worked examples (page A-7); its PDF
    // leaves out the spec table itself, so 100 mV, 100 V and 1000 V are from memory, unchecked.
    public override MeterAccuracy DcVoltsAccuracy(double fullScale) => fullScale switch
    {
        <= 0.15 => new(40, 35, "1-year"),
        <= 1.5 => new(30, 7, "1-year"),
        <= 15 => new(30, 5, "1-year"),
        <= 150 => new(45, 6, "1-year"),
        _ => new(45, 10, "1-year"),
    };

    private double AutoRangeFor(KeithleyDmmFunction function, double reading)
    {
        var ranges = Ranges(function);
        if (ranges.Count == 0)
            return 0;
        return ranges.Select(r => r.FullScale).FirstOrDefault(fs => Math.Abs(reading) <= fs * 1.2, ranges[^1].FullScale);
    }

    public static bool MatchesIdn(string idn) => idn.Contains("MODEL 2700", StringComparison.OrdinalIgnoreCase);

    // The cards in slots 1 and 2 from *OPT? ("7700,NONE"); null for an empty slot.
    public async Task<IReadOnlyList<string?>> GetCardsAsync()
    {
        var answer = await QueryAsync("*OPT?");
        return answer.Trim().Trim('"').Split(',')
            .Select(s => s.Trim())
            .Select(s => s.Length == 0 || s.Equals("NONE", StringComparison.OrdinalIgnoreCase) ? null : s)
            .ToList();
    }

    // The closed channel (ROUT:CLOS? answers "(@101)", or "(@)" with none), null with none.
    public async Task<int?> GetClosedChannelAsync()
    {
        var match = ChannelToken.Match(await QueryAsync(":ROUT:CLOS?"));
        return match.Success ? int.Parse(match.Value, CultureInfo.InvariantCulture) : null;
    }

    // Closes one measurement channel and opens the others (ROUT:CLOS takes only one). A scan
    // setup can give a channel its own function, so read the meter's state back afterwards.
    public Task CloseChannelAsync(int channel)
    {
        if (!IsChannel(channel))
            throw new ArgumentOutOfRangeException(nameof(channel), "A channel is slot × 100 + number, e.g. 101 or 205.");
        return SendCommandAsync($":ROUT:CLOS (@{channel})");
    }

    public Task OpenAllChannelsAsync() => SendCommandAsync(":ROUT:OPEN:ALL");

    public static bool IsChannel(int channel) => channel is >= MinChannel and <= MaxChannel && channel % 100 != 0;
}
