using System.Globalization;
using NetGpib.Core.Instruments;
using NetGpib.Core.Instruments.Catalog;

namespace NetGpib.Core.Programmes.MeterComparison;

// Compares multimeters' DC volts with a reference meter: one source, every meter across it,
// all read together. Each tested meter's reading minus the reference's is worked out sample
// by sample, so the source's own accuracy - and most of its noise and drift - cancels: any
// voltage source will do (a 522, a SourceMeter, even a bench supply), a noisier one just
// needs more readings to average down.
//
// What it reports is how far each meter is from the reference and the shape of that
// difference - a constant offset, a scale (gain) difference, one that changes from range to
// range, or one that bends with voltage (Linearity) - in tables, one row per point.
//
// Proving a meter in its own spec isn't the aim: that needs a reference several times better
// than the meter, which a 6½-digit 2700 isn't for an 8½-digit 2002. Instead the colour of each
// difference says how it compares with both meters' specs added together (plus the noise):
// small against that is good agreement; past it, at least one of the two is outside its spec.
//
// The phases set the meters up themselves (DC volts, a fixed range per point, as quiet as the
// run length allows), since the ranges are what's being compared.
public sealed class MeterComparisonTemplate : ProgrammeTemplate
{
    public const string SourceRole = "source";
    public const string ReferenceRole = "reference";
    public const string ReferenceChannel = "ref";

    // Meters under test: role and channel keys, the first one required.
    internal static readonly (string Role, string Channel)[] Tested = [("test1", "t1"), ("test2", "t2"), ("test3", "t3")];

    private const string Quick = "quick";
    private const string Standard = "standard";
    private const string Long = "long";
    private const string Auto = ArgumentValues.Auto;
    private const string Published = "published";
    private const string Custom = "custom";

    private const MultimeterFunction Volts = MultimeterFunction.DcVoltage;

    public MeterComparisonTemplate()
    {
        PhaseTypes = [new ZeroPhase(), new PointsPhase(), new LinearityPhase(), new StabilityPhase()];
    }

    public override string Key => "meter-comparison";
    public override string DisplayName => "Meter comparison";

    public override string Description =>
        "Compares multimeters' DC volts with a reference meter: all read the same voltage together, and each one's "
        + "difference from the reference is tabled point by point - offset, scale, range to range, and linearity within "
        + "a range. The source's accuracy cancels, so any voltage source will do.";

    // ------------------------------------------------------------------ settings

    public override IReadOnlyList<ParameterDefinition> Settings { get; } =
    [
        new ParameterDefinition
        {
            Key = "length", Label = "Run length", Kind = ParameterKind.Choice, Default = Standard, AskAtStart = true,
            Choices = _ =>
            [
                new(Quick, "Quick: 5 s settle, 5 readings, short integration (e.g. NPLC 1)"),
                new(Standard, "Standard: 15 s settle, 15 readings, long integration (e.g. NPLC 10)"),
                new(Long, "Long: 60 s settle, 40 readings, quietest the meters can do, stability"),
            ],
            Help = "Sets each phase's settling time and readings (those on auto), how quietly the meters read, and which phases run.",
        },
        Number("maxVolts", "Highest voltage", "V", "100", min: 0.001, max: 1100,
            help: "Points above this are skipped, as are any beyond what the source can set or a meter can read. "
                + "Above 30 V the terminals are hazardous while the test runs."),
        new ParameterDefinition
        {
            Key = "refSpec", Label = "Reference uncertainty", Kind = ParameterKind.Choice, Default = Published,
            Choices = _ =>
            [
                new(Published, "Its published spec"),
                new(Custom, "My own figure (e.g. from its calibration certificate)"),
            ],
            Help = "How well the reference's readings are known. With the tested meter's spec, it sets the scale the "
                + "differences are coloured on.",
        },
        new ParameterDefinition
        {
            Key = "refPpm", Label = "Reference, ppm of reading", Kind = ParameterKind.Number, Unit = "ppm", Default = "10", Min = 0,
            AppliesWhen = v => v["refSpec"] == Custom,
            Help = "Used in place of its published spec's ppm-of-reading term (the ppm-of-range term still applies): "
                + "e.g. its as-left error on the certificate plus an allowance for drift since.",
        },
    ];

    // ------------------------------------------------------------------ roles and channels

    public override IReadOnlyList<RoleDefinition> Roles { get; } =
    [
        new RoleDefinition
        {
            Key = SourceRole, Label = "Voltage source", Capability = typeof(IVoltageSource),
            Help = "Anything that can be set to a DC voltage. The meters read it together, so its accuracy cancels; "
                + "only how steady it is matters.",
        },
        new RoleDefinition
        {
            Key = ReferenceRole, Label = "Reference meter", Capability = typeof(IMultimeter),
            Help = "The meter the others are compared with: the best calibrated one. Its range and integration are set by the programme.",
        },
        new RoleDefinition
        {
            Key = Tested[0].Role, Label = "Meter under test", Capability = typeof(IMultimeter),
            Help = "Compared with the reference. Its range and integration are set by the programme.",
        },
        new RoleDefinition
        {
            Key = Tested[1].Role, Label = "Second meter under test (optional)", Capability = typeof(IMultimeter), Optional = true,
            Help = "Compared with the reference at the same time.",
        },
        new RoleDefinition
        {
            Key = Tested[2].Role, Label = "Third meter under test (optional)", Capability = typeof(IMultimeter), Optional = true,
            Help = "Compared with the reference at the same time.",
        },
    ];

    public override IReadOnlyList<ChannelDefinition> Channels { get; } =
    [
        new ChannelDefinition
        {
            Key = ReferenceChannel, Label = "Reference meter", Unit = "V", InstrumentLabel = "{0} (reference)",
            FollowsRole = ReferenceRole, FollowsMeasurement = "reading",
        },
        new ChannelDefinition { Key = Tested[0].Channel, Label = "Meter under test", Unit = "V", InstrumentLabel = "{0}", FollowsRole = Tested[0].Role, FollowsMeasurement = "reading" },
        new ChannelDefinition { Key = Tested[1].Channel, Label = "Second meter under test", Unit = "V", InstrumentLabel = "{0}", FollowsRole = Tested[1].Role, FollowsMeasurement = "reading" },
        new ChannelDefinition { Key = Tested[2].Channel, Label = "Third meter under test", Unit = "V", InstrumentLabel = "{0}", FollowsRole = Tested[2].Role, FollowsMeasurement = "reading" },
    ];

    public override IReadOnlyList<PhaseType> PhaseTypes { get; }

    // ------------------------------------------------------------------ default programme

    // A new programme's reference: the 2700 first, as this bench's most recently calibrated
    // meter, then by precision. The meter under test: the most precise of the rest.
    private static readonly string[] ReferencePreference = ["keithley-2700", "keithley-2002", "keithley-2001", "agilent-34401a"];
    private static readonly string[] TestPreference = ["keithley-2002", "keithley-2001", "keithley-2700", "agilent-34401a"];

    private static int Rank(string[] preference, InstrumentRef i) =>
        Array.IndexOf(preference, i.DefinitionKey) is var n and >= 0 ? n : preference.Length;

    public override ProgrammeDefinition CreateDefault(IReadOnlyList<InstrumentRef> available)
    {
        // A calibrator if there is one: the quietest source.
        var source = available.Where(i => Roles[0].Accepts(i.Definition))
            .OrderBy(i => typeof(Edc522).IsAssignableFrom(i.Definition!.DriverType) ? 0 : 1)
            .FirstOrDefault();
        var meters = available.Where(i => Roles[1].Accepts(i.Definition)).ToList();
        var reference = meters.OrderBy(m => Rank(ReferencePreference, m)).FirstOrDefault();
        var test = meters.Where(m => m != reference).OrderBy(m => Rank(TestPreference, m)).FirstOrDefault();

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
        definition.Roles[ReferenceRole] = reference;
        definition.Roles[Tested[0].Role] = test;

        void Add(string typeKey, string? name = null, params (string Key, string Value)[] settings)
        {
            var type = FindPhaseType(typeKey)!;
            var phase = new PhaseDefinition { TypeKey = type.Key, Name = name ?? type.DisplayName };
            foreach (var s in type.Settings)
                phase.Settings[s.Key] = s.Default;
            foreach (var (k, v) in settings)
                phase.Settings[k] = v;
            phase.Channels.Add(new ChannelBinding { Key = ReferenceChannel, Instrument = reference, MeasurementKey = "reading" });
            phase.Channels.Add(new ChannelBinding { Key = Tested[0].Channel, Instrument = test, MeasurementKey = "reading" });
            definition.Phases.Add(phase);
        }
        Add("zero");
        Add("points");
        Add("linearity", "Linearity 1 V", ("span", "1"));
        Add("linearity", "Linearity 10 V", ("span", "10"));
        Add("stability");
        return definition;
    }

    public override async Task SafeStateAsync(Func<string, IInstrumentDriver?> role)
    {
        if (role(SourceRole) is IVoltageSource source)
            await source.SourceOffAsync();
        foreach (var key in Tested.Select(t => t.Role).Prepend(ReferenceRole))
            if (role(key) is IMultimeter meter)
                await meter.SetAutoRangeAsync(Volts);
    }

    // ------------------------------------------------------------------ length profiles

    private static int LengthRank(string length) => length switch { Quick => 0, Standard => 1, _ => 2 };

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

    // ------------------------------------------------------------------ formatting

    private static ParameterDefinition Number(string key, string label, string unit, string @default,
        double? min = null, double? max = null, string? help = null) =>
        new() { Key = key, Label = label, Kind = ParameterKind.Number, Unit = unit, Default = @default, Min = min, Max = max, Help = help };

    private static string N(double v, string format = "0.###") => v.ToString(format, CultureInfo.InvariantCulture);

    private static string Signed(double v, string format) => (v >= 0 ? "+" : "") + N(v, format);

    internal static string Ppm(double ppm) => Signed(ppm, "0.0") + " ppm";

    internal static string Micro(double volts) => Signed(volts * 1e6, "0.00") + " µV";

    internal static string Format(double volts) => volts == 0 ? "0 V" : Math.Abs(volts) < 1
        ? N(volts * 1e3, "0.####") + " mV"
        : N(volts, "0.######") + " V";

    // "0.1, 1.9, 10, 100 mV" -> volts. Null if it isn't such a list; empty for none.
    internal static IReadOnlyList<double>? ParsePoints(string text)
    {
        var points = new List<double>();
        foreach (var part in text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var s = part.Replace(" ", "");
            var scale = 1.0;
            if (s.EndsWith("mV", StringComparison.OrdinalIgnoreCase))
            {
                scale = 1e-3;
                s = s[..^2];
            }
            else if (s.EndsWith("V", StringComparison.OrdinalIgnoreCase))
                s = s[..^1];
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
                return null;
            points.Add(v * scale);
        }
        return points;
    }

    // Table cells: a number shown as text (the number kept for exports), optionally graded.
    private static ResultCell Cell(string text, double number, ResultGrade grade = ResultGrade.None, double? bar = null) =>
        new(text, number, grade, bar);

    // How a difference compares with what it's judged on (1 = at it).
    private static ResultGrade AgreementGrade(double ratio) => ratio switch
    {
        <= 1.0 / 3 => ResultGrade.Good,
        <= 2.0 / 3 => ResultGrade.Fair,
        <= 1 => ResultGrade.Poor,
        _ => ResultGrade.Bad,
    };

    private static ResultCell AgreementCell(double ratio) =>
        Cell(N(ratio * 100, "0") + " %", ratio * 100, AgreementGrade(ratio), ratio);

    private const string AgreementNote =
        "The bar is the difference as a share of both meters' specs added together (plus noise): green under a third, "
        + "amber near it, red past it - at least one of the two is then outside its spec.";

    // ------------------------------------------------------------------ the bench (per phase)

    internal sealed class Meter(IMultimeter driver, string name, string channel, MeasurementCare care)
    {
        public IMultimeter Driver { get; } = driver;
        public string Name { get; } = name;
        public string Channel { get; } = channel;

        public IReadOnlyList<MeterRange> Ranges => Driver.Ranges(Volts);

        // The smallest range that holds this voltage.
        public double RangeFor(double volts) => Driver.RangeFor(Volts, volts);

        // The largest voltage it reads, with a little margin under its over-range limit.
        public double Top => Ranges[^1].FullScale * (Driver.OverRange - 0.01);

        public string Label(double fullScale) => Driver.RangeLabel(Volts, fullScale);

        public double Resolution(double fullScale) => Driver.Resolution(Volts, fullScale, care);

        public MeterAccuracy Spec(double fullScale) => Driver.DcVoltsAccuracy(fullScale);
    }

    // Mean, standard deviation and count of a set of readings (V).
    internal sealed record Stat(double Mean, double Sd, int Count)
    {
        public double Se => Count > 1 ? Sd / Math.Sqrt(Count) : 0;

        public static Stat Of(IReadOnlyList<double> v)
        {
            var mean = v.Average();
            var sd = v.Count < 2 ? 0 : Math.Sqrt(v.Sum(x => (x - mean) * (x - mean)) / (v.Count - 1));
            return new Stat(mean, sd, v.Count);
        }
    }

    // One point: what the source was set to, the range each meter read on, the reference's
    // readings, and each tested meter's difference from it (taken sample by sample).
    internal sealed record Point(double Set, IReadOnlyDictionary<Meter, double> Range, Stat Reference,
        IReadOnlyDictionary<Meter, Stat> Difference);

    // A tested meter's difference from the reference at a point, against both meters' specs
    // added together plus the noise (V). Ratio 1 = at that limit.
    internal sealed record Agreement(double Delta, double Level, double Limit, double Se)
    {
        public double Ratio => Limit > 0 ? Math.Abs(Delta) / Limit : double.PositiveInfinity;

        // Relative to the reading: + where the tested meter reads larger in magnitude.
        public double Ppm => Delta / Level * 1e6;

        public double SePpm => Se / Math.Abs(Level) * 1e6;
    }

    internal sealed class Rig
    {
        private readonly IPhaseContext _ctx;
        private readonly Dictionary<Meter, double> _meterRange = new();
        private readonly double? _referencePpm;

        public Rig(IPhaseContext ctx)
        {
            _ctx = ctx;
            Source = ctx.Role<IVoltageSource>(SourceRole);
            Length = ctx.ProgrammeSettings["length"];
            Care = Length switch { Quick => MeasurementCare.Quick, Standard => MeasurementCare.Standard, _ => MeasurementCare.Best };
            Settle = TimeSpan.FromSeconds(ctx.Settings.Number("settle"));
            Readings = Math.Max(1, ctx.Settings.Integer("readings"));
            _referencePpm = ctx.ProgrammeSettings["refSpec"] == Custom ? ctx.ProgrammeSettings.Number("refPpm") : null;

            var drivers = new List<(IMultimeter Driver, string Channel)> { (ctx.Role<IMultimeter>(ReferenceRole), ReferenceChannel) };
            drivers.Add((ctx.Role<IMultimeter>(Tested[0].Role), Tested[0].Channel));
            foreach (var (role, channel) in Tested.Skip(1))
                if (ctx.OptionalRole<IMultimeter>(role) is { } m)
                    drivers.Add((m, channel));
            var names = MeterNames(drivers.Select(d => d.Driver).ToArray());
            var meters = drivers.Select((d, i) => new Meter(d.Driver, names[i], d.Channel, Care)).ToList();
            Reference = meters[0];
            Tests = meters.Skip(1).ToList();

            Limit = new[] { ctx.ProgrammeSettings.Number("maxVolts"), Source.MaxSourceVolts }
                .Concat(meters.Select(m => m.Top)).Min();
        }

        public IVoltageSource Source { get; }
        public Meter Reference { get; }
        public IReadOnlyList<Meter> Tests { get; }
        public IEnumerable<Meter> Meters => Tests.Prepend(Reference);
        public string Length { get; }
        public MeasurementCare Care { get; }
        public TimeSpan Settle { get; }
        public int Readings { get; }

        // The largest magnitude the source can set, every meter can read, and the user allows.
        public double Limit { get; }

        // Each meter by its name, or else by its model ("2002"), with its address where two are the same model.
        private static string[] MeterNames(IMultimeter[] meters)
        {
            var models = meters.Select(m => InstrumentRegistry.FindByDriver(m)?.Model ?? "meter").ToArray();
            var names = meters.Select(m => NetGpib.Core.Discovery.InstrumentBook.Current?.NameAt(m.Address)).ToArray();
            // Its name, where the meters have names (and they're all different).
            if (names.All(n => n is not null) && names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length)
                return names!;
            return models.Select((model, i) => models.Count(m => m == model) > 1 ? $"{model} @{meters[i].Address}" : model).ToArray();
        }

        public bool CanSource(double volts) => Math.Abs(volts) <= Limit + 1e-9 && (volts >= 0 || Source.CanSourceNegative);

        // How well the reference reads this voltage on this range (V).
        public double ReferenceUncertainty(double fullScale, double volts)
        {
            var spec = Reference.Spec(fullScale);
            if (_referencePpm is { } ppm)
                spec = spec with { PpmOfReading = ppm };
            return spec.Tolerance(volts, fullScale);
        }

        // How far rounding to the display can move a mean: half the larger step either meter shows
        // on these ranges (V). Averaging noisy readings only makes it less.
        public double Rounding(Point p, Meter test) =>
            Math.Max(test.Resolution(p.Range[test]), Reference.Resolution(p.Range[Reference])) / 2;

        public async Task PrepareAsync()
        {
            var source = InstrumentRegistry.FindByDriver(Source)?.Model ?? "source";
            _ctx.Log($"Source: {source}, up to {Format(Source.MaxSourceVolts)}{(Source.CanSourceNegative ? ", either polarity" : ", positive only")}; "
                + $"points up to {Format(Limit)}.");
            foreach (var m in Meters)
            {
                var done = await m.Driver.PrepareForPrecisionAsync(Volts, Care);
                var role = m != Reference
                    ? $"compared with {Reference.Name}, on its {m.Spec(m.Ranges[0].FullScale).Period} spec"
                    : _referencePpm is { } ppm
                        ? $"reference, taken as ±{N(ppm)} ppm of reading + its spec's ppm of range"
                        : $"reference, taken as its {m.Spec(m.Ranges[0].FullScale).Period} spec";
                _ctx.Log($"{m.Name}: DC volts, {done}; {role}.");
            }
        }

        public async Task SetRangesAsync(IReadOnlyDictionary<Meter, double> ranges)
        {
            foreach (var (meter, fullScale) in ranges)
            {
                if (_meterRange.TryGetValue(meter, out var current) && current == fullScale)
                    continue;
                await meter.Driver.SetRangeAsync(Volts, fullScale);
                _meterRange[meter] = fullScale;
            }
        }

        // Sets the source and each meter's range (by default the one that holds the voltage),
        // settles, and reads: the reference's readings, and each tested meter's minus the
        // reference's in the same sample.
        public async Task<Point> MeasureAsync(double volts, string label, double? progress, Func<Meter, double>? range = null)
        {
            if (Math.Abs(volts) >= 30)
                _ctx.Log($"Warning: {Format(volts)} on the output - hazardous voltage on the terminals.");
            await Source.SourceVoltsAsync(volts);
            var ranges = Meters.ToDictionary(m => m, m => range?.Invoke(m) ?? m.RangeFor(volts));
            await SetRangesAsync(ranges);

            _ctx.SetStatus($"{label}: settling {Settle.TotalSeconds:0} s", progress);
            if (Settle > TimeSpan.Zero)
                await Task.Delay(Settle, _ctx.Cancellation);

            var reference = new List<double>();
            var differences = Tests.ToDictionary(m => m, _ => new List<double>());
            for (var i = 0; i < Readings; i++)
            {
                _ctx.SetStatus($"{label}: reading {i + 1} of {Readings}", progress);
                var sample = await _ctx.NextSampleAsync();
                if (sample[ReferenceChannel] is not { } r)
                    continue;
                reference.Add(r);
                foreach (var m in Tests)
                    if (sample[m.Channel] is { } t)
                        differences[m].Add(t - r);
            }
            if (reference.Count == 0)
                throw new ProgrammeAbortException($"{label}: no usable readings from {Reference.Name} (overloaded?).");
            if (differences.FirstOrDefault(kv => kv.Value.Count == 0).Key is { } silent)
                throw new ProgrammeAbortException($"{label}: no usable readings from {silent.Name} (overloaded?).");
            return new Point(volts, ranges, Stat.Of(reference), differences.ToDictionary(kv => kv.Key, kv => Stat.Of(kv.Value)));
        }

        // A tested meter's difference at a point, against both specs added together and the noise.
        public Agreement Agree(Point p, Meter test)
        {
            var d = p.Difference[test];
            var level = p.Reference.Mean;
            var limit = test.Spec(p.Range[test]).Tolerance(level, p.Range[test])
                + ReferenceUncertainty(p.Range[Reference], level)
                + 2 * d.Se + Rounding(p, test);
            return new Agreement(d.Mean, level, limit, d.Se);
        }

        public void Table(ResultTable table) => _ctx.SetTable(table);

        public void Log(string message) => _ctx.Log(message);
    }

    // ------------------------------------------------------------------ phases

    private abstract class ComparisonPhase : PhaseType
    {
        public override IReadOnlyList<string> ChannelKeys => [ReferenceChannel, Tested[0].Channel];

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
            if (runsIn != "all" && LengthRank(context.ProgrammeSettings["length"]) < LengthRank(runsIn))
                return $"Not run: only in {(runsIn == Long ? "Long runs" : "Standard and Long runs")}.";

            var rig = new Rig(context);
            await rig.PrepareAsync();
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
                return $"~{points} points × {N(readings)} readings, ~{Math.Max(1, Math.Round(minutes))} min";
            }
            catch (FormatException)
            {
                return "";
            }
        }

        protected static string Title(Rig rig, Meter test, string what) => $"{test.Name} against {rig.Reference.Name}: {what}";
    }

    // ---- Zero: the source at 0 V, the tested meters through their ranges.

    private sealed class ZeroPhase : ComparisonPhase
    {
        public override string Key => "zero";
        public override string DisplayName => "Zero";
        public override string Description =>
            "The source at 0 V, the reference on its lowest range and each tested meter stepped through its ranges: each "
            + "range's offset from the reference. The source's own zero error cancels.";

        protected override int EstimatePoints(ArgumentValues s) => 5;

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            // The ranges that any point up to the limit would use.
            List<double> Used(Meter m) =>
                m.Ranges.Select(r => r.FullScale).Where(fs => fs <= m.RangeFor(rig.Limit)).ToList();
            var used = rig.Tests.ToDictionary(m => m, Used);
            var steps = used.Values.Max(u => u.Count);
            var lowest = rig.Reference.Ranges[0].FullScale;
            var rows = rig.Tests.ToDictionary(m => m, _ => new List<IReadOnlyList<ResultCell>>());
            var worst = rig.Tests.ToDictionary(m => m, _ => (Ratio: 0.0, Offset: 0.0, Range: ""));
            for (var k = 0; k < steps; k++)
            {
                double Range(Meter m) => m == rig.Reference ? lowest : used[m][Math.Min(k, used[m].Count - 1)];
                var label = string.Join(", ", rig.Tests.Where(m => k < used[m].Count).Select(m => $"{m.Name} {m.Label(Range(m))}"));
                var p = await rig.MeasureAsync(0, $"0 V: {label}", (double)k / steps, Range);
                foreach (var m in rig.Tests.Where(m => k < used[m].Count))
                {
                    var a = rig.Agree(p, m);
                    var range = m.Label(p.Range[m]);
                    rows[m].Add(
                    [
                        range,
                        rig.Reference.Label(p.Range[rig.Reference]),
                        Cell(Signed(a.Delta * 1e6, "0.00"), a.Delta * 1e6, AgreementGrade(a.Ratio)),
                        Cell("±" + N(a.Se * 1e6, "0.00"), a.Se * 1e6),
                        AgreementCell(a.Ratio),
                    ]);
                    if (a.Ratio >= worst[m].Ratio)
                        worst[m] = (a.Ratio, a.Delta, range);
                    rig.Table(new ResultTable($"zero-{m.Channel}", Title(rig, m, "zero"),
                    [
                        new("Range"), new("Reference range"), new("Offset difference", "µV"), new("Noise", "µV"),
                        new("Of combined spec"),
                    ], rows[m],
                    "Offset difference: the tested meter's reading minus the reference's with the source at 0 V. "
                    + "Combined spec here is both meters' offset (ppm-of-range) terms. " + AgreementNote));
                }
            }
            return string.Join("; ", rig.Tests.Select(m =>
                $"{m.Name}: largest offset difference {Micro(worst[m].Offset)} on {worst[m].Range} "
                + $"({N(worst[m].Ratio * 100, "0")} % of combined spec)"));
        }
    }

    // ---- Points: the main comparison, across every range.

    private sealed class PointsPhase : ComparisonPhase
    {
        private const string Both = "both";
        private const string Listed = "listed";

        public override string Key => "points";
        public override string DisplayName => "Points";
        public override string Description =>
            "Each point read by every meter on the range that holds it. By default the full scale of every range of every "
            + "meter, each at + and −: the ± pair splits the difference into an offset and an offset-free scale difference, "
            + "so a scale difference that's the same everywhere stands out from one that changes from range to range.";

        protected override IReadOnlyList<ParameterDefinition> OwnSettings =>
        [
            new ParameterDefinition
            {
                Key = "points", Label = "Points", Kind = ParameterKind.Text, Default = "",
                Help = "Voltages to check, separated by commas, e.g. 0.1, 1.9, 10, 190 mV. Leave empty for the full scale of every "
                    + "range of every meter, up to the highest voltage.",
                Check = v => ParsePoints(v) is null ? "not a list of voltages (e.g. 0.1, 1.9, 10, 190 mV)." : null,
            },
            new ParameterDefinition
            {
                Key = "polarity", Label = "Polarity", Kind = ParameterKind.Choice, Default = Both,
                Choices = _ =>
                [
                    new(Both, "+ and − of each point"),
                    new(Listed, "As listed (the automatic points: positive only)"),
                ],
                Help = "+ and − of each point separates the offset from the scale difference. A source that can't go "
                    + "negative only does +.",
            },
        ];

        protected override int EstimatePoints(ArgumentValues s)
        {
            var count = ParsePoints(s["points"]) is { Count: > 0 } listed ? listed.Count : 8;
            return s["polarity"] == Both ? 2 * count : count;
        }

        // Each range's full scale for every meter (90 % for one that can't read past it), up to
        // the limit; points within 2 % of each other are one.
        private static List<double> AutoPoints(Rig rig)
        {
            var all = rig.Meters
                .SelectMany(m => m.Ranges.Select(r => m.Driver.OverRange >= 1.05 ? r.FullScale : 0.9 * r.FullScale))
                .Where(v => v <= rig.Limit + 1e-9)
                .Order()
                .ToList();
            var points = new List<double>();
            foreach (var v in all)
                if (points.Count == 0 || v > points[^1] * 1.02)
                    points.Add(v);
            return points;
        }

        // The results for one tested meter, row by row, to judge the shape at the end.
        private sealed class Track
        {
            public List<IReadOnlyList<ResultCell>> Rows { get; } = [];
            public List<(double Level, double Scale, double ScaleSe, double Offset)> Pairs { get; } = [];
            public List<(double Level, double Delta)> Singles { get; } = [];
            public double WorstRatio { get; set; }
            public string WorstAt { get; set; } = "";
        }

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            var listed = ParsePoints(ctx.Settings["points"]) ?? [];
            var points = listed.Count > 0 ? listed.ToList() : AutoPoints(rig);
            var both = ctx.Settings["polarity"] == Both;
            if (both && !rig.Source.CanSourceNegative)
            {
                rig.Log("The source can't go negative: positive points only.");
                both = false;
            }

            var skipped = points.Where(v => !rig.CanSource(v) || (both && !rig.CanSource(-v))).ToList();
            if (skipped.Count > 0)
                rig.Log($"Skipped (beyond the highest voltage, the source or a meter): {string.Join(", ", skipped.Select(Format))}.");
            points = points.Except(skipped).ToList();
            if (points.Count == 0)
                return "Not run: no point within the highest voltage, the source and the meters.";

            var tracks = rig.Tests.ToDictionary(m => m, _ => new Track());
            var total = both ? 2 * points.Count : points.Count;
            var done = 0;
            foreach (var v in points)
            {
                // Each meter on the range that holds the magnitude, for both polarities.
                var magnitude = Math.Abs(v);
                Func<Meter, double> range = m => m.RangeFor(magnitude);
                var plus = await rig.MeasureAsync(v, Format(v), (double)done++ / total, range);
                var minus = both ? await rig.MeasureAsync(-v, Format(-v), (double)done++ / total, range) : null;

                foreach (var m in rig.Tests)
                {
                    var t = tracks[m];
                    var ap = rig.Agree(plus, m);
                    var ranges = $"{m.Label(plus.Range[m])} / {rig.Reference.Label(plus.Range[rig.Reference])}";
                    if (minus is null)
                    {
                        t.Singles.Add((ap.Level, ap.Delta));
                        t.Rows.Add(
                        [
                            Format(v), ranges,
                            Cell(Signed(ap.Ppm, "0.0"), ap.Ppm, AgreementGrade(ap.Ratio)),
                            Cell(Signed(ap.Delta * 1e6, "0.00"), ap.Delta * 1e6),
                            Cell("±" + N(ap.SePpm, "0.0"), ap.SePpm),
                            AgreementCell(ap.Ratio),
                        ]);
                        Worst(t, ap.Ratio, Format(v));
                    }
                    else
                    {
                        var am = rig.Agree(minus, m);
                        // (Δ₊ − Δ₋)/2: the difference with offsets and thermal EMFs gone, as a
                        // scale; (Δ₊ + Δ₋)/2: the difference in offset.
                        var level = (plus.Reference.Mean - minus.Reference.Mean) / 2;
                        var scale = (ap.Delta - am.Delta) / 2 / level * 1e6;
                        var scaleSe = Math.Sqrt(ap.Se * ap.Se + am.Se * am.Se) / 2 / level * 1e6;
                        var offset = (ap.Delta + am.Delta) / 2;
                        t.Pairs.Add((level, scale, scaleSe, offset));
                        var ratio = Math.Max(ap.Ratio, am.Ratio);
                        t.Rows.Add(
                        [
                            "±" + Format(magnitude), ranges,
                            Cell(Signed(ap.Ppm, "0.0"), ap.Ppm, AgreementGrade(ap.Ratio)),
                            Cell(Signed(am.Ppm, "0.0"), am.Ppm, AgreementGrade(am.Ratio)),
                            Cell(Signed(scale, "0.0"), scale),
                            Cell(Signed(offset * 1e6, "0.00"), offset * 1e6),
                            Cell("±" + N(Math.Max(ap.SePpm, am.SePpm), "0.0"), Math.Max(ap.SePpm, am.SePpm)),
                            AgreementCell(ratio),
                        ]);
                        Worst(t, ratio, "±" + Format(magnitude));
                    }
                    rig.Table(new ResultTable($"points-{m.Channel}", Title(rig, m, "points"), Columns(both), t.Rows,
                        Shape(t, both) + " " + Legend(both)));
                }
            }
            return string.Join("; ", rig.Tests.Select(m => $"{m.Name}: {Shape(tracks[m], both, brief: true)}"));
        }

        private static void Worst(Track t, double ratio, string at)
        {
            if (ratio < t.WorstRatio)
                return;
            t.WorstRatio = ratio;
            t.WorstAt = at;
        }

        private static IReadOnlyList<ResultColumn> Columns(bool both) => both
            ?
            [
                new("Point"), new("Ranges (test / ref)"), new("Δ at +", "ppm"), new("Δ at −", "ppm"),
                new("Scale, offset-free", "ppm"), new("Offset", "µV"), new("Noise", "ppm"), new("Of combined spec"),
            ]
            : [new("Point"), new("Ranges (test / ref)"), new("Δ", "ppm"), new("Δ", "µV"), new("Noise", "ppm"), new("Of combined spec")];

        private static string Legend(bool both) =>
            "Δ: the tested meter's reading minus the reference's, relative to the reading (+ where it reads larger in magnitude)."
            + (both ? " Scale: the ± pair's difference with both meters' offsets and thermal EMFs cancelled; offset: what's left (+ where it reads more positive)." : "")
            + " " + AgreementNote;

        // What the differences add up to: one scale difference everywhere, or one that changes
        // from range to range (± points); or a line through them (+ only).
        private static string Shape(Track t, bool both, bool brief = false)
        {
            var worst = $"worst {N(t.WorstRatio * 100, "0")} % of combined spec at {t.WorstAt}";
            if (both && t.Pairs.Count > 0)
            {
                var scales = t.Pairs.Select(p => p.Scale).ToList();
                var mean = scales.Average();
                var spread = scales.Max() - scales.Min();
                // The same everywhere if the spread is within what noise and ~1 ppm of
                // range-to-range calibration would give.
                var same = spread <= Math.Max(1, 4 * t.Pairs.Max(p => p.ScaleSe));
                var offset = t.Pairs.Average(p => p.Offset);
                if (brief)
                    return same
                        ? $"scale {Ppm(mean)} on every range, offset {Micro(offset)}; {worst}"
                        : $"scale {Ppm(scales.Min())} to {Ppm(scales.Max())} by range, offset {Micro(offset)}; {worst}";
                return same
                    ? $"The offset-free difference is the same at every point ({Ppm(mean)}, spread {N(spread, "0.0")} ppm): a plain "
                      + $"scale difference that holds on every range, plus an offset of about {Micro(offset)}."
                    : $"The offset-free difference changes from point to point ({Ppm(scales.Min())} to {Ppm(scales.Max())}): the "
                      + "meters' ranges are scaled differently - compare the rows. Linearity shows the shape within one range.";
            }
            if (t.Singles.Count >= 2)
            {
                var (a, b) = Fit(t.Singles.Select(s => s.Level).ToList(), t.Singles.Select(s => s.Delta).ToList());
                return brief
                    ? $"roughly {Micro(a)} + {Ppm(b * 1e6)} × V; {worst}"
                    : $"Across the points the difference is roughly {Micro(a)} + {Ppm(b * 1e6)} × V - only roughly, as the ranges "
                      + "change between points; ± points (a source that goes negative) or Linearity separate them properly.";
            }
            return worst;
        }
    }

    // Least squares y = a + b x.
    private static (double A, double B) Fit(IReadOnlyList<double> x, IReadOnlyList<double> y)
    {
        var mx = x.Average();
        var my = y.Average();
        var den = x.Sum(v => (v - mx) * (v - mx));
        var b = den == 0 ? 0 : x.Zip(y).Sum(q => (q.First - mx) * (q.Second - my)) / den;
        return (my - b * mx, b);
    }

    // ---- Linearity: steps across one range, the meters' ranges fixed.

    private sealed class LinearityPhase : ComparisonPhase
    {
        // How far from a straight line counts as a bend: a few ppm of the span is about what a
        // good 6½-digit meter's own nonlinearity is.
        private const double AllowancePpmOfSpan = 2;

        public override string Key => "linearity";
        public override string DisplayName => "Linearity";
        public override string Description =>
            "Steps the source across one span (−full scale to +full scale, or 0 to full scale) with every meter held on one "
            + "range. A straight line through the differences gives the offset and scale difference on those ranges; how far "
            + "the points stray from it shows whether the difference bends with voltage - one of the meters isn't linear.";

        protected override IReadOnlyList<ParameterDefinition> OwnSettings =>
        [
            Number("span", "Full scale", "V", "10", min: 0.001, max: 1100,
                help: "The largest voltage of the sweep; every meter stays on the range that holds it."),
            Number("steps", "Steps each way", "", "5", min: 2, max: 50,
                help: "Points from 0 to full scale (and as many to −full scale, if the source can go negative)."),
        ];

        protected override int EstimatePoints(ArgumentValues s) => 2 * (int)s.Number("steps") + 1;

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            var span = ctx.Settings.Number("span");
            var steps = ctx.Settings.Integer("steps");
            if (!rig.CanSource(span))
                return $"Not run: {Format(span)} is beyond the highest voltage, the source or a meter.";
            var from = rig.CanSource(-span) ? -steps : 0;
            var values = Enumerable.Range(from, steps - from + 1).Select(k => span * k / steps).ToList();

            var ranges = rig.Meters.ToDictionary(m => m, m => m.RangeFor(span));
            var points = new List<Point>();
            for (var i = 0; i < values.Count; i++)
                points.Add(await rig.MeasureAsync(values[i], Format(values[i]), (double)i / values.Count, m => ranges[m]));

            var results = new List<string>();
            foreach (var m in rig.Tests)
            {
                var x = points.Select(p => p.Reference.Mean).ToList();
                var y = points.Select(p => p.Difference[m].Mean).ToList();
                var (offset, scale) = Fit(x, y);
                var rows = new List<IReadOnlyList<ResultCell>>();
                var worst = (Ratio: 0.0, Ppm: 0.0, At: 0.0, LimitPpm: 0.0);
                for (var i = 0; i < points.Count; i++)
                {
                    var p = points[i];
                    var d = p.Difference[m];
                    var residual = d.Mean - (offset + scale * x[i]);
                    var residualPpm = residual / span * 1e6;
                    var limit = AllowancePpmOfSpan * 1e-6 * span + 3 * d.Se + rig.Rounding(p, m);
                    var ratio = Math.Abs(residual) / limit;
                    var grade = ratio switch { <= 0.5 => ResultGrade.Good, <= 1 => ResultGrade.Fair, <= 2 => ResultGrade.Poor, _ => ResultGrade.Bad };
                    rows.Add(
                    [
                        Format(p.Set),
                        Cell(N(p.Reference.Mean, "0.000000##"), p.Reference.Mean),
                        Cell(Signed(d.Mean * 1e6, "0.00"), d.Mean * 1e6),
                        Cell(Signed(residual * 1e6, "0.00"), residual * 1e6),
                        Cell(Signed(residualPpm, "0.00"), residualPpm, grade, ratio),
                        Cell("±" + N(d.Se * 1e6, "0.00"), d.Se * 1e6),
                    ]);
                    if (ratio >= worst.Ratio)
                        worst = (ratio, residualPpm, p.Set, limit / span * 1e6);
                }
                var linear = worst.Ratio <= 1;
                var ranges2 = $"{m.Name} on {m.Label(ranges[m])}, {rig.Reference.Name} on {rig.Reference.Label(ranges[rig.Reference])}";
                var line = $"Straight line through the differences ({ranges2}): offset {Micro(offset)}, scale {Ppm(scale * 1e6)}. ";
                var verdict = linear
                    ? $"The points stay within {N(Math.Abs(worst.Ppm), "0.00")} ppm of span of it (the allowance, noise and rounding allow {N(worst.LimitPpm, "0.00")} there): linear - the difference is just that offset and scale."
                    : $"They stray from it by up to {Ppm(worst.Ppm)} of span (at {Format(worst.At)}), past the {N(AllowancePpmOfSpan)} ppm "
                      + "allowance and the noise: the difference bends with voltage, so one of the two meters isn't linear on "
                      + "this range (this can't tell which).";
                rig.Table(new ResultTable($"linearity-{m.Channel}", Title(rig, m, $"linearity over ±{Format(span)}"),
                [
                    new("Set"), new("Reference reads", "V"), new("Δ", "µV"), new("Off the line", "µV"), new("Off the line", "ppm of span"),
                    new("Noise", "µV"),
                ], rows,
                line + verdict + " Bar: the distance from the line against the allowance plus noise."));
                results.Add($"{m.Name}: offset {Micro(offset)}, scale {Ppm(scale * 1e6)}, "
                    + (linear ? $"linear within {N(Math.Abs(worst.Ppm), "0.00")} ppm of span" : $"not linear: {Ppm(worst.Ppm)} of span at {Format(worst.At)}"));
            }
            return string.Join("; ", results);
        }
    }

    // ---- Stability: one voltage held, the differences watched.

    private sealed class StabilityPhase : ComparisonPhase
    {
        public override string Key => "stability";
        public override string DisplayName => "Stability";
        public override string Description =>
            "One voltage held for a long time. Each tested meter's difference from the reference over time shows how steady "
            + "the comparison is: a drift there is one meter's (the source's own drift cancels).";

        protected override string RunsInDefault => Long;

        protected override IReadOnlyList<ParameterDefinition> OwnSettings =>
        [
            Number("volts", "Voltage", "V", "10", min: -1100, max: 1100),
            Number("hours", "Duration", "h", "1", min: 0.01, max: 72),
        ];

        protected override int EstimatePoints(ArgumentValues s) => 1;

        public override string Summarize(ArgumentValues settings)
        {
            try
            {
                return $"{N(settings.Number("hours"))} h at {Format(settings.Number("volts"))}";
            }
            catch (FormatException)
            {
                return "";
            }
        }

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            var volts = ctx.Settings.Number("volts");
            if (!rig.CanSource(volts))
                return $"Not run: {Format(volts)} is beyond the highest voltage, the source or a meter.";
            var duration = TimeSpan.FromHours(ctx.Settings.Number("hours"));

            if (Math.Abs(volts) >= 30)
                rig.Log($"Warning: {Format(volts)} on the output - hazardous voltage on the terminals.");
            await rig.Source.SourceVoltsAsync(volts);
            await rig.SetRangesAsync(rig.Meters.ToDictionary(m => m, m => m.RangeFor(volts)));
            ctx.SetStatus($"{Format(volts)}: settling {rig.Settle.TotalSeconds:0} s", 0);
            await Task.Delay(rig.Settle, ctx.Cancellation);

            var start = ctx.Elapsed;
            var t = new List<double>();
            var reference = new List<double>();
            var differences = rig.Tests.ToDictionary(m => m, _ => new List<double>());
            while (ctx.Elapsed - start < duration)
            {
                var s = await ctx.NextSampleAsync();
                if (s[ReferenceChannel] is { } r && rig.Tests.All(m => s[m.Channel] is not null))
                {
                    t.Add((s.Elapsed - start).TotalHours);
                    reference.Add(r);
                    foreach (var m in rig.Tests)
                        differences[m].Add(s[m.Channel]!.Value - r);
                }
                ctx.SetStatus($"{Format(volts)}: {Fmt.Duration(ctx.Elapsed - start)} of {Fmt.Duration(duration)}",
                    (ctx.Elapsed - start) / duration);
            }
            if (t.Count < 3)
                return "Too few readings to work out a drift.";

            var level = Math.Abs(reference.Average());
            double Ppm1(double volts1) => volts1 / level * 1e6;
            var sourceDrift = Ppm1(Fit(t, reference).B);
            var rows = new List<IReadOnlyList<ResultCell>>
            {
                new ResultCell[]
                {
                    $"Source, as {rig.Reference.Name} reads it", "",
                    Cell(Signed(sourceDrift, "0.00"), sourceDrift),
                    Cell(N(Ppm1(reference.Max() - reference.Min()), "0.0"), Ppm1(reference.Max() - reference.Min())),
                },
            };
            var parts = new List<string>();
            foreach (var m in rig.Tests)
            {
                var d = differences[m];
                var drift = Ppm1(Fit(t, d).B);
                var mean = Ppm1(d.Average());
                rows.Add(
                [
                    $"{m.Name} − {rig.Reference.Name}",
                    Cell(Signed(mean, "0.0"), mean),
                    Cell(Signed(drift, "0.00"), drift),
                    Cell(N(Ppm1(d.Max() - d.Min()), "0.0"), Ppm1(d.Max() - d.Min())),
                ]);
                parts.Add($"{m.Name} {Ppm(drift)}/h against {rig.Reference.Name}");
            }
            rig.Table(new ResultTable("stability", $"Stability at {Format(volts)} over {Fmt.Duration(TimeSpan.FromHours(t[^1]))}",
                [new("Quantity"), new("Mean difference", "ppm"), new("Drift", "ppm/h"), new("Peak-to-peak", "ppm")], rows,
                "The source's own drift cancels from the differences: a drift in a difference is one of those two meters'."));
            return string.Join("; ", parts);
        }
    }
}
