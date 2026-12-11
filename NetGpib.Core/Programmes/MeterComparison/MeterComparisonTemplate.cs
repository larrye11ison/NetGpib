using System.Globalization;
using NetGpib.Core.Instruments;
using NetGpib.Core.Instruments.Catalog;

namespace NetGpib.Core.Programmes.MeterComparison;

// Checks multimeters' DC volts against a reference meter: one source, every meter across it,
// all read together. Each tested meter's reading minus the reference's is worked out sample
// by sample, so the source's own accuracy - and most of its noise and drift - cancels: any
// voltage source will do (a 522, a SourceMeter, even a bench supply), a noisier one just
// needs more readings to average down.
//
// Each difference is judged against the tested meter's published spec on the range it read
// on, allowing for how well the reference itself is known (its spec, or a figure from its
// calibration certificate) and for the noise:
//   ✓ in spec       |Δ| + reference uncertainty + noise ≤ spec
//   ≈ within spec   |Δ| ≤ spec, but the reference isn't good enough to prove it
//   ? unproven      past the spec, but by less than the reference's uncertainty
//   ✗ out of spec   past the spec by more than the reference could be off
// When the reference's spec is wider than the tested meter's (a 2700 against a 2002), ≈ is
// the best that can be shown: the run says so.
//
// The phases set the meters up themselves (DC volts, a fixed range per point, as quiet as the
// run length allows), since the ranges are what's being checked.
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
        PhaseTypes = [new ZeroPhase(), new PointsPhase(), new StabilityPhase()];
    }

    public override string Key => "meter-comparison";
    public override string DisplayName => "Meter comparison";

    public override string Description =>
        "Checks multimeters' DC volts against a reference meter: all read the same voltage together, at points that "
        + "exercise every range, and each is judged against its own spec, allowing for the reference's. The source's "
        + "accuracy cancels, so any voltage source will do.";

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
            Help = "How well the reference's readings are known. Every verdict allows for it.",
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
            Help = "The meter taken as right: the best calibrated one. Its range and integration are set by the programme.",
        },
        new RoleDefinition
        {
            Key = Tested[0].Role, Label = "Meter under test", Capability = typeof(IMultimeter),
            Help = "Judged against its own spec. Its range and integration are set by the programme.",
        },
        new RoleDefinition
        {
            Key = Tested[1].Role, Label = "Second meter under test (optional)", Capability = typeof(IMultimeter), Optional = true,
            Help = "Checked against the reference at the same time.",
        },
        new RoleDefinition
        {
            Key = Tested[2].Role, Label = "Third meter under test (optional)", Capability = typeof(IMultimeter), Optional = true,
            Help = "Checked against the reference at the same time.",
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

        foreach (var type in PhaseTypes)
        {
            var phase = new PhaseDefinition { TypeKey = type.Key, Name = type.DisplayName };
            foreach (var s in type.Settings)
                phase.Settings[s.Key] = s.Default;
            phase.Channels.Add(new ChannelBinding { Key = ReferenceChannel, Instrument = reference, MeasurementKey = "reading" });
            phase.Channels.Add(new ChannelBinding { Key = Tested[0].Channel, Instrument = test, MeasurementKey = "reading" });
            definition.Phases.Add(phase);
        }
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

    // ------------------------------------------------------------------ helpers

    private static ParameterDefinition Number(string key, string label, string unit, string @default,
        double? min = null, double? max = null, string? help = null) =>
        new() { Key = key, Label = label, Kind = ParameterKind.Number, Unit = unit, Default = @default, Min = min, Max = max, Help = help };

    private static string N(double v, string format = "0.###") => v.ToString(format, CultureInfo.InvariantCulture);

    internal static string Ppm(double ppm) => (ppm >= 0 ? "+" : "") + N(ppm, "0.0") + " ppm";

    internal static string Micro(double volts) => (volts >= 0 ? "+" : "") + N(volts * 1e6, "0.00") + " µV";

    internal static string Format(double volts) => Math.Abs(volts) < 1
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

    internal enum Verdict { InSpec, WithinSpec, Unproven, OutOfSpec }

    // A tested meter at one point: its difference from the reference and what it's judged on (V).
    internal sealed record Judgement(double Delta, double Level, double Tolerance, double ReferenceUncertainty, double Noise,
        Verdict Verdict)
    {
        public double FractionOfSpec => Tolerance > 0 ? Math.Abs(Delta) / Tolerance : double.PositiveInfinity;

        // Test uncertainty ratio: how much tighter the reference is than the spec it judges.
        public double Tur => ReferenceUncertainty > 0 ? Tolerance / ReferenceUncertainty : double.PositiveInfinity;

        public string Mark => Verdict switch
        {
            Verdict.InSpec => "✓",
            Verdict.WithinSpec => "≈",
            Verdict.Unproven => "?",
            _ => "✗",
        };

        public string Words => Verdict switch
        {
            Verdict.InSpec => "✓ in spec",
            Verdict.WithinSpec => "≈ within spec, but the reference can't prove it",
            Verdict.Unproven => "? past its spec, but by less than the reference could be off",
            _ => "✗ out of spec",
        };

        // In ppm of the level, or in µV at zero where ppm means nothing.
        public bool AtZero => Math.Abs(Level) < 1e-3;

        public string Amount(double volts) => AtZero ? Micro(volts).TrimStart('+') : N(Math.Abs(volts) / Math.Abs(Level) * 1e6, "0.0") + " ppm";

        public string DeltaText => AtZero ? Micro(Delta) : $"{Ppm(Delta / Level * 1e6)} ({Micro(Delta)})";
    }

    // What each tested meter got through a phase, for its verdict.
    internal sealed class Tally
    {
        private readonly Dictionary<Meter, List<(string Where, Judgement J)>> _seen = new();

        public void Add(Meter m, string where, Judgement j)
        {
            if (!_seen.TryGetValue(m, out var list))
                _seen[m] = list = [];
            list.Add((where, j));
        }

        // Per tested meter, marked with its worst verdict: how many points got each verdict,
        // and its worst point as a fraction of its spec.
        public string Summary()
        {
            if (_seen.Count == 0)
                return "Nothing measured.";
            var parts = _seen.Select(kv =>
            {
                var list = kv.Value;
                string Count(Verdict v) =>
                    list.Where(x => x.J.Verdict == v).Select(x => x.J).FirstOrDefault() is { } j ? $"{list.Count(x => x.J.Verdict == v)} {j.Mark}" : "";
                var counts = string.Join(" ",
                    new[] { Count(Verdict.InSpec), Count(Verdict.WithinSpec), Count(Verdict.Unproven), Count(Verdict.OutOfSpec) }
                        .Where(s => s.Length > 0));
                var mark = list.MaxBy(x => x.J.Verdict).J.Mark;
                var top = list.MaxBy(x => x.J.FractionOfSpec);
                var delta = top.J.AtZero ? Micro(top.J.Delta) : Ppm(top.J.Delta / top.J.Level * 1e6);
                var text = $"{mark} {kv.Key.Name}: {counts}; worst {N(top.J.FractionOfSpec * 100, "0")} % of its spec ({delta} at {top.Where})";
                var weak = list.Count(x => x.J.Tur < 1);
                if (weak > 0)
                    text += $"; the reference's own uncertainty is wider than {kv.Key.Name}'s spec at {weak} of {list.Count} points, "
                        + "so ≈ is the best those can show";
                return text;
            });
            return string.Join(" · ", parts);
        }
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

        // Each meter by its model ("2002"), with its address too where two are the same model.
        private static string[] MeterNames(IMultimeter[] meters)
        {
            var models = meters.Select(m => InstrumentRegistry.FindByDriver(m)?.Model ?? "meter").ToArray();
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

        public async Task PrepareAsync()
        {
            var source = InstrumentRegistry.FindByDriver(Source)?.Model ?? "source";
            _ctx.Log($"Source: {source}, up to {Format(Source.MaxSourceVolts)}{(Source.CanSourceNegative ? ", either polarity" : ", positive only")}; "
                + $"points up to {Format(Limit)}.");
            foreach (var m in Meters)
            {
                var done = await m.Driver.PrepareForPrecisionAsync(Volts, Care);
                var basis = m != Reference
                    ? $"judged on its {m.Spec(m.Ranges[0].FullScale).Period} spec"
                    : _referencePpm is { } ppm
                        ? $"reference, taken as ±{N(ppm)} ppm of reading + its spec's ppm of range"
                        : $"reference, taken as its {m.Spec(m.Ranges[0].FullScale).Period} spec";
                _ctx.Log($"{m.Name}: DC volts, {done}; {basis}.");
            }
        }

        private async Task SetRangesAsync(IReadOnlyDictionary<Meter, double> ranges)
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

        // A tested meter's difference at a point against its spec, allowing for the reference.
        public Judgement Judge(Point p, Meter test)
        {
            var d = p.Difference[test];
            var level = p.Reference.Mean;
            var tol = test.Spec(p.Range[test]).Tolerance(level, p.Range[test]);
            var uRef = ReferenceUncertainty(p.Range[Reference], level);
            var noise = 2 * d.Se + Math.Max(test.Resolution(p.Range[test]), Reference.Resolution(p.Range[Reference]));
            var a = Math.Abs(d.Mean);
            var verdict = a + uRef + noise <= tol ? Verdict.InSpec
                : a <= tol ? Verdict.WithinSpec
                : a <= tol + uRef + noise ? Verdict.Unproven
                : Verdict.OutOfSpec;
            return new Judgement(d.Mean, level, tol, uRef, noise, verdict);
        }

        // Records one tested meter's result at a point.
        public void Report(string where, Point p, Meter test, Tally tally)
        {
            var j = Judge(p, test);
            var range = test.Label(p.Range[test]);
            var refRange = Reference.Label(p.Range[Reference]);
            var tur = j.Tur < 1 ? " - wider than the spec" : "";
            var text = $"{j.DeltaText} · {N(j.FractionOfSpec * 100, "0")} % of its ±{j.Amount(j.Tolerance)} spec on {range} · "
                + $"reference ±{j.Amount(j.ReferenceUncertainty)} on {refRange}{tur} · {j.Words}";
            if (j.AtZero)
                Result($"{where} · {test.Name} {range}", j.Delta, "V", text);
            else
                Result($"{where} · {test.Name} {range}", j.Delta / j.Level * 1e6, "ppm", text);
            tally.Add(test, $"{where} on {range}", j);
        }

        public void Result(string label, double number, string unit, string text) =>
            _ctx.SetSummary(LabelledValue.Of(label, number, unit, text));

        public void Note(string label, string text) => _ctx.SetSummary(label, text);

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
    }

    // ---- Zero: the source at 0 V, the tested meters through their ranges.

    private sealed class ZeroPhase : ComparisonPhase
    {
        public override string Key => "zero";
        public override string DisplayName => "Zero";
        public override string Description =>
            "The source at 0 V, the reference on its lowest range and each tested meter stepped through its ranges: each "
            + "range's offset against the reference, judged on the spec's ppm-of-range terms. The source's own zero error cancels.";

        protected override int EstimatePoints(ArgumentValues s) => 5;

        protected override async Task<string> RunCheckAsync(IPhaseContext ctx, Rig rig)
        {
            // The ranges that any point up to the limit would use.
            List<double> Used(Meter m) =>
                m.Ranges.Select(r => r.FullScale).Where(fs => fs <= m.RangeFor(rig.Limit)).ToList();
            var used = rig.Tests.ToDictionary(m => m, Used);
            var steps = used.Values.Max(u => u.Count);
            var lowest = rig.Reference.Ranges[0].FullScale;
            var tally = new Tally();
            for (var k = 0; k < steps; k++)
            {
                double Range(Meter m) => m == rig.Reference ? lowest : used[m][Math.Min(k, used[m].Count - 1)];
                var label = string.Join(", ", rig.Tests.Where(m => k < used[m].Count).Select(m => $"{m.Name} {m.Label(Range(m))}"));
                var p = await rig.MeasureAsync(0, $"0 V: {label}", (double)k / steps, Range);
                foreach (var m in rig.Tests.Where(m => k < used[m].Count))
                    rig.Report("0 V", p, m, tally);
            }
            var verdict = tally.Summary();
            rig.Note("Zero verdict", verdict);
            return verdict;
        }
    }

    // ---- Points: the main comparison.

    private sealed class PointsPhase : ComparisonPhase
    {
        private const string Both = "both";
        private const string Listed = "listed";

        public override string Key => "points";
        public override string DisplayName => "Points";
        public override string Description =>
            "Each point read by every meter on the range that holds it; each tested meter's difference from the reference "
            + "against its spec. By default, the full scale of every range of every meter (so each range of each is checked "
            + "near its top), each at + and −: the ± pair also gives the difference with offsets and thermal EMFs cancelled.";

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
                Help = "+ and − of each point also gives the offset-free difference. A source that can't go negative only does +.",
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

            var tally = new Tally();
            var total = both ? 2 * points.Count : points.Count;
            var done = 0;
            foreach (var v in points)
            {
                // Each meter on the range that holds the magnitude, for both polarities.
                var magnitude = Math.Abs(v);
                Func<Meter, double> range = m => m.RangeFor(magnitude);
                var plus = await rig.MeasureAsync(v, Format(v), (double)done++ / total, range);
                foreach (var m in rig.Tests)
                    rig.Report(Format(v), plus, m, tally);
                if (!both)
                    continue;

                var minus = await rig.MeasureAsync(-v, Format(-v), (double)done++ / total, range);
                foreach (var m in rig.Tests)
                    rig.Report(Format(-v), minus, m, tally);

                // (Δ₊ − Δ₋)/2: the difference with both meters' offsets and thermal EMFs gone;
                // (Δ₊ + Δ₋)/2: the difference in their offsets.
                var level = (plus.Reference.Mean - minus.Reference.Mean) / 2;
                foreach (var m in rig.Tests)
                {
                    var gain = (plus.Difference[m].Mean - minus.Difference[m].Mean) / 2 / level * 1e6;
                    var offset = (plus.Difference[m].Mean + minus.Difference[m].Mean) / 2;
                    rig.Result($"±{Format(magnitude)} · {m.Name} offset-free", gain, "ppm",
                        $"{Ppm(gain)} with offsets cancelled · offset difference {Micro(offset)}");
                }
            }
            var verdict = tally.Summary();
            rig.Note("Points verdict", verdict);
            return verdict;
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
            foreach (var m in rig.Meters)
                await m.Driver.SetRangeAsync(Volts, m.RangeFor(volts));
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

            double Slope(IReadOnlyList<double> y)
            {
                var mt = t.Average();
                var my = y.Average();
                var den = t.Sum(x => (x - mt) * (x - mt));
                return den == 0 ? 0 : t.Zip(y).Sum(q => (q.First - mt) * (q.Second - my)) / den;
            }
            var level = Math.Abs(reference.Average());
            var sourceDrift = Slope(reference) / level * 1e6;
            rig.Result($"Drift · source + {rig.Reference.Name}", sourceDrift, "ppm/h",
                $"{Ppm(sourceDrift)}/h, peak-to-peak {N((reference.Max() - reference.Min()) / level * 1e6, "0.0")} ppm (the source's and the reference's together)");
            var parts = new List<string>();
            foreach (var m in rig.Tests)
            {
                var d = differences[m];
                var drift = Slope(d) / level * 1e6;
                var scatter = Stat.Of(d).Sd / level * 1e6;
                rig.Result($"Drift · {m.Name} − {rig.Reference.Name}", drift, "ppm/h",
                    $"{Ppm(drift)}/h · scatter ±{N(scatter, "0.0")} ppm (1σ of one reading) · mean {Ppm(d.Average() / level * 1e6)}");
                parts.Add($"{m.Name} {Ppm(drift)}/h against {rig.Reference.Name}, scatter ±{N(scatter, "0.0")} ppm");
            }
            var verdict = string.Join("; ", parts);
            rig.Note("Stability verdict", verdict);
            return verdict;
        }
    }
}
