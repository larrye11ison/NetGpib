using System.Globalization;
using NetGpib.Core.Instruments;
using NetGpib.Core.Instruments.Catalog;

namespace NetGpib.Core.Programmes.Calibrator;

// Checks a Krohn-Hite / EDC 522 calibrator with two Keithley 2001/2002 meters, when none of
// the three is fully trusted. Most phases are ratios or differences on one setup, so the
// absolute accuracy of every instrument cancels and only consistency is left:
//   - Zero / polarity reversal: (V+ - V-)/2 cancels the meters' offsets and thermal EMFs;
//     (V+ + V-)/2 is the 522's +/- asymmetry (its zero trims).
//   - Linearity: the meters stay on one range, and the deviation from a straight line through
//     the points cancels their gain error - what's left is the 522's digit weights. Both
//     meters seeing the same bump means the 522; only one means that meter.
//   - Range overlap: the same value from two 522 ranges, read on the same meter range, so the
//     meter (and the value) cancels: the 522's range-to-range scaling.
//   - Meter crossover: the 522 held, each meter read on two adjacent ranges: which meter's
//     range scaling is off, the 522 cancelling.
//   - Decades: the absolute check - the meters against the setting and each other, judged
//     against the 522's spec plus the meters' (Keithley 2001 2-year) spec.
//   - Stability: drift seen by both meters is the 522's; by one, that meter's.
//
// Two flavours, run separately because the wiring differs: Voltage (meters straight across the
// output) and Current (a known resistor across the output, the meters reading the voltage
// across it; current = V / R).
//
// The phases set the meters up themselves (DC volts, a fixed range per point, integration
// time and filter from the run length), since fixed ranges are what make the comparisons work.
public sealed class CalibratorCheckTemplate : ProgrammeTemplate
{
    public enum Flavour { Voltage, Current }

    public const string SourceRole = "source";
    public const string MeterARole = "meterA";
    public const string MeterBRole = "meterB";
    public const string MeterCRole = "meterC";
    public const string SetChannel = "set";
    public const string AChannel = "a";
    public const string BChannel = "b";
    public const string CChannel = "c";

    private const string Quick = "quick";
    private const string Standard = "standard";
    private const string Long = "long";
    private const string Auto = ArgumentValues.Auto;

    private readonly Flavour _flavour;

    public CalibratorCheckTemplate(Flavour flavour)
    {
        _flavour = flavour;
        var phases = new List<PhaseType>
        {
            new ZeroPhase(this),
            new ReversalPhase(this),
            new LinearityPhase(this),
            new OverlapPhase(this),
        };
        if (flavour == Flavour.Voltage)
            phases.Add(new CrossoverPhase(this));
        phases.Add(new DecadesPhase(this));
        phases.Add(new StabilityPhase(this));
        PhaseTypes = phases;
    }

    private bool IsCurrent => _flavour == Flavour.Current;

    public override string Key => IsCurrent ? "edc522-current" : "edc522-voltage";
    public override string DisplayName => IsCurrent ? "522 current check" : "522 voltage check";

    public override string Description => IsCurrent
        ? "Checks a Krohn-Hite 522's current ranges with two Keithley meters reading across a known resistor. "
          + "Range overlap checks the 522 alone; absolute points depend on the resistor's value."
        : "Checks a Krohn-Hite 522's voltage ranges against two Keithley meters: zero, polarity, linearity, "
          + "range scaling, meter consistency, absolute points and drift. It finds inconsistencies; absolute "
          + "accuracy rests on the meters' calibration.";

    // ------------------------------------------------------------------ settings

    public override IReadOnlyList<ParameterDefinition> Settings => IsCurrent ? CurrentSettings : VoltageSettings;

    private static readonly ParameterDefinition LengthSetting = new()
    {
        Key = "length", Label = "Run length", Kind = ParameterKind.Choice, Default = Standard, AskAtStart = true,
        Choices = _ =>
        [
            new(Quick, "Quick (~15 min): 5 s settle, 5 readings, NPLC 1"),
            new(Standard, "Standard (~1 h): 15 s settle, 15 readings, NPLC 10"),
            new(Long, "Long (several hours): 60 s settle, 40 readings, NPLC 10 + filter, drift"),
        ],
        Help = "Sets each phase's settling time and readings (those on auto), the meters' integration time, and which phases run.",
    };

    private static readonly ParameterDefinition MeterAllowance = Number("meterAllowance", "Meter allowance", "ppm", "20", min: 0,
        help: "Added to the meters' 2-year spec (Keithley 2001 figures) for time since calibration.");

    private static readonly IReadOnlyList<ParameterDefinition> VoltageSettings =
    [
        LengthSetting,
        Number("maxVolts", "Highest voltage", "V", "100", min: 0.1, max: 111,
            help: "Points above this are skipped. Above 30 V the output is hazardous while the test runs."),
        MeterAllowance,
    ];

    private static readonly IReadOnlyList<ParameterDefinition> CurrentSettings =
    [
        LengthSetting,
        Number("shunt", "Resistor", "Ω", "100", min: 0.001,
            help: "The resistor across the 522's output; the meters read the voltage across it."),
        Number("shuntPpm", "Resistor tolerance", "ppm", "100", min: 0,
            help: "How well its value is known; added to the tolerance of absolute current points."),
        MeterAllowance,
    ];

    // ------------------------------------------------------------------ roles and channels

    public override IReadOnlyList<RoleDefinition> Roles { get; } =
    [
        new RoleDefinition { Key = SourceRole, Label = "Calibrator", Capability = typeof(Edc522), Help = "The 522 under test." },
        new RoleDefinition
        {
            Key = MeterARole, Label = "Meter A (reference)", Capability = typeof(KeithleyScpiDmm),
            Help = "The meter you trust most (the calibrated one). Its range, NPLC and filter are set by the programme.",
        },
        new RoleDefinition
        {
            Key = MeterBRole, Label = "Meter B", Capability = typeof(KeithleyScpiDmm),
            Help = "The second opinion. Its range, NPLC and filter are set by the programme.",
        },
        new RoleDefinition
        {
            Key = MeterCRole, Label = "Meter C (referee, optional)", Capability = typeof(IMultimeter),
            AnyOf = [typeof(Agilent34401A), typeof(KeithleyScpiDmm)], Optional = true,
            Help = "A third meter (e.g. a 34401A) to settle where A and B disagree: which one's ± readings or 100 V "
                + "range is off. Measured in every phase when chosen; its range and NPLC are set by the programme.",
        },
    ];

    public override IReadOnlyList<ChannelDefinition> Channels => IsCurrent ? CurrentChannels : VoltageChannels;

    private static readonly IReadOnlyList<ChannelDefinition> VoltageChannels =
    [
        new ChannelDefinition { Key = SetChannel, Label = "522 setting", Unit = "V", FollowsRole = SourceRole, FollowsMeasurement = "setting" },
        new ChannelDefinition { Key = AChannel, Label = "Meter A", Unit = "V", InstrumentLabel = "{0}", FollowsRole = MeterARole, FollowsMeasurement = "reading" },
        new ChannelDefinition { Key = BChannel, Label = "Meter B", Unit = "V", InstrumentLabel = "{0}", FollowsRole = MeterBRole, FollowsMeasurement = "reading" },
        new ChannelDefinition { Key = CChannel, Label = "Meter C", Unit = "V", InstrumentLabel = "{0}", FollowsRole = MeterCRole, FollowsMeasurement = "reading" },
    ];

    private static readonly IReadOnlyList<ChannelDefinition> CurrentChannels =
    [
        new ChannelDefinition { Key = SetChannel, Label = "522 setting", Unit = "A", FollowsRole = SourceRole, FollowsMeasurement = "setting" },
        new ChannelDefinition { Key = AChannel, Label = "Meter A (across resistor)", Unit = "V", InstrumentLabel = "{0} (across resistor)", FollowsRole = MeterARole, FollowsMeasurement = "reading" },
        new ChannelDefinition { Key = BChannel, Label = "Meter B (across resistor)", Unit = "V", InstrumentLabel = "{0} (across resistor)", FollowsRole = MeterBRole, FollowsMeasurement = "reading" },
        new ChannelDefinition { Key = CChannel, Label = "Meter C (across resistor)", Unit = "V", InstrumentLabel = "{0} (across resistor)", FollowsRole = MeterCRole, FollowsMeasurement = "reading" },
    ];

    public override IReadOnlyList<PhaseType> PhaseTypes { get; }

    // ------------------------------------------------------------------ default programme

    public override ProgrammeDefinition CreateDefault(IReadOnlyList<InstrumentRef> available)
    {
        var source = available.FirstOrDefault(i => Roles[0].Accepts(i.Definition));
        var meters = available.Where(i => Roles[1].Accepts(i.Definition)).ToList();
        var meterA = meters.FirstOrDefault(m => m.DefinitionKey == "keithley-2001") ?? meters.FirstOrDefault();
        var meterB = meters.FirstOrDefault(m => m.DefinitionKey == "keithley-2002" && m != meterA)
            ?? meters.FirstOrDefault(m => m != meterA);

        var definition = new ProgrammeDefinition
        {
            TemplateKey = Key,
            Name = DisplayName,
            SampleIntervalSeconds = 0.5,
            FirstReadingDelaySeconds = 0,
        };
        foreach (var s in Settings)
            definition.Settings[s.Key] = s.Default;
        definition.Roles[SourceRole] = source;
        definition.Roles[MeterARole] = meterA;
        definition.Roles[MeterBRole] = meterB;

        PhaseDefinition Add(string typeKey, string? name = null, params (string Key, string Value)[] settings)
        {
            var type = FindPhaseType(typeKey)!;
            var phase = new PhaseDefinition { TypeKey = type.Key, Name = name ?? type.DisplayName };
            foreach (var s in type.Settings)
                phase.Settings[s.Key] = s.Default;
            foreach (var (k, v) in settings)
                phase.Settings[k] = v;
            phase.Channels.Add(new ChannelBinding { Key = SetChannel, Instrument = source, MeasurementKey = "setting" });
            phase.Channels.Add(new ChannelBinding { Key = AChannel, Instrument = meterA, MeasurementKey = "reading" });
            phase.Channels.Add(new ChannelBinding { Key = BChannel, Instrument = meterB, MeasurementKey = "reading" });
            definition.Phases.Add(phase);
            return phase;
        }

        Add("zero");
        if (IsCurrent)
        {
            Add("reversal", "Reversal 10 mA", ("range", nameof(Edc522Range.Milliamps10)));
            Add("reversal", "Reversal 100 mA", ("range", nameof(Edc522Range.Milliamps100)));
            Add("linearity", "Linearity 10 mA", ("range", nameof(Edc522Range.Milliamps10)));
        }
        else
        {
            Add("reversal", "Reversal 100 mV", ("range", nameof(Edc522Range.Millivolts100)));
            Add("reversal", "Reversal 1 V", ("range", nameof(Edc522Range.Volts1)));
            Add("reversal", "Reversal 10 V", ("range", nameof(Edc522Range.Volts10)));
            Add("reversal", "Reversal 100 V", ("range", nameof(Edc522Range.Volts100)));
            Add("linearity", "Linearity 10 V", ("range", nameof(Edc522Range.Volts10)));
        }
        Add("overlap");
        if (!IsCurrent)
            Add("crossover");
        Add("decades");
        Add("stability");
        return definition;
    }

    public override async Task SafeStateAsync(Func<string, IInstrumentDriver?> role)
    {
        // 0 V rather than crowbar: this 522's firmware answers crowbar with DATA ERROR.
        if (role(SourceRole) is Edc522 source)
            await source.SetAsync(new Edc522Setting(Edc522Range.Volts10, 0, Crowbar: false));
        foreach (var key in new[] { MeterARole, MeterBRole, MeterCRole })
        {
            if (role(key) is KeithleyScpiDmm meter)
                await meter.SetAutoRangeAsync(KeithleyDmmFunction.DcVoltage);
            else if (role(key) is Agilent34401A hp)
                await hp.SetAutoRangeAsync(Agilent34401aFunction.DcVoltage);
        }
    }

    // ------------------------------------------------------------------ length profiles

    private static int Rank(string length) => length switch { Quick => 0, Standard => 1, _ => 2 };

    protected override string? AutoPhaseSetting(PhaseType type, string key, ArgumentValues phase, ArgumentValues programme)
    {
        var length = programme["length"];
        return key switch
        {
            "settle" => length switch { Quick => "5", Standard => "15", _ => "60" },
            "readings" => length switch { Quick => "5", Standard => "15", _ => "40" },
            _ => null,
        };
    }

    // ------------------------------------------------------------------ helpers

    private static ParameterDefinition Number(string key, string label, string unit, string @default,
        double? min = null, double? max = null, string? help = null) =>
        new() { Key = key, Label = label, Kind = ParameterKind.Number, Unit = unit, Default = @default, Min = min, Max = max, Help = help };

    private static string N(double v, string format = "0.###") => v.ToString(format, CultureInfo.InvariantCulture);

    internal static string Ppm(double ppm) => (ppm >= 0 ? "+" : "") + N(ppm, "0.0") + " ppm";

    internal static string Micro(double volts, string unit = "V") => (volts >= 0 ? "+" : "") + N(volts * 1e6, "0.00") + " µ" + unit;

    // Nominal size of a 522 range (V or A), for "ppm of range".
    internal static double Nominal(Edc522Range r) => r switch
    {
        Edc522Range.Millivolts100 => 0.1,
        Edc522Range.Volts1 => 1,
        Edc522Range.Volts10 => 10,
        Edc522Range.Volts100 => 100,
        Edc522Range.Volts1000 => 1000,
        Edc522Range.Milliamps10 => 0.01,
        _ => 0.1,
    };

    // The 522's 1-year spec (manual 1.2.1): E: 20 ppm of setting + 5 ppm of range + 2 µV;
    // I: 50 ppm of setting + 200 nA.
    internal static double SourceTolerance(Edc522Range r, double value) => r.IsCurrent()
        ? 50e-6 * Math.Abs(value) + 200e-9
        : 20e-6 * Math.Abs(value) + 5e-6 * Nominal(r) + 2e-6;

    // Keithley 2001 DC volts, 2-year spec (ppm of reading + ppm of range), by range full scale.
    private static (double Reading, double Range) MeterSpec(double fullScale) => fullScale switch
    {
        <= 0.25 => (50, 6),
        <= 2.5 => (32, 2),
        <= 25 => (32, 4),
        <= 250 => (52, 3),
        _ => (55, 6),
    };

    internal static double MeterTolerance(double fullScale, double volts, double allowancePpm)
    {
        var (reading, range) = MeterSpec(fullScale);
        return ((reading + allowancePpm) * Math.Abs(volts) + range * fullScale) / 1e6;
    }

    // The smallest DC volts range that holds this voltage (the Keithleys read 5 % over range).
    internal static double MeterRange(double volts) =>
        KeithleyDmmRanges.For(KeithleyDmmFunction.DcVoltage).Select(r => r.FullScale)
            .First(fs => Math.Abs(volts) <= fs * 1.04 || fs >= 1000);

    internal static string RangeLabel(double fullScale) =>
        KeithleyDmmRanges.Match(KeithleyDmmFunction.DcVoltage, fullScale)?.Label ?? N(fullScale) + " V";

    // ------------------------------------------------------------------ the bench (per phase)

    // One point's readings: means, standard deviations and counts per meter, in volts at the
    // meters (across the resistor for Current).
    // C and SdC are NaN without a meter C.
    internal sealed record Point(double Set, double A, double B, double SdA, double SdB, int Count,
        double C = double.NaN, double SdC = double.NaN)
    {
        public double SeA => Count > 1 ? SdA / Math.Sqrt(Count) : double.NaN;
        public double SeB => Count > 1 ? SdB / Math.Sqrt(Count) : double.NaN;
        public double SeC => Count > 1 ? SdC / Math.Sqrt(Count) : double.NaN;
    }

    // HP 34401A DC volts, 1-year spec (ppm of reading + ppm of range), by range full scale.
    private static (double Reading, double Range) Hp34401aSpec(double fullScale) => fullScale switch
    {
        <= 0.15 => (50, 35),
        <= 1.5 => (40, 7),
        <= 15 => (35, 5),
        <= 150 => (45, 6),
        _ => (45, 10),
    };

    // Which of two meters a third sides with, from their differences to it (same units):
    // "A", "B", or null when it can't tell (both close, or both far).
    internal static string? Sides(double aMinusC, double bMinusC, double resolution)
    {
        var a = Math.Abs(aMinusC);
        var b = Math.Abs(bMinusC);
        // Only a clear call: C nearer one than the noise, and within half the A-B gap of it
        // (C well away from both, e.g. its own calibration error, says nothing about A vs B).
        var gap = Math.Abs(aMinusC - bMinusC);
        if (Math.Abs(a - b) <= resolution || Math.Min(a, b) > gap / 2)
            return null;
        return a < b ? "A" : "B";
    }

    // The instruments as one phase drives them.
    internal sealed class Rig
    {
        private readonly IPhaseContext _ctx;
        private readonly CalibratorCheckTemplate _template;
        private readonly Dictionary<IMultimeter, double> _meterRange = new();

        public Rig(IPhaseContext ctx, CalibratorCheckTemplate template)
        {
            _ctx = ctx;
            _template = template;
            Source = ctx.Role<Edc522>(SourceRole);
            MeterA = ctx.Role<KeithleyScpiDmm>(MeterARole);
            MeterB = ctx.Role<KeithleyScpiDmm>(MeterBRole);
            MeterC = ctx.OptionalRole<IMultimeter>(MeterCRole);
            Length = ctx.ProgrammeSettings["length"];
            Settle = TimeSpan.FromSeconds(ctx.Settings.Number("settle"));
            Readings = Math.Max(1, ctx.Settings.Integer("readings"));
            Allowance = ctx.ProgrammeSettings.Number("meterAllowance");
            MaxVolts = template.IsCurrent ? 111 : ctx.ProgrammeSettings.Number("maxVolts");
            Shunt = template.IsCurrent ? ctx.ProgrammeSettings.Number("shunt") : 1;
            ShuntPpm = template.IsCurrent ? ctx.ProgrammeSettings.Number("shuntPpm") : 0;
        }

        public Edc522 Source { get; }
        public KeithleyScpiDmm MeterA { get; }
        public KeithleyScpiDmm MeterB { get; }
        public IMultimeter? MeterC { get; }
        public bool HasC => MeterC is not null;
        public string Length { get; }
        public TimeSpan Settle { get; }
        public int Readings { get; }
        public double Allowance { get; }
        public double MaxVolts { get; }
        public double Shunt { get; }
        public double ShuntPpm { get; }
        public bool IsCurrent => _template.IsCurrent;
        public string Unit => IsCurrent ? "A" : "V";
        public string NameA => MeterName(MeterA, "A");
        public string NameB => MeterName(MeterB, "B");
        public string NameC => MeterC is null ? "C" : MeterName(MeterC, "C");

        private static string MeterName(IMultimeter m, string fallback) => m switch
        {
            Keithley2002 => "2002",
            Keithley2001 => "2001",
            Agilent34401A => "34401A",
            _ => fallback,
        };

        // The range meter C reads on when A and B are on fullScaleA (a Keithley range) for this
        // voltage. A 34401A's ranges are decades (0.1 ... 1000 V, 20 % over): the one that holds
        // both the voltage and about half of A's range, so C stays put whenever A does.
        public double RangeC(double fullScaleA, double volts)
        {
            if (MeterC is not Agilent34401A)
                return fullScaleA;
            var need = Math.Max(Math.Abs(volts), fullScaleA / 2.1);
            return Agilent34401aRanges.For(Agilent34401aFunction.DcVoltage).Select(r => r.FullScale)
                .First(fs => need <= fs * 1.2 || fs >= 1000);
        }

        // Meter C's spec at this voltage on this range (V).
        public double ToleranceC(double fullScaleC, double volts)
        {
            if (MeterC is not Agilent34401A)
                return MeterTolerance(fullScaleC, volts, Allowance);
            var (reading, range) = Hp34401aSpec(fullScaleC);
            return (reading * Math.Abs(volts) + range * fullScaleC) / 1e6;
        }

        // A difference of meter C's reading from A's or B's that is beyond its noise (V).
        public double ResolutionC(Point p) => 3 * Math.Max(Math.Max(p.SeA, p.SeB), p.SeC) + 0.3e-6;

        // The voltage the meters see for a 522 value.
        public double MeterVolts(double value) => IsCurrent ? value * Shunt : value;

        // A meter reading as the 522's quantity (current through the resistor for Current).
        public double AsValue(double volts) => IsCurrent ? volts / Shunt : volts;

        // DC volts, integration time and filter from the run length; autozero on.
        public async Task PrepareMetersAsync()
        {
            var nplc = Length == Quick ? 1 : 10;
            var filter = Length == Long;
            var keithleys = new List<KeithleyScpiDmm> { MeterA, MeterB };
            if (MeterC is KeithleyScpiDmm kc)
                keithleys.Add(kc);
            if (MeterC is Agilent34401A hp)
            {
                // No digital filter; a longer integration (100 NPLC) on Long runs instead.
                var hpNplc = Length == Long ? 100 : nplc;
                await hp.SetFunctionAsync(Agilent34401aFunction.DcVoltage);
                await hp.SetNplcAsync(Agilent34401aFunction.DcVoltage, hpNplc);
                await hp.SetInputHighImpedanceAsync(true);
                try
                {
                    await hp.SetAutozeroAsync(true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _ctx.Log($"34401A: autozero not changed ({ex.Message}).");
                }
                _ctx.Log($"Meter C (34401A): DC volts, NPLC {hpNplc}, autozero on, 10 GΩ input.");
            }
            foreach (var m in keithleys)
            {
                await m.SetFunctionAsync(KeithleyDmmFunction.DcVoltage);
                // Seen refused with -221 "Settings conflict" on a later phase although it was
                // accepted (and stays on) from the first; not worth failing the run over.
                try
                {
                    await m.SetAutozeroAsync(true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _ctx.Log($"{MeterName(m, "meter")}: autozero not changed ({ex.Message}).");
                }
                await m.SetNplcAsync(KeithleyDmmFunction.DcVoltage, nplc);
                if (filter)
                {
                    await m.SetFilterTypeAsync(KeithleyDmmFunction.DcVoltage, KeithleyFilterType.Repeating);
                    await m.SetFilterCountAsync(KeithleyDmmFunction.DcVoltage, 10);
                }
                await m.SetFilterAsync(KeithleyDmmFunction.DcVoltage, filter);
            }
            _ctx.Log($"Meters: DC volts, NPLC {nplc}, autozero on, filter {(filter ? "repeating ×10" : "off")}.");
        }

        // volts: what the meters are about to read, for choosing meter C's range.
        public async Task SetMeterRangesAsync(double fullScaleA, double fullScaleB, double volts)
        {
            await SetRangeAsync(MeterA, fullScaleA);
            await SetRangeAsync(MeterB, fullScaleB);
            if (MeterC is not null)
                await SetRangeAsync(MeterC, RangeC(fullScaleA, volts));
        }

        private async Task SetRangeAsync(IMultimeter meter, double fullScale)
        {
            if (_meterRange.TryGetValue(meter, out var current) && current == fullScale)
                return;
            switch (meter)
            {
                case KeithleyScpiDmm k:
                    await k.SetRangeAsync(KeithleyDmmFunction.DcVoltage, fullScale);
                    break;
                case Agilent34401A hp:
                    await hp.SetRangeAsync(Agilent34401aFunction.DcVoltage, fullScale);
                    break;
            }
            _meterRange[meter] = fullScale;
        }

        public bool Allowed(Edc522Range range, double value)
        {
            if (!Source.Model.Has(range))
                return false;
            return Math.Abs(MeterVolts(value)) <= MaxVolts + 1e-9 || IsCurrent;
        }

        // Sets the 522 (and optionally the meters' range: by default the one that suits the
        // value), settles, and averages the readings.
        public async Task<Point> MeasureAsync(Edc522Setting setting, string label, double? progress,
            double? meterRange = null, double? meterRangeB = null)
        {
            var volts = MeterVolts(setting.Crowbar ? 0 : setting.Value);
            if (!IsCurrent && Math.Abs(volts) >= 30)
                _ctx.Log($"Warning: {Format(setting.Value)} on the output - hazardous voltage on the terminals.");
            var rangeA = meterRange ?? MeterRange(volts);
            await Source.SetAsync(setting);
            await SetMeterRangesAsync(rangeA, meterRangeB ?? rangeA, volts);

            _ctx.SetStatus($"{label}: settling {Settle.TotalSeconds:0} s", progress);
            if (Settle > TimeSpan.Zero)
                await Task.Delay(Settle, _ctx.Cancellation);

            var a = new List<double>();
            var b = new List<double>();
            var c = new List<double>();
            for (var i = 0; i < Readings; i++)
            {
                _ctx.SetStatus($"{label}: reading {i + 1} of {Readings}", progress);
                var sample = await _ctx.NextSampleAsync();
                if (sample[AChannel] is { } va)
                    a.Add(va);
                if (sample[BChannel] is { } vb)
                    b.Add(vb);
                if (HasC && sample[CChannel] is { } vc)
                    c.Add(vc);
            }
            if (a.Count == 0 || b.Count == 0 || (HasC && c.Count == 0))
                throw new ProgrammeAbortException(
                    $"{label}: no usable readings from {(a.Count == 0 ? NameA : b.Count == 0 ? NameB : NameC)} (overloaded?).");
            var count = HasC ? Math.Min(Math.Min(a.Count, b.Count), c.Count) : Math.Min(a.Count, b.Count);
            return new Point(setting.Crowbar ? 0 : setting.Value, a.Average(), b.Average(), Sd(a), Sd(b), count,
                HasC ? c.Average() : double.NaN, HasC ? Sd(c) : double.NaN);
        }

        public string Format(double value) => IsCurrent
            ? N(value * 1e3, "0.######") + " mA"
            : Math.Abs(value) < 1 ? N(value * 1e3, "0.####") + " mV" : N(value, "0.######") + " V";

        public void Result(string label, double number, string unit, string text) =>
            _ctx.SetSummary(LabelledValue.Of(label, number, unit, text));

        public void Note(string label, string text) => _ctx.SetSummary(label, text);

        public void Log(string message) => _ctx.Log(message);

        private static double Sd(List<double> v)
        {
            if (v.Count < 2)
                return 0;
            var mean = v.Average();
            return Math.Sqrt(v.Sum(x => (x - mean) * (x - mean)) / (v.Count - 1));
        }
    }

    // ------------------------------------------------------------------ phases

    private abstract class CheckPhase(CalibratorCheckTemplate template) : PhaseType
    {
        protected CalibratorCheckTemplate Template { get; } = template;

        public override IReadOnlyList<string> ChannelKeys => [SetChannel, AChannel, BChannel];

        // Which run lengths this phase runs in.
        protected virtual string RunsInDefault => "all";

        public override IReadOnlyList<ParameterDefinition> Settings => [.. CommonSettings, .. OwnSettings];

        protected virtual IReadOnlyList<ParameterDefinition> OwnSettings => [];

        private IReadOnlyList<ParameterDefinition> CommonSettings =>
        [
            new ParameterDefinition
            {
                Key = "runsIn", Label = "Runs in", Kind = ParameterKind.Choice, Default = RunsInDefault,
                Choices = _ =>
                [
                    new("all", "Every run"),
                    new(Standard, "Standard and Long runs"),
                    new(Long, "Long runs only"),
                ],
            },
            Number("settle", "Settle", "s", Auto, min: 0, help: "Wait after each change before reading. Auto: from the run length."),
            Number("readings", "Readings per point", "", Auto, min: 1, max: 1000, help: "Averaged for each point. Auto: from the run length."),
        ];

        public override async Task<string> RunAsync(IPhaseContext context)
        {
            var runsIn = context.Settings["runsIn"];
            var length = context.ProgrammeSettings["length"];
            if (runsIn != "all" && Rank(length) < Rank(runsIn))
                return $"Not run: only in {(runsIn == Long ? "Long runs" : "Standard and Long runs")}.";

            var rig = new Rig(context, Template);
            await rig.PrepareMetersAsync();
            return await RunCheckAsync(context, rig);
        }

        protected abstract Task<string> RunCheckAsync(IPhaseContext context, Rig rig);

        // Points this phase measures, for the time estimate.
        protected abstract int EstimatePoints(ArgumentValues settings);

        public override string Summarize(ArgumentValues settings)
        {
            try
            {
                var points = EstimatePoints(settings);
                var settle = settings.Number("settle");
                var readings = settings.Number("readings");
                var minutes = points * (settle + readings * 1.0) / 60;
                return $"{points} points × {N(readings)} readings, ~{Math.Max(1, Math.Round(minutes))} min";
            }
            catch (FormatException)
            {
                return "";
            }
        }

        protected static Edc522Setting At(Edc522Range range, double value, bool crowbar = false) => new(range, value, crowbar);

        // Verdict text for a difference against a tolerance.
        protected static string Mark(double difference, double tolerance) => Math.Abs(difference) <= tolerance ? "✓" : "⚠";
    }

    // ---- Zero: the 522 at +0 on each range, and crowbarred; the meters on 200 mV.

    private sealed class ZeroPhase(CalibratorCheckTemplate t) : CheckPhase(t)
    {
        public override string Key => "zero";
        public override string DisplayName => "Zero";
        public override string Description =>
            "The 522 shorted (crowbar), then at zero on each range, read on the meters' 200 mV range. Crowbar shows the "
            + "meters' own offset and thermal EMFs; each range's zero minus that is the 522's zero error, which both "
            + "meters should agree on (cal steps 2, 3, 3A).";

        protected override int EstimatePoints(ArgumentValues s) => Template.IsCurrent ? 3 : 5;

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            var ranges = rig.Source.Model.Ranges.Where(r => r.IsCurrent() == rig.IsCurrent && r != Edc522Range.Volts1000).ToList();
            var total = ranges.Count + 1;
            var crowbar = await rig.MeasureAsync(At(Edc522Range.Volts10, 0, crowbar: true), "Crowbar", 0, meterRange: 0.2);
            rig.Result($"Crowbar · {rig.NameA}", crowbar.A, "V", $"{Micro(crowbar.A)} (meter offset + thermal EMF)");
            rig.Result($"Crowbar · {rig.NameB}", crowbar.B, "V", $"{Micro(crowbar.B)} (meter offset + thermal EMF)");
            if (rig.HasC)
                rig.Result($"Crowbar · {rig.NameC}", crowbar.C, "V", $"{Micro(crowbar.C)} (meter offset + thermal EMF)");

            var worst = 0.0;
            var i = 1;
            foreach (var range in ranges)
            {
                var p = await rig.MeasureAsync(At(range, 0), $"0 on {range.Label()}", (double)i++ / total, meterRange: 0.2);
                var za = p.A - crowbar.A;
                var zb = p.B - crowbar.B;
                // The zero of the 522 itself, in its own unit (current: through the resistor).
                var zeroA = rig.AsValue(za);
                var zeroB = rig.AsValue(zb);
                var tol = SourceTolerance(range, 0);
                var agree = Math.Abs(za - zb) <= 2e-6 + 3 * Math.Max(p.SeA, p.SeB);
                rig.Result($"{range.Label()} zero · {rig.NameA}", zeroA, rig.Unit,
                    $"{Micro(zeroA, rig.Unit)} {Mark(zeroA, tol)} (spec ±{N(tol * 1e6, "0.##")} µ{rig.Unit})");
                rig.Result($"{range.Label()} zero · {rig.NameB}", zeroB, rig.Unit,
                    $"{Micro(zeroB, rig.Unit)} {Mark(zeroB, tol)} · meters {(agree ? "agree" : "differ")}");
                if (rig.HasC)
                {
                    var zeroC = rig.AsValue(p.C - crowbar.C);
                    rig.Result($"{range.Label()} zero · {rig.NameC}", zeroC, rig.Unit, $"{Micro(zeroC, rig.Unit)} {Mark(zeroC, tol)}");
                }
                worst = Math.Max(worst, Math.Max(Math.Abs(zeroA), Math.Abs(zeroB)) / tol);
            }
            var verdict = worst <= 1 ? "✓ every range's zero within the 522's spec" : $"⚠ a zero is {N(worst, "0.0")}× the 522's spec";
            rig.Note("Zero verdict", verdict);
            return verdict;
        }
    }

    // ---- Reversal: +V, -V, +V, -V on one range.

    private sealed class ReversalPhase(CalibratorCheckTemplate t) : CheckPhase(t)
    {
        public override string Key => "reversal";
        public override string DisplayName => "Polarity reversal";
        public override string Description =>
            "+V, −V, +V, −V on one 522 range. (V₊ − V₋)/2 is the magnitude with the meters' offsets and thermal EMFs "
            + "cancelled - the cleanest comparison of the two meters; (V₊ + V₋)/2 is the remaining asymmetry.";

        protected override IReadOnlyList<ParameterDefinition> OwnSettings =>
        [
            new ParameterDefinition
            {
                Key = "range", Label = "522 range", Kind = ParameterKind.Choice,
                Default = Template.IsCurrent ? nameof(Edc522Range.Milliamps10) : nameof(Edc522Range.Volts10),
                Choices = _ => [.. Enum.GetValues<Edc522Range>().Where(r => r.IsCurrent() == Template.IsCurrent).Select(r => new ParameterChoice(r.ToString(), r.Label()))],
            },
            Number("fraction", "Value", "% of range", "100", min: 1, max: 111),
        ];

        protected override int EstimatePoints(ArgumentValues s) => 4;

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            var range = ctx.Settings.Enum<Edc522Range>("range");
            var value = Nominal(range) * ctx.Settings.Number("fraction") / 100;
            if (!rig.Allowed(range, value))
                return $"Not run: {rig.Format(value)} on {range.Label()} is above the highest voltage, or this 522 has no {range.Label()} range.";

            var plus = new List<Point>();
            var minus = new List<Point>();
            for (var i = 0; i < 4; i++)
            {
                var sign = i % 2 == 0 ? 1 : -1;
                var p = await rig.MeasureAsync(At(range, sign * value), $"{(sign > 0 ? "+" : "−")}{rig.Format(value)}", i / 4.0);
                (sign > 0 ? plus : minus).Add(p);
            }
            double Mag(Func<Point, double> f) => (plus.Average(f) - minus.Average(f)) / 2;
            double Asym(Func<Point, double> f) => (plus.Average(f) + minus.Average(f)) / 2;

            var magA = rig.AsValue(Mag(p => p.A));
            var magB = rig.AsValue(Mag(p => p.B));
            var errA = (magA - value) / value * 1e6;
            var errB = (magB - value) / value * 1e6;
            var meterVolts = rig.MeterVolts(value);
            var fs = MeterRange(meterVolts);
            var tolMeterPpm = MeterTolerance(fs, meterVolts, rig.Allowance) / Math.Abs(meterVolts) * 1e6;
            var tolSourcePpm = SourceTolerance(range, value) / value * 1e6 + rig.ShuntPpm;
            var abPpm = errB - errA;

            rig.Result($"{rig.NameA} magnitude", errA, "ppm", $"{Ppm(errA)} vs setting {Mark(errA, tolSourcePpm + tolMeterPpm)}");
            rig.Result($"{rig.NameB} magnitude", errB, "ppm", $"{Ppm(errB)} vs setting {Mark(errB, tolSourcePpm + tolMeterPpm)}");
            rig.Result($"{rig.NameB} − {rig.NameA}", abPpm, "ppm",
                $"{Ppm(abPpm)} {Mark(abPpm, 2 * tolMeterPpm)} (offset-free; tolerance ±{N(2 * tolMeterPpm, "0")} ppm)");
            rig.Result($"Asymmetry · {rig.NameA}", rig.AsValue(Asym(p => p.A)), rig.Unit, Micro(rig.AsValue(Asym(p => p.A)), rig.Unit));
            rig.Result($"Asymmetry · {rig.NameB}", rig.AsValue(Asym(p => p.B)), rig.Unit, Micro(rig.AsValue(Asym(p => p.B)), rig.Unit));

            // The 522's asymmetry is the same whichever meter reads it; when the meters' figures
            // differ, one meter's + and − gains differ (by twice the gap, relative).
            var asymGapPpm = (rig.AsValue(Asym(p => p.A)) - rig.AsValue(Asym(p => p.B))) / value * 1e6;
            var asymGapVolts = Math.Abs(Asym(p => p.A) - Asym(p => p.B));
            if (Math.Abs(asymGapPpm) > 1 && asymGapVolts > 1e-6 + 3 * Math.Max(plus.Max(p => Math.Max(p.SeA, p.SeB)), minus.Max(p => Math.Max(p.SeA, p.SeB))))
                rig.Result("Asymmetry gap", 2 * asymGapPpm, "ppm",
                    $"⚠ the meters disagree on the asymmetry: one meter's + and − readings differ by {Ppm(2 * asymGapPpm)}"
                    + (rig.HasC ? "" : " (a third meter, Meter C, can tell which)"));

            var referee = "";
            if (rig.HasC)
            {
                var magC = rig.AsValue(Mag(p => p.C));
                var errC = (magC - value) / value * 1e6;
                var fsC = rig.RangeC(fs, meterVolts);
                var tolC = rig.ToleranceC(fsC, meterVolts) / Math.Abs(meterVolts) * 1e6;
                rig.Result($"{rig.NameC} magnitude", errC, "ppm", $"{Ppm(errC)} vs setting {Mark(errC, tolSourcePpm + tolC)}");
                var asymC = rig.AsValue(Asym(p => p.C));
                rig.Result($"Asymmetry · {rig.NameC}", asymC, rig.Unit, Micro(asymC, rig.Unit));

                // The 522's asymmetry is the same for all three: the meter whose figure stands
                // apart from the other two is the one whose + and − readings differ.
                var resolution = rig.AsValue(rig.ResolutionC(plus[0]) + 1e-6);
                var asymA = rig.AsValue(Asym(p => p.A));
                var asymB = rig.AsValue(Asym(p => p.B));
                if (Math.Abs(asymA - asymB) > resolution)
                {
                    var side = Sides(asymA - asymC, asymB - asymC, resolution);
                    var odd = side == "A" ? rig.NameB : side == "B" ? rig.NameA : null;
                    var text = odd is null
                        ? $"{rig.NameC} can't tell: {Micro(asymC, rig.Unit)}, between {rig.NameA} and {rig.NameB} or far from both"
                        : $"{rig.NameC} sides with {(side == "A" ? rig.NameA : rig.NameB)} → {odd}'s + and − readings differ";
                    rig.Note("Asymmetry referee", text);
                    referee += $"; asymmetry: {text}";
                }

                var magSide = Sides(errA - errC, errB - errC, 2);
                if (Math.Abs(abPpm) > 2)
                    referee += $"; magnitude: {rig.NameC} {Ppm(errC)}"
                        + (magSide is null ? "" : $", closer to {(magSide == "A" ? rig.NameA : rig.NameB)}");
            }

            var agree = Math.Abs(abPpm) <= 2 * tolMeterPpm;
            var verdict = $"{(agree ? "✓ meters agree" : "⚠ meters disagree")} within {Ppm(abPpm)}; 522 reads {Ppm(errA)} by {rig.NameA}{referee}";
            rig.Note("Reversal verdict", verdict);
            return verdict;
        }
    }

    // ---- Linearity: the most significant digit 1..10, plus 10 on the 2nd-4th digits.

    private sealed class LinearityPhase(CalibratorCheckTemplate t) : CheckPhase(t)
    {
        public override string Key => "linearity";
        public override string DisplayName => "Linearity";
        public override string Description =>
            "Steps the most significant digit 1…10 (and 10 on the 2nd-4th digits) on one range, with the meters on one "
            + "fixed range. The deviation from a straight line cancels the meters' gain: a deviation both meters see is "
            + "the 522's digit weight (cal steps 4-16, R1-R10 and R14-R16 in the 521 service guide).";

        protected override IReadOnlyList<ParameterDefinition> OwnSettings =>
        [
            new ParameterDefinition
            {
                Key = "range", Label = "522 range", Kind = ParameterKind.Choice,
                Default = Template.IsCurrent ? nameof(Edc522Range.Milliamps10) : nameof(Edc522Range.Volts10),
                Choices = _ => [.. Enum.GetValues<Edc522Range>().Where(r => r.IsCurrent() == Template.IsCurrent).Select(r => new ParameterChoice(r.ToString(), r.Label()))],
            },
        ];

        protected override int EstimatePoints(ArgumentValues s) => 13;

        // (label, fraction of range, trim pot in the 521 procedure)
        private static IReadOnlyList<(string Label, double Fraction, string Pot)> Steps(string length) => length == Quick
            ? [("MSD 2", 0.2, "R2"), ("MSD 5", 0.5, "R5"), ("MSD 10", 1.0, "R10")]
            :
            [
                ("4SD 10", 0.001, "R16"), ("3SD 10", 0.01, "R15"), ("2SD 10", 0.1, "R14"),
                ("MSD 1", 0.1, "R1"), ("MSD 2", 0.2, "R2"), ("MSD 3", 0.3, "R3"), ("MSD 4", 0.4, "R4"), ("MSD 5", 0.5, "R5"),
                ("MSD 6", 0.6, "R6"), ("MSD 7", 0.7, "R7"), ("MSD 8", 0.8, "R8"), ("MSD 9", 0.9, "R9"), ("MSD 10", 1.0, "R10"),
            ];

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            var range = ctx.Settings.Enum<Edc522Range>("range");
            if (!rig.Allowed(range, Nominal(range)))
                return $"Not run: {range.Label()} is above the highest voltage, or this 522 has no such range.";

            var steps = Steps(rig.Length);
            var meterRange = MeterRange(rig.MeterVolts(Nominal(range)));
            var points = new List<(string Label, string Pot, double Set, Point P)>();
            for (var i = 0; i < steps.Count; i++)
            {
                var (label, fraction, pot) = steps[i];
                // "2SD 10" is the same value as "MSD 1" but made from different digits.
                var value = Nominal(range) * fraction;
                var setting = label.StartsWith("MSD") ? At(range, value) : DigitSetting(range, label);
                var p = await rig.MeasureAsync(setting, $"{label} ({rig.Format(value)})", (double)i / steps.Count, meterRange);
                points.Add((label, pot, value, p));
            }

            // Best straight line (gain and offset) per meter; residuals in ppm of range.
            double[] Residuals(Func<Point, double> f)
            {
                var xs = points.Select(p => p.Set).ToArray();
                var ys = points.Select(p => rig.AsValue(f(p.P))).ToArray();
                var mx = xs.Average();
                var my = ys.Average();
                var gain = xs.Zip(ys).Sum(q => (q.First - mx) * (q.Second - my)) / xs.Sum(x => (x - mx) * (x - mx));
                var offset = my - gain * mx;
                return xs.Zip(ys).Select(q => (q.Second - (gain * q.First + offset)) / Nominal(range) * 1e6).ToArray();
            }
            var ra = Residuals(p => p.A);
            var rb = Residuals(p => p.B);
            var rc = rig.HasC ? Residuals(p => p.C) : null;

            // A digit is "the 522's" when both meters see the same deviation and it's bigger than
            // the meters' linearity (2 ppm of range max for the 2001) plus noise.
            var flagged = new List<string>();
            var noted = new List<string>();
            for (var i = 0; i < points.Count; i++)
            {
                var (label, pot, value, p) = points[i];
                var noise = 3 * Math.Max(p.SeA, p.SeB) / Math.Abs(rig.MeterVolts(Nominal(range))) * 1e6;
                var limit = 3 + noise;
                var shared = Math.Abs(ra[i]) > limit && Math.Abs(rb[i]) > limit && Math.Sign(ra[i]) == Math.Sign(rb[i])
                    && Math.Abs(ra[i] - rb[i]) <= limit;
                var oneMeter = !shared && (Math.Abs(ra[i]) > limit || Math.Abs(rb[i]) > limit) && Math.Abs(ra[i] - rb[i]) > limit;
                // A deviation both meters see is the 522's; it only matters beyond its spec at
                // that value (the fit's gain and offset are already taken out).
                var specPpm = SourceTolerance(range, value) / Nominal(range) * 1e6;
                var outOfSpec = shared && Math.Abs((ra[i] + rb[i]) / 2) > specPpm;
                var where = Template.IsCurrent ? label : pot;
                var tag = outOfSpec ? $" ⚠ both meters → 522 digit beyond spec ±{N(specPpm, "0")} ({where})"
                    : shared ? $" · both meters → 522 digit ({where}), within spec ±{N(specPpm, "0")}"
                    : oneMeter ? " ⚠ one meter only → that meter" : " ✓";
                rig.Result($"{label} ({rig.Format(value)})", ra[i], "ppm of range",
                    $"{rig.NameA} {Ppm(ra[i])} · {rig.NameB} {Ppm(rb[i])}{(rc is null ? "" : $" · {rig.NameC} {Ppm(rc[i])}")}{tag}");
                if (outOfSpec)
                    flagged.Add($"{label}{(Template.IsCurrent ? "" : $" ({pot})")}");
                else if (shared)
                    noted.Add($"{label}{(Template.IsCurrent ? "" : $" ({pot})")} {Ppm((ra[i] + rb[i]) / 2)}");
            }
            var verdict = flagged.Count > 0
                ? $"⚠ both meters see a digit beyond the 522's spec at {string.Join(", ", flagged)}"
                : noted.Count > 0
                    ? $"✓ within spec; digit errors both meters see (ppm of range): {string.Join(", ", noted)}"
                    : "✓ no digit deviates by more than ~3 ppm of range on both meters";
            rig.Note("Linearity verdict", verdict);
            return verdict;
        }

        // 10 on the 2nd, 3rd or 4th digit ("0J00000"-style), the same value as a plain setting
        // but made from that digit's weight - the 521 procedure's steps 14-16.
        private static Edc522Setting DigitSetting(Edc522Range range, string label)
        {
            var place = label[0] - '0'; // 2, 3 or 4
            var value = Nominal(range) * Math.Pow(10, -(place - 1));
            var digits = new string('0', place - 1) + "J" + new string('0', 6 - place);
            return new Edc522Setting(range, value, false) { Digits = digits };
        }
    }

    // ---- Range overlap: the same value from two adjacent 522 ranges, meter range fixed.

    private sealed class OverlapPhase(CalibratorCheckTemplate t) : CheckPhase(t)
    {
        public override string Key => "overlap";
        public override string DisplayName => "Range overlap";
        public override string Description =>
            "The same value (± to cancel zero offsets) from two adjacent 522 ranges (lower, upper, lower again to cancel drift), read on the same "
            + "meter range, so the meters' accuracy and the value itself cancel: the 522's range-to-range scaling "
            + "(cal steps 17, 18 and the 1 V option). Both meters should report nearly the same number.";

        private IEnumerable<(Edc522Range Low, Edc522Range High)> Pairs(Edc522Model? model)
        {
            var ranges = (model?.Ranges ?? Enum.GetValues<Edc522Range>())
                .Where(r => r.IsCurrent() == Template.IsCurrent && r != Edc522Range.Volts1000).OrderBy(Nominal).ToList();
            for (var i = 0; i + 1 < ranges.Count; i++)
                yield return (ranges[i], ranges[i + 1]);
        }

        protected override int EstimatePoints(ArgumentValues s) => 6 * (Template.IsCurrent ? 1 : 3);

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            var pairs = Pairs(rig.Source.Model).Where(p => rig.Allowed(p.Low, Nominal(p.Low))).ToList();
            var worst = 0.0;
            var lines = new List<string>();
            for (var i = 0; i < pairs.Count; i++)
            {
                var (low, high) = pairs[i];
                var value = Nominal(low);
                var meterRange = MeterRange(rig.MeterVolts(value));
                var progress = (double)i / pairs.Count;
                // ± on each range: (V₊ − V₋)/2 drops each range's zero offset (on this 522 the
                // 1 V range's +15 µV alone is 150 ppm of 0.1 V), leaving the scaling.
                async Task<Point> Magnitude(Edc522Range r, string again)
                {
                    var plus = await rig.MeasureAsync(At(r, value), $"+{rig.Format(value)} on {r.Label()}{again}", progress, meterRange);
                    var minus = await rig.MeasureAsync(At(r, -value), $"−{rig.Format(value)} on {r.Label()}{again}", progress, meterRange);
                    return new Point(value, (plus.A - minus.A) / 2, (plus.B - minus.B) / 2,
                        Math.Max(plus.SdA, minus.SdA), Math.Max(plus.SdB, minus.SdB), Math.Min(plus.Count, minus.Count),
                        (plus.C - minus.C) / 2, Math.Max(plus.SdC, minus.SdC));
                }
                var l1 = await Magnitude(low, "");
                var h = await Magnitude(high, "");
                var l2 = await Magnitude(low, " again");
                var da = (h.A - (l1.A + l2.A) / 2) / rig.MeterVolts(value) * 1e6;
                var db = (h.B - (l1.B + l2.B) / 2) / rig.MeterVolts(value) * 1e6;
                var dc = (h.C - (l1.C + l2.C) / 2) / rig.MeterVolts(value) * 1e6;
                var tol = (SourceTolerance(low, value) + SourceTolerance(high, value)) / value * 1e6;
                var agree = Math.Abs(da - db) <= 3 + 3e6 * Math.Max(h.SeA, h.SeB) / Math.Abs(rig.MeterVolts(value));
                rig.Result($"{high.Label()} vs {low.Label()} at {rig.Format(value)}", da, "ppm",
                    $"{rig.NameA} {Ppm(da)} · {rig.NameB} {Ppm(db)}{(rig.HasC ? $" · {rig.NameC} {Ppm(dc)}" : "")} {Mark(da, tol)} (spec ±{N(tol, "0")} ppm) · meters {(agree ? "agree" : "differ")}");
                worst = Math.Max(worst, Math.Abs(da) / tol);
                lines.Add($"{high.Label()}/{low.Label()} {Ppm(da)}");
            }
            if (pairs.Count == 0)
                return "Not run: no pair of ranges within the highest voltage.";
            var verdict = $"{(worst <= 1 ? "✓ within the 522's spec" : "⚠ outside the 522's spec")}: {string.Join(", ", lines)}";
            rig.Note("Range overlap verdict", verdict);
            return verdict;
        }
    }

    // ---- Meter crossover: the 522 held, each meter on two adjacent ranges.

    private sealed class CrossoverPhase(CalibratorCheckTemplate t) : CheckPhase(t)
    {
        public override string Key => "crossover";
        public override string DisplayName => "Meter range crossover";
        public override string Description =>
            "The 522 held at 0.19 / 1.9 / 19 V while each meter reads it on two adjacent ranges (lower, upper, lower), "
            + "so the 522 cancels: each meter's own range-to-range scaling - this is what says which meter is off.";

        protected override string RunsInDefault => Standard;

        protected override int EstimatePoints(ArgumentValues s) => 9;

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            var points = new[] { (0.19, 0.2, 2.0), (1.9, 2.0, 20.0), (19.0, 20.0, 200.0) }
                .Where(p => p.Item1 <= rig.MaxVolts).ToList();
            var lines = new List<string>();
            var worst = 0.0;
            for (var i = 0; i < points.Count; i++)
            {
                var (value, lowFs, highFs) = points[i];
                var range = rig.Source.Model.Fitting(value, current: false)!.Value;
                var progress = (double)i / points.Count;
                var l1 = await rig.MeasureAsync(At(range, value), $"{rig.Format(value)}, meters on {RangeLabel(lowFs)}", progress, lowFs);
                var h = await rig.MeasureAsync(At(range, value), $"{rig.Format(value)}, meters on {RangeLabel(highFs)}", progress, highFs);
                var l2 = await rig.MeasureAsync(At(range, value), $"{rig.Format(value)}, meters on {RangeLabel(lowFs)} again", progress, lowFs);
                var da = (h.A - (l1.A + l2.A) / 2) / value * 1e6;
                var db = (h.B - (l1.B + l2.B) / 2) / value * 1e6;
                var tol = (MeterTolerance(lowFs, value, 0) + MeterTolerance(highFs, value, 0)) / value * 1e6;
                rig.Result($"{RangeLabel(highFs)} vs {RangeLabel(lowFs)} at {rig.Format(value)} · {rig.NameA}", da, "ppm", $"{Ppm(da)} {Mark(da, tol)}");
                rig.Result($"{RangeLabel(highFs)} vs {RangeLabel(lowFs)} at {rig.Format(value)} · {rig.NameB}", db, "ppm", $"{Ppm(db)} {Mark(db, tol)} (spec ±{N(tol, "0")} ppm)");
                worst = Math.Max(worst, Math.Max(Math.Abs(da), Math.Abs(db)) / tol);
                lines.Add($"{RangeLabel(highFs)}/{RangeLabel(lowFs)}: {rig.NameA} {Ppm(da)}, {rig.NameB} {Ppm(db)}");
            }
            if (points.Count == 0)
                return "Not run: above the highest voltage.";
            var verdict = $"{(worst <= 1 ? "✓ both meters' ranges consistent" : "⚠ a meter's ranges disagree")}: {string.Join("; ", lines)}";
            rig.Note("Crossover verdict", verdict);
            return verdict;
        }
    }

    // ---- Decades: absolute points.

    private sealed class DecadesPhase(CalibratorCheckTemplate t) : CheckPhase(t)
    {
        public override string Key => "decades";
        public override string DisplayName => "Decade points";
        public override string Description =>
            "Absolute points (each range's nominal value) against the setting and against each other. Meter A is the "
            + "anchor; a point is ✓ when its error is within the 522's spec plus the meter's.";

        private IReadOnlyList<(Edc522Range Range, double Value)> Points(Edc522Model? model) => Template.IsCurrent
            ? [(Edc522Range.Milliamps10, 0.001), (Edc522Range.Milliamps10, 0.01), (Edc522Range.Milliamps100, 0.1)]
            : [.. (model?.Ranges ?? Enum.GetValues<Edc522Range>())
                .Where(r => !r.IsCurrent() && r != Edc522Range.Volts1000).Select(r => (r, Nominal(r)))];

        protected override int EstimatePoints(ArgumentValues s) => 4;

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            var points = Points(rig.Source.Model).Where(p => rig.Allowed(p.Range, p.Value)).ToList();
            var worstA = 0.0;
            var lines = new List<string>();
            var sided = new List<string>();
            for (var i = 0; i < points.Count; i++)
            {
                var (range, value) = points[i];
                var p = await rig.MeasureAsync(At(range, value), $"{rig.Format(value)} on {range.Label()}", (double)i / points.Count);
                var a = rig.AsValue(p.A);
                var b = rig.AsValue(p.B);
                var errA = (a - value) / value * 1e6;
                var errB = (b - value) / value * 1e6;
                var mv = rig.MeterVolts(value);
                var tolMeter = MeterTolerance(MeterRange(mv), mv, rig.Allowance) / Math.Abs(mv) * 1e6;
                var tolSource = SourceTolerance(range, value) / value * 1e6 + rig.ShuntPpm;
                var tol = tolMeter + tolSource;
                var third = "";
                if (rig.HasC)
                {
                    var errC = (rig.AsValue(p.C) - value) / value * 1e6;
                    var fsC = rig.RangeC(MeterRange(mv), mv);
                    var tolC = rig.ToleranceC(fsC, mv) / Math.Abs(mv) * 1e6 + tolSource;
                    var side = Math.Abs(errB - errA) > 2 * Math.Max(2, rig.ResolutionC(p) / Math.Abs(mv) * 1e6)
                        ? Sides(errA - errC, errB - errC, Math.Max(2, rig.ResolutionC(p) / Math.Abs(mv) * 1e6))
                        : null;
                    third = $" · {rig.NameC} {Ppm(errC)} {Mark(errC, tolC)}"
                        + (side is null ? "" : $" → sides with {(side == "A" ? rig.NameA : rig.NameB)}");
                    if (side is not null)
                        sided.Add($"{rig.Format(value)} with {(side == "A" ? rig.NameA : rig.NameB)}");
                }
                rig.Result($"{rig.Format(value)} on {range.Label()}", errA, "ppm",
                    $"{rig.NameA} {Ppm(errA)} {Mark(errA, tol)} · {rig.NameB} {Ppm(errB)} {Mark(errB, tol)} · Δ {Ppm(errB - errA)} {Mark(errB - errA, 2 * tolMeter)} (±{N(tol, "0")} ppm){third}");
                worstA = Math.Max(worstA, Math.Abs(errA) / tol);
                lines.Add($"{rig.Format(value)} {Ppm(errA)}");
            }
            if (points.Count == 0)
                return "Not run: no point within the highest voltage.";
            var verdict = $"{(worstA <= 1 ? "✓" : "⚠")} by {rig.NameA}: {string.Join(", ", lines)}"
                + (sided.Count > 0 ? $"; {rig.NameC} sides: {string.Join(", ", sided)}" : "");
            rig.Note("Decades verdict", verdict);
            return verdict;
        }
    }

    // ---- Stability: one value held for hours.

    private sealed class StabilityPhase(CalibratorCheckTemplate t) : CheckPhase(t)
    {
        public override string Key => "stability";
        public override string DisplayName => "Stability";
        public override string Description =>
            "One value held for a long time. Drift both meters see is the 522's; drift in one meter only is that "
            + "meter's (the A/B ratio shows it).";

        protected override string RunsInDefault => Long;

        protected override IReadOnlyList<ParameterDefinition> OwnSettings =>
        [
            Number("hours", "Duration", "h", "2", min: 0.01, max: 72),
            new ParameterDefinition
            {
                Key = "range", Label = "522 range", Kind = ParameterKind.Choice,
                Default = Template.IsCurrent ? nameof(Edc522Range.Milliamps10) : nameof(Edc522Range.Volts10),
                Choices = _ => [.. Enum.GetValues<Edc522Range>().Where(r => r.IsCurrent() == Template.IsCurrent).Select(r => new ParameterChoice(r.ToString(), r.Label()))],
            },
        ];

        protected override int EstimatePoints(ArgumentValues s) => 1;

        public override string Summarize(ArgumentValues settings)
        {
            try
            {
                return $"{N(settings.Number("hours"))} h at full scale of {settings.Enum<Edc522Range>("range").Label()}";
            }
            catch (FormatException)
            {
                return "";
            }
        }

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            var range = ctx.Settings.Enum<Edc522Range>("range");
            var value = Nominal(range);
            if (!rig.Allowed(range, value))
                return $"Not run: {rig.Format(value)} is above the highest voltage, or this 522 has no {range.Label()} range.";
            var duration = TimeSpan.FromHours(ctx.Settings.Number("hours"));

            await rig.Source.SetAsync(At(range, value));
            await rig.SetMeterRangesAsync(MeterRange(rig.MeterVolts(value)), MeterRange(rig.MeterVolts(value)), rig.MeterVolts(value));
            ctx.SetStatus($"{rig.Format(value)}: settling {rig.Settle.TotalSeconds:0} s", 0);
            await Task.Delay(rig.Settle, ctx.Cancellation);

            var start = ctx.Elapsed;
            var t = new List<double>();
            var a = new List<double>();
            var b = new List<double>();
            var c = new List<double>();
            while (ctx.Elapsed - start < duration)
            {
                var s = await ctx.NextSampleAsync();
                if (s[AChannel] is { } va && s[BChannel] is { } vb && (!rig.HasC || s[CChannel] is not null))
                {
                    t.Add((s.Elapsed - start).TotalHours);
                    a.Add(va);
                    b.Add(vb);
                    if (rig.HasC)
                        c.Add(s[CChannel]!.Value);
                }
                ctx.SetStatus($"{rig.Format(value)}: {Fmt.Duration(ctx.Elapsed - start)} of {Fmt.Duration(duration)}",
                    (ctx.Elapsed - start) / duration);
            }
            if (t.Count < 3)
                return "Too few readings to work out a drift.";

            double Slope(IReadOnlyList<double> y)
            {
                var mt = t.Average();
                var my = y.Average();
                var den = t.Sum(x => (x - mt) * (x - mt));
                return den == 0 ? 0 : t.Zip(y).Sum(q => (q.First - mt) * (q.Second - my)) / den;
            }
            var mv = rig.MeterVolts(value);
            var driftA = Slope(a) / mv * 1e6;
            var driftB = Slope(b) / mv * 1e6;
            var ratio = a.Zip(b).Select(q => q.Second / q.First).ToList();
            var driftRatio = Slope(ratio) / ratio.Average() * 1e6;
            double Span(List<double> y) => (y.Max() - y.Min()) / Math.Abs(mv) * 1e6;

            rig.Result($"Drift · {rig.NameA}", driftA, "ppm/h", $"{Ppm(driftA)}/h (peak-to-peak {N(Span(a), "0.0")} ppm)");
            rig.Result($"Drift · {rig.NameB}", driftB, "ppm/h", $"{Ppm(driftB)}/h (peak-to-peak {N(Span(b), "0.0")} ppm)");
            rig.Result($"Drift · {rig.NameB}/{rig.NameA}", driftRatio, "ppm/h", $"{Ppm(driftRatio)}/h");
            if (rig.HasC)
            {
                var driftC = Slope(c) / mv * 1e6;
                rig.Result($"Drift · {rig.NameC}", driftC, "ppm/h", $"{Ppm(driftC)}/h (peak-to-peak {N(Span(c), "0.0")} ppm)");
            }
            var shared = Math.Abs(driftRatio) < 0.5 * Math.Max(Math.Abs(driftA), Math.Abs(driftB));
            var verdict = $"522 {(shared ? "drift (both meters)" : "and meters disagree on drift")}: {rig.NameA} {Ppm(driftA)}/h, {rig.NameB} {Ppm(driftB)}/h";
            rig.Note("Stability verdict", verdict);
            return verdict;
        }
    }
}
