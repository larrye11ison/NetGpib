using System.Globalization;
using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Streaming;
using NetGpib.Core.Instruments.Errors;

namespace NetGpib.Core.Instruments;

// Command set from the Fluke 45 Users Manual, chapter 5 (Tables 5-9 to 5-17), checked against
// a real meter (*IDN? "FLUKE, 45, 7296204, 1.7 D2.0"):
//   - IEEE 488.2 common commands (*IDN?, *ESR?, *OPC?, ...) but no SCPI error queue, so
//     errors come from the event status register (EventStatusErrorReporter).
//   - Device clear only clears the I/O buffers: *ESE and the measurement setup survive it.
//   - Selecting a function re-engages autorange.
//   - Overload reads back as +/-1E+9 ("OL"); underload on the top ohms range as +1E-9 ("UL").
//   - MEAS? answers when the *next* measurement completes: ~200 ms at medium rate, but up to
//     ~3 s just after a function change or with a slow secondary function such as frequency.
//   - FUNC2? with the secondary display off times out (plus an execution error), so whether
//     the secondary display is on is read from VAL?, which returns "a,b" when it is.
public enum Fluke45Function
{
    VoltsDc,
    VoltsAc,
    VoltsAcDc,
    AmpsDc,
    AmpsAc,
    AmpsAcDc,
    Ohms,
    Frequency,
    Diode,
    Continuity,
}

public enum Fluke45Rate
{
    Slow,
    Medium,
    Fast,
}

// Range codes are the literal RANGE <n> values (1-7); what each means depends on the function
// and, for most functions, on the measurement rate (Tables 5-13A/B).
public readonly record struct Fluke45RangeOption(int Code, string Label);

public static class Fluke45Ranges
{
    public static IReadOnlyList<Fluke45RangeOption> For(Fluke45Function function, Fluke45Rate rate)
    {
        var slow = rate == Fluke45Rate.Slow;
        string[] labels = function switch
        {
            Fluke45Function.VoltsDc => slow
                ? ["100 mV", "1000 mV", "10 V", "100 V", "1000 V"]
                : ["300 mV", "3 V", "30 V", "300 V", "1000 V"],
            Fluke45Function.VoltsAc or Fluke45Function.VoltsAcDc => slow
                ? ["100 mV", "1000 mV", "10 V", "100 V", "750 V"]
                : ["300 mV", "3 V", "30 V", "300 V", "750 V"],
            Fluke45Function.AmpsDc or Fluke45Function.AmpsAc or Fluke45Function.AmpsAcDc => slow
                ? ["10 mA", "100 mA", "10 A"]
                : ["30 mA", "100 mA", "10 A"],
            Fluke45Function.Ohms => slow
                ? ["100 Ω", "1 kΩ", "10 kΩ", "100 kΩ", "1 MΩ", "10 MΩ", "100 MΩ"]
                : ["300 Ω", "3 kΩ", "30 kΩ", "300 kΩ", "3 MΩ", "30 MΩ", "300 MΩ"],
            // Named by full scale (999.99 Hz ... 9.9999 MHz); unaffected by the rate setting.
            Fluke45Function.Frequency => ["1 kHz", "10 kHz", "100 kHz", "1 MHz", "10 MHz"],
            // Diode and continuity have a single fixed range; AUTO is rejected.
            _ => [],
        };
        return labels.Select((label, i) => new Fluke45RangeOption(i + 1, label)).ToList();
    }

    public static bool HasRanges(Fluke45Function function) =>
        function is not (Fluke45Function.Diode or Fluke45Function.Continuity);
}

// One display's reading exactly as the meter sent it, e.g. "+19.775E+0" or "+12.345E+6": the
// mantissa carries the display's own digit count, so it can be shown as-is.
public readonly record struct Fluke45Reading(double Value, string Mantissa, int Exponent)
{
    public bool IsOverload => Math.Abs(Value) == 1e9;

    public bool IsUnderload => Value == 1e-9;

    public static Fluke45Reading Parse(string text)
    {
        var trimmed = text.Trim();
        var e = trimmed.IndexOfAny(['E', 'e']);
        if (e < 0 || !int.TryParse(trimmed[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exponent))
            throw new IOException($"Could not parse a Fluke 45 reading: '{text}'");

        var value = double.Parse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture);
        return new Fluke45Reading(value, trimmed[..e].TrimStart('+'), exponent);
    }
}

public sealed record Fluke45State(
    Fluke45Function Function,
    bool AutoRange,
    int RangeCode,
    Fluke45Rate Rate,
    Fluke45Function? Secondary);

public sealed class Fluke45 : InstrumentDriver, IMultimeter, IStreamingInstrument
{
    public Fluke45(GpibTransport transport, int address) : base(transport, address)
    {
    }

    protected override bool ResyncWithDeviceClear => true;

    protected override IErrorReporter? ErrorReporter => EventStatusErrorReporter.Standard;

    public static bool MatchesIdn(string idn)
    {
        var fields = idn.Split(',', StringSplitOptions.TrimEntries);
        return fields.Length >= 2
            && fields[0].Equals("FLUKE", StringComparison.OrdinalIgnoreCase)
            && fields[1] == "45";
    }

    // Functions that can go on the secondary display (Table 5-11): no AC+DC or continuity.
    public static IReadOnlyList<Fluke45Function> SecondaryFunctions { get; } =
    [
        Fluke45Function.VoltsDc, Fluke45Function.VoltsAc, Fluke45Function.AmpsDc, Fluke45Function.AmpsAc,
        Fluke45Function.Ohms, Fluke45Function.Frequency, Fluke45Function.Diode,
    ];

    private static string Mnemonic(Fluke45Function f) => f switch
    {
        Fluke45Function.VoltsDc => "VDC",
        Fluke45Function.VoltsAc => "VAC",
        Fluke45Function.VoltsAcDc => "VACDC",
        Fluke45Function.AmpsDc => "ADC",
        Fluke45Function.AmpsAc => "AAC",
        Fluke45Function.AmpsAcDc => "AACDC",
        Fluke45Function.Ohms => "OHMS",
        Fluke45Function.Frequency => "FREQ",
        Fluke45Function.Diode => "DIODE",
        Fluke45Function.Continuity => "CONT",
        _ => throw new ArgumentOutOfRangeException(nameof(f)),
    };

    private static Fluke45Function ParseFunction(string mnemonic)
    {
        var m = mnemonic.Trim().ToUpperInvariant();
        foreach (var f in Enum.GetValues<Fluke45Function>())
            if (Mnemonic(f) == m)
                return f;
        throw new IOException($"Unknown Fluke 45 function '{mnemonic}'");
    }

    // Reads the whole front-panel setup, so the card starts from what the meter is really doing.
    public async Task<Fluke45State> GetStateAsync()
    {
        var function = ParseFunction(await QueryAsync("FUNC1?"));
        var auto = (await QueryAsync("AUTO?")).Trim() == "1";
        var range = int.Parse((await QueryAsync("RANGE1?")).Trim(), CultureInfo.InvariantCulture);
        var rate = (await QueryAsync("RATE?")).Trim().ToUpperInvariant() switch
        {
            "S" => Fluke45Rate.Slow,
            "F" => Fluke45Rate.Fast,
            _ => Fluke45Rate.Medium,
        };
        return new Fluke45State(function, auto, range, rate, await GetSecondaryFunctionAsync());
    }

    // null when the secondary display is off. VAL? may wait for a measurement if a display is
    // blank (e.g. just after a function change), hence the long timeout.
    public async Task<Fluke45Function?> GetSecondaryFunctionAsync()
    {
        var values = await QueryAsync("VAL?", GpibTimeout.T10s);
        return values.Contains(',') ? ParseFunction(await QueryAsync("FUNC2?")) : null;
    }

    // MEAS? only returns readings for the triggered (internal) mode; make sure it's in use.
    public async Task EnsureInternalTriggerAsync()
    {
        if ((await QueryAsync("TRIGGER?")).Trim() != "1")
            await SendCommandAsync("TRIGGER 1");
    }

    public Task SetFunctionAsync(Fluke45Function function) => SendCommandAsync(Mnemonic(function));

    public Task SetSecondaryFunctionAsync(Fluke45Function? function) =>
        SendCommandAsync(function is { } f ? Mnemonic(f) + "2" : "CLR2");

    public Task SetAutoRangeAsync() => SendCommandAsync("AUTO");

    public Task SetRangeAsync(int code) => SendCommandAsync($"RANGE {code}");

    public Task SetRateAsync(Fluke45Rate rate) => SendCommandAsync(rate switch
    {
        Fluke45Rate.Slow => "RATE S",
        Fluke45Rate.Fast => "RATE F",
        _ => "RATE M",
    });

    // Waits for the next measurement and returns both displays (Secondary null when it's off).
    public async Task<(Fluke45Reading Primary, Fluke45Reading? Secondary)> MeasureDisplaysAsync()
    {
        var parts = (await QueryAsync("MEAS?", GpibTimeout.T10s)).Split(',');
        var primary = Fluke45Reading.Parse(parts[0]);
        return (primary, parts.Length > 1 ? Fluke45Reading.Parse(parts[1]) : null);
    }

    // ---- IMultimeter

    private static Fluke45Function ToFluke(MultimeterFunction function) => function switch
    {
        MultimeterFunction.DcVoltage => Fluke45Function.VoltsDc,
        MultimeterFunction.AcVoltage => Fluke45Function.VoltsAc,
        MultimeterFunction.DcCurrent => Fluke45Function.AmpsDc,
        MultimeterFunction.AcCurrent => Fluke45Function.AmpsAc,
        MultimeterFunction.Resistance => Fluke45Function.Ohms,
        _ => throw new NotSupportedException($"Fluke 45 does not support {function}"),
    };

    public Task SetFunctionAsync(MultimeterFunction function) => SetFunctionAsync(ToFluke(function));

    // The ranges at the slow rate, which PrepareForPrecisionAsync selects: a range code means a
    // different full scale at the other rates (RANGE 1 is 100 mV slow, 300 mV medium).
    private static IEnumerable<(int Code, MeterRange Range)> CodedRanges(MultimeterFunction function) =>
        Fluke45Ranges.For(ToFluke(function), Fluke45Rate.Slow).Select(o => (o.Code, MeterRange.FromLabel(o.Label)));

    public IReadOnlyList<MeterRange> Ranges(MultimeterFunction function) => CodedRanges(function).Select(c => c.Range).ToList();

    // Slow rate reads to 99999 counts: just under full scale.
    public double OverRange => 1.0;

    public Task SetRangeAsync(MultimeterFunction function, double fullScale) =>
        SetRangeAsync(CodedRanges(function).Where(c => MeterRange.Match([c.Range], fullScale) is not null)
            .Select(c => (int?)c.Code).FirstOrDefault()
            ?? throw new ArgumentOutOfRangeException(nameof(fullScale), $"The Fluke 45 has no {fullScale} range for {function} at the slow rate."));

    public Task SetAutoRangeAsync(MultimeterFunction function) => SetAutoRangeAsync();

    // The slow rate (5 digits, its quietest) whatever the care asked for; secondary display off
    // so it doesn't slow the readings down.
    public async Task<string> PrepareForPrecisionAsync(MultimeterFunction function, MeasurementCare care)
    {
        await EnsureInternalTriggerAsync();
        await SetFunctionAsync(ToFluke(function));
        await SetSecondaryFunctionAsync(null);
        await SetRateAsync(Fluke45Rate.Slow);
        return "slow rate (5 digits), secondary display off";
    }

    public double Resolution(MultimeterFunction function, double fullScale, MeasurementCare care) =>
        MeterRange.Step(fullScale, 6);

    // DC volts at the slow rate, 1-year spec from the Fluke 45 users manual (appendix A):
    // 0.025 % of reading + 6 counts on every range (the medium and fast rates are + 2 counts).
    public MeterAccuracy DcVoltsAccuracy(double fullScale) =>
        MeterAccuracy.FromCounts(0.025, 6, MeterRange.Step(fullScale, 6), fullScale, "1-year");

    public async Task<double> MeasureAsync()
    {
        var reading = Fluke45Reading.Parse(await QueryAsync("MEAS1?", GpibTimeout.T10s));
        if (reading.IsOverload)
            throw new MultimeterOverloadException();
        return reading.Value;
    }

    // MEAS? answers after the next measurement completes, with both displays when the
    // secondary is on. Checked on the user's meter: MAV raises SRQ when the answer is ready, and
    // a device clear cancels an outstanding MEAS? without flagging an error. Stays on internal
    // trigger, so "triggered" means "the next measurement from now" - at most two conversions.
    public StreamProtocol CreateStreamProtocol() =>
        new DeferredQueryProtocol(Address, "MEAS?", ParseDisplays);

    // "+1.2345E+0" or "+1.2345E+0,+6.7890E+3". Raw keeps the meter's own digits.
    public static InstrumentReading ParseDisplays(int address, string raw)
    {
        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        var values = new List<ReadingValue> { Value("primary", parts[0]) };
        if (parts.Length > 1)
            values.Add(Value("secondary", parts[1]));
        return new InstrumentReading(address, DateTimeOffset.Now, values);

        static ReadingValue Value(string key, string text)
        {
            var r = Fluke45Reading.Parse(text);
            return new ReadingValue(key, r.IsOverload || r.IsUnderload ? null : r.Value, text);
        }
    }
}
