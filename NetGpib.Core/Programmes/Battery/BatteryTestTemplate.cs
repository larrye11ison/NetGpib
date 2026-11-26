using System.Globalization;
using NetGpib.Core.Instruments;
using NetGpib.Core.Instruments.Catalog;
using UnitsNet;

namespace NetGpib.Core.Programmes.Battery;

// Charge / rest / discharge / storage-charge testing of a battery from one supply that can both
// source and sink current (the 66332A, used the way test-battery-66332A.ps1 did: CC/CV to charge,
// VOLT 0 with a current limit to discharge). Voltage and current are template channels, so
// they can be measured by the supply itself or by any meter (a DMM across a shunt for current).
//
// The chemistry, cell count and capacity at the top drive the phase settings: any setting left
// on "auto" is worked out from them (charge current = charge rate × capacity, cut-off = cells ×
// the chemistry's cut-off, ...), so changing the battery changes the whole programme.
//
// Current sign convention: positive = into the battery (charging). Charge and energy totals
// use the magnitude, so a current channel wired the other way round still adds up correctly.
public sealed class BatteryTestTemplate : ProgrammeTemplate
{
    public const string SourceRole = "source";
    public const string VoltageChannel = "voltage";
    public const string CurrentChannel = "current";

    private const string CcCv = "cccv";
    private const string DeltaV = "deltav";
    private const string FullCharge = "full";
    private const string StorageCharge = "storage";
    private const string Auto = ArgumentValues.Auto;

    public override string Key => "battery-test";
    public override string DisplayName => "Battery test";
    public override string Description =>
        "Charge, rest, discharge and storage-charge a battery, measuring the charge and energy of each phase.";

    // Per-cell values. Rates are multiples of the rated capacity (C).
    private sealed record Chemistry(
        string Key, string Label, string Method,
        double ChargeV, double StorageV, double CutoffV, double MaxV, double MinV,
        double ChargeRate, double EndRate, double DischargeRate,
        double DeltaVmV, double StorageFraction);

    private static readonly IReadOnlyList<Chemistry> Chemistries =
    [
        new("li-ion", "Li-ion / LiPo", CcCv, 4.20, 3.70, 3.00, 4.25, 2.50, 0.5, 0.05, 0.2, 5, 0.5),
        new("lifepo4", "LiFePO4", CcCv, 3.65, 3.30, 2.50, 3.75, 2.00, 0.5, 0.05, 0.2, 5, 0.5),
        new("lto", "LTO (lithium titanate)", CcCv, 2.80, 2.40, 1.80, 2.90, 1.50, 0.5, 0.05, 0.2, 5, 0.5),
        // Nickel cells don't taper usefully under constant voltage: they're charged at constant
        // current until the voltage peaks and starts to fall (-dV). ChargeV is only a ceiling.
        new("nimh", "NiMH", DeltaV, 1.60, 1.60, 1.00, 1.70, 0.80, 0.5, 0.05, 0.2, 5, 0.4),
        new("nicd", "NiCd", DeltaV, 1.60, 1.60, 1.00, 1.70, 0.80, 0.5, 0.05, 0.2, 10, 0.4),
        // Sealed lead-acid / AGM: cyclic charge voltage, float voltage for storage, 20 h discharge.
        new("lead-acid", "Lead-acid (SLA / AGM)", CcCv, 2.40, 2.27, 1.75, 2.50, 1.60, 0.2, 0.03, 0.05, 5, 1),
    ];

    private static Chemistry ChemistryOf(ArgumentValues programme) =>
        Chemistries.FirstOrDefault(c => c.Key == programme["chemistry"]) ?? Chemistries[0];

    private static int Cells(ArgumentValues programme) => Math.Max(1, (int)Math.Round(programme.Number("cells")));

    public override IReadOnlyList<ParameterDefinition> Settings { get; } =
    [
        new ParameterDefinition
        {
            Key = "chemistry", Label = "Chemistry", Kind = ParameterKind.Choice, Default = "li-ion",
            Choices = _ => Chemistries.Select(c => new ParameterChoice(c.Key, c.Label)).ToList(),
            Help = "Sets the voltages, rates and charge method that are on auto.",
        },
        Number("cells", "Cells in series", "", "1", min: 1, max: 24),
        Number("capacity", "Rated capacity", "Ah", "1", min: 0.001,
            help: "Currents on auto are worked out from this, and the discharge is measured against it."),
        Number("chargeRate", "Charge rate", "C", Auto, min: 0.001, help: "Charge current as a multiple of the rated capacity."),
        Number("endRate", "Charge ends at", "C", Auto, min: 0,
            help: "CC/CV charging ends when the current tapers to this.",
            appliesWhen: a => ChemistryOf(a).Method == CcCv),
        Number("dischargeRate", "Discharge rate", "C", Auto, min: 0.001, help: "Discharge current as a multiple of the rated capacity."),
        Number("maxVoltage", "Abort above", "V", Auto, min: 0,
            help: "Safety limit: the programme stops if the battery voltage goes above this."),
        Number("minVoltage", "Abort below", "V", Auto, min: 0,
            help: "Safety limit: the programme stops if the battery voltage drops below this (also catches a battery that isn't connected)."),
        Number("settle", "Settle time", "s", "10", min: 0,
            help: "End-of-phase current checks are ignored for this long after a phase starts."),
    ];

    public override IReadOnlyList<RoleDefinition> Roles { get; } =
    [
        new RoleDefinition
        {
            Key = SourceRole,
            Label = "Charger / load",
            Help = "Charges by sourcing current and discharges by sinking it.",
            Capability = typeof(IPowerSupply),
        },
    ];

    public override IReadOnlyList<ChannelDefinition> Channels { get; } =
    [
        new ChannelDefinition { Key = VoltageChannel, Label = "Battery voltage", Unit = "V" },
        new ChannelDefinition { Key = CurrentChannel, Label = "Battery current", Unit = "A", Help = "Positive while charging." },
    ];

    private static readonly ChargePhase Charge = new();
    private static readonly RestPhase Rest = new();
    private static readonly DischargePhase Discharge = new();

    public override IReadOnlyList<PhaseType> PhaseTypes { get; } = [Charge, Rest, Discharge];

    public override ProgrammeDefinition CreateDefault(IReadOnlyList<InstrumentRef> available)
    {
        var source = available.FirstOrDefault(i => Roles[0].Accepts(i.Definition));
        // Measure with the source by default - it's the one instrument certain to be wired up.
        IReadOnlyList<InstrumentRef> preferred = source is null ? available : [source, .. available.Where(i => i != source)];

        var definition = new ProgrammeDefinition { TemplateKey = Key };
        foreach (var s in Settings)
            definition.Settings[s.Key] = s.Default;
        definition.Roles[SourceRole] = source;

        var charge = NewPhase(Charge, null, preferred);
        var storage = NewPhase(Charge, charge, preferred);
        storage.Name = "Storage charge";
        storage.Settings["target"] = StorageCharge;

        definition.Phases.Add(charge);
        definition.Phases.Add(NewPhase(Rest, charge, preferred));
        definition.Phases.Add(NewPhase(Discharge, charge, preferred));
        definition.Phases.Add(storage);
        return definition;
    }

    private PhaseDefinition NewPhase(PhaseType type, PhaseDefinition? like, IReadOnlyList<InstrumentRef> available)
    {
        var phase = CreatePhase(type, like, available);
        foreach (var s in type.Settings)
            phase.Settings[s.Key] = s.Default;
        return phase;
    }

    public override async Task SafeStateAsync(Func<string, IInstrumentDriver?> role)
    {
        if (role(SourceRole) is IPowerSupply psu)
            await psu.SetOutputEnabledAsync(false);
    }

    // ------------------------------------------------------------------ auto values

    protected override string? AutoSetting(string key, ArgumentValues p)
    {
        var chem = ChemistryOf(p);
        return key switch
        {
            "chargeRate" => N(chem.ChargeRate),
            "endRate" => N(chem.EndRate),
            "dischargeRate" => N(chem.DischargeRate),
            "maxVoltage" => N(chem.MaxV * Cells(p)),
            "minVoltage" => N(chem.MinV * Cells(p)),
            _ => null,
        };
    }

    protected override string? AutoPhaseSetting(PhaseType type, string key, ArgumentValues s, ArgumentValues p)
    {
        var chem = ChemistryOf(p);
        var cells = Cells(p);
        double Capacity() => p.Number("capacity");
        var storage = type == Charge && s["target"] == StorageCharge;

        if (type == Charge)
        {
            return key switch
            {
                "method" => chem.Method,
                "voltage" => N((s["method"] == CcCv && storage ? chem.StorageV : chem.ChargeV) * cells),
                "current" => N(p.Number("chargeRate") * Capacity()),
                "endCurrent" => N(p.Number("endRate") * Capacity()),
                "deltaV" => N(chem.DeltaVmV * cells),
                "chargeLimit" => s["method"] == CcCv ? "0" : N((storage ? chem.StorageFraction : 1.5) * 100),
                // Long enough for the charge plus the CV taper; a safety net, not the end condition.
                "maxHours" => Hours((storage ? (s["method"] == CcCv ? 0.6 : chem.StorageFraction) : 1) * 1.5, s.Number("current"), Capacity()),
                _ => null,
            };
        }
        if (type == Discharge)
        {
            return key switch
            {
                "current" => N(p.Number("dischargeRate") * Capacity()),
                "cutoff" => N(chem.CutoffV * cells),
                "maxHours" => Hours(1.5, s.Number("current"), Capacity()),
                _ => null,
            };
        }
        return null;
    }

    // Hours to move `fraction` of the capacity at `current`, plus an hour, rounded up.
    private static string? Hours(double fraction, double current, double capacity) =>
        current > 0 ? N(Math.Ceiling(fraction * capacity / current + 1)) : null;

    private static string N(double v) => Math.Round(v, 4).ToString("0.####", CultureInfo.InvariantCulture);

    public override string? Hint(ParameterDefinition setting, ArgumentValues values, ArgumentValues programmeSettings)
    {
        try
        {
            var capacity = programmeSettings.Number("capacity");
            var cells = Cells(programmeSettings);
            switch (setting.Unit)
            {
                case "A" when capacity > 0:
                    return N(values.Number(setting.Key) / capacity) + " C";
                case "C":
                    return "= " + Fmt.Amps(values.Number(setting.Key) * capacity);
                case "V" when cells > 1:
                    return N(values.Number(setting.Key) / cells) + " V per cell";
                case "mV" when cells > 1:
                    return N(values.Number(setting.Key) / cells) + " mV per cell";
            }
            if (setting.Key == "chemistry")
            {
                var c = ChemistryOf(values);
                return c.Method == CcCv
                    ? $"Per cell: charge {N(c.ChargeV)} V, storage {N(c.StorageV)} V, cut-off {N(c.CutoffV)} V"
                    : $"Per cell: -dV {N(c.DeltaVmV)} mV, cut-off {N(c.CutoffV)} V, storage {c.StorageFraction:0%} charge";
            }
        }
        catch (FormatException)
        {
        }
        return null;
    }

    // ------------------------------------------------------------------ phases

    private abstract class BatteryPhase : PhaseType
    {
        public override IReadOnlyList<string> ChannelKeys => [VoltageChannel, CurrentChannel];

        // ---- results, shared by RunAsync and SummarizeReadings

        protected static IEnumerable<LabelledValue> ChargeResults(Totals t) =>
        [
            LabelledValue.Of("Charge in", t.AmpHours, "Ah", Fmt.AmpHours(t.AmpHours)),
            LabelledValue.Of("Energy in", t.WattHours, "Wh", Fmt.WattHours(t.WattHours)),
        ];

        protected static IEnumerable<LabelledValue> DischargeResults(Totals t, double capacity)
        {
            yield return LabelledValue.Of("Capacity", t.AmpHours, "Ah", Fmt.AmpHours(t.AmpHours));
            yield return LabelledValue.Of("Energy out", t.WattHours, "Wh", Fmt.WattHours(t.WattHours));
            if (capacity > 0)
            {
                var percent = t.AmpHours / capacity * 100;
                yield return LabelledValue.Of("Of rated", percent, "%", percent.ToString("0.0", CultureInfo.InvariantCulture) + " %");
            }
        }

        protected static LabelledValue VoltageChange(double first, double now) =>
            LabelledValue.Of("Voltage change", now - first, "V", $"{(now - first >= 0 ? "+" : "")}{Fmt.Volts(now - first)}");

        protected static Totals Total(IReadOnlyList<Sample> samples)
        {
            var totals = new Totals();
            foreach (var s in samples)
                totals.Add(s.Time, s[VoltageChannel], s[CurrentChannel]);
            return totals;
        }

        protected static void CheckSafety(IPhaseContext ctx, double? volts)
        {
            if (volts is not { } v)
                return;
            var max = ctx.ProgrammeSettings.Number("maxVoltage");
            var min = ctx.ProgrammeSettings.Number("minVoltage");
            if (v > max)
                throw new ProgrammeAbortException($"Battery voltage {Fmt.Volts(v)} is above the {Fmt.Volts(max)} safety limit.");
            if (v < min)
                throw new ProgrammeAbortException($"Battery voltage {Fmt.Volts(v)} is below the {Fmt.Volts(min)} safety limit.");
        }

        protected static bool Settled(IPhaseContext ctx) =>
            ctx.Elapsed.TotalSeconds >= ctx.ProgrammeSettings.Number("settle");

        protected static bool TimeUp(IPhaseContext ctx, out string reason)
        {
            var hours = ctx.Settings.Number("maxHours");
            reason = $"Time limit of {hours.ToString("0.##", CultureInfo.InvariantCulture)} h reached.";
            return hours > 0 && ctx.Elapsed.TotalHours >= hours;
        }

        protected static async Task OutputOffAsync(IPhaseContext ctx, IPowerSupply psu)
        {
            try
            {
                await psu.SetOutputEnabledAsync(false);
            }
            catch (Exception ex)
            {
                ctx.Log($"Couldn't turn the output off at the end of the phase: {ex.Message}");
            }
        }

        protected static ParameterDefinition TimeLimit(string @default) =>
            Number("maxHours", "Time limit", "h", @default, min: 0, help: "0 = no limit.");
    }

    private sealed class ChargePhase : BatteryPhase
    {
        public override string Key => "charge";
        public override string DisplayName => "Charge";
        public override string Description =>
            "CC/CV: constant current up to the charge voltage, then constant voltage until the current tapers off. " +
            "-dV (NiMH, NiCd): constant current until the voltage peaks and starts to fall.";

        private static bool IsCcCv(ArgumentValues a) => a["method"] == CcCv;

        public override IReadOnlyList<ParameterDefinition> Settings { get; } =
        [
            new ParameterDefinition
            {
                Key = "target", Label = "Charge to", Kind = ParameterKind.Choice, Default = FullCharge,
                Choices = _ => [new(FullCharge, "Full"), new(StorageCharge, "Storage level")],
                Help = "Storage: the chemistry's storage voltage (CC/CV) or a part charge (-dV).",
            },
            new ParameterDefinition
            {
                Key = "method", Label = "Method", Kind = ParameterKind.Choice, Default = Auto,
                Choices = _ => [new(CcCv, "CC/CV"), new(DeltaV, "Constant current, -dV")],
            },
            Number("voltage", "Charge voltage", "V", Auto, min: 0, max: 30,
                help: "CC/CV: the voltage held while the current tapers. -dV: a ceiling the battery shouldn't reach."),
            Number("current", "Charge current", "A", Auto, min: 0.0001),
            Number("endCurrent", "End current", "A", Auto, min: 0, help: "The phase ends when the current falls to this.",
                appliesWhen: IsCcCv),
            Number("deltaV", "Voltage drop", "mV", Auto, min: 0.1, help: "The phase ends when the voltage falls this far below its peak.",
                appliesWhen: a => !IsCcCv(a)),
            Number("holdoff", "Ignore drop for", "min", "5", min: 0,
                help: "Nickel cells can show a false peak just after charging starts.",
                appliesWhen: a => !IsCcCv(a)),
            Number("chargeLimit", "Stop after", "%", Auto, min: 0, help: "Of the rated capacity put in. 0 = no limit."),
            TimeLimit(Auto),
        ];

        public override IReadOnlyList<LabelledValue> SummarizeReadings(IReadOnlyList<Sample> samples, ArgumentValues s, ArgumentValues p) =>
            ChargeResults(Total(samples)).ToList();

        public override string Summarize(ArgumentValues s)
        {
            var limit = s.Number("chargeLimit");
            var tail = limit > 0 ? $", at most {N(limit)} % of rated" : "";
            return IsCcCv(s)
                ? $"{Fmt.Volts(s.Number("voltage"))}, {Fmt.Amps(s.Number("current"))} until below {Fmt.Amps(s.Number("endCurrent"))}{tail}"
                : $"{Fmt.Amps(s.Number("current"))} until a {N(s.Number("deltaV"))} mV drop (ceiling {Fmt.Volts(s.Number("voltage"))}){tail}";
        }

        public override async Task<string> RunAsync(IPhaseContext ctx)
        {
            var psu = ctx.Role<IPowerSupply>(SourceRole);
            var ccCv = IsCcCv(ctx.Settings);
            var setCurrent = ctx.Settings.Number("current");
            var endCurrent = ccCv ? ctx.Settings.Number("endCurrent") : 0;
            var drop = ccCv ? 0 : ctx.Settings.Number("deltaV") / 1000;
            var holdoff = ccCv ? TimeSpan.Zero : TimeSpan.FromMinutes(ctx.Settings.Number("holdoff"));
            var capacity = ctx.ProgrammeSettings.Number("capacity");
            var limitAh = ctx.Settings.Number("chargeLimit") / 100 * capacity;

            await psu.SetCurrentAsync(ElectricCurrent.FromAmperes(setCurrent));
            await psu.SetVoltageAsync(ElectricPotential.FromVolts(ctx.Settings.Number("voltage")));
            await psu.SetOutputEnabledAsync(true);
            try
            {
                var totals = new Totals();
                // -dV: the peak of a short moving average, so one noisy reading doesn't end the charge.
                var recent = new Queue<double>();
                double? peak = null;
                while (true)
                {
                    var sample = await ctx.NextSampleAsync();
                    var v = sample[VoltageChannel];
                    var i = sample[CurrentChannel];
                    CheckSafety(ctx, v);
                    totals.Add(sample.Time, v, i);

                    var cc = i is { } a && Math.Abs(a) >= setCurrent * 0.95;
                    var progress = limitAh > 0 ? Math.Min(1, totals.AmpHours / limitAh) : (double?)null;
                    if (ccCv)
                    {
                        ctx.SetStatus($"{(cc ? "CC" : "CV")} · {Fmt.Volts(v)} · {Fmt.Amps(i)} · {Fmt.AmpHours(totals.AmpHours)} in", progress);
                    }
                    else
                    {
                        if (v is { } volts)
                        {
                            recent.Enqueue(volts);
                            if (recent.Count > 5)
                                recent.Dequeue();
                        }
                        var average = recent.Count > 0 ? recent.Average() : (double?)null;
                        if (sample.Elapsed >= holdoff && recent.Count == 5)
                            peak = Math.Max(peak ?? double.MinValue, average!.Value);
                        var below = peak is { } pk && average is { } av ? pk - av : 0;
                        var watching = peak is null ? "waiting to watch for the drop" : $"{below * 1000:0.0} mV below peak";
                        ctx.SetStatus($"CC · {Fmt.Volts(v)} · {Fmt.Amps(i)} · {Fmt.AmpHours(totals.AmpHours)} in · {watching}", progress);
                        if (peak is { } top)
                            ctx.SetSummary(LabelledValue.Of("Peak voltage", top, "V", Fmt.Volts(top)));

                        if (peak is not null && below >= drop)
                            return $"Voltage fell {below * 1000:0.0} mV below its peak of {Fmt.Volts(peak)}.";
                        if (Settled(ctx) && i is { } c && Math.Abs(c) < setCurrent * 0.5)
                            return $"Reached the {Fmt.Volts(ctx.Settings.Number("voltage"))} ceiling (current fell to {Fmt.Amps(c)}).";
                    }
                    foreach (var result in ChargeResults(totals))
                        ctx.SetSummary(result);

                    if (ccCv && Settled(ctx) && i is { } current && Math.Abs(current) <= endCurrent)
                        return $"Current fell to {Fmt.Amps(current)}.";
                    if (limitAh > 0 && totals.AmpHours >= limitAh)
                        return $"Put in {Fmt.AmpHours(totals.AmpHours)} ({totals.AmpHours / capacity:0%} of rated).";
                    if (TimeUp(ctx, out var reason))
                        return reason;
                }
            }
            finally
            {
                await OutputOffAsync(ctx, psu);
            }
        }
    }

    private sealed class RestPhase : BatteryPhase
    {
        public override string Key => "rest";
        public override string DisplayName => "Rest";
        public override string Description => "Output off while the battery settles; readings continue.";

        public override IReadOnlyList<ParameterDefinition> Settings { get; } =
        [
            Number("minutes", "Duration", "min", "30", min: 0),
        ];

        public override string Summarize(ArgumentValues s) =>
            $"{s.Number("minutes").ToString("0.##", CultureInfo.InvariantCulture)} min, output off";

        public override IReadOnlyList<LabelledValue> SummarizeReadings(IReadOnlyList<Sample> samples, ArgumentValues s, ArgumentValues p)
        {
            var volts = samples.Select(x => x[VoltageChannel]).OfType<double>().ToList();
            return volts.Count > 0 ? [VoltageChange(volts[0], volts[^1])] : [];
        }

        public override async Task<string> RunAsync(IPhaseContext ctx)
        {
            var psu = ctx.Role<IPowerSupply>(SourceRole);
            var duration = TimeSpan.FromMinutes(ctx.Settings.Number("minutes"));
            await psu.SetOutputEnabledAsync(false);

            double? first = null;
            while (true)
            {
                var sample = await ctx.NextSampleAsync();
                var v = sample[VoltageChannel];
                CheckSafety(ctx, v);
                first ??= v;

                ctx.SetStatus($"{Fmt.Duration(sample.Elapsed)} of {Fmt.Duration(duration)} · {Fmt.Volts(v)}",
                    duration > TimeSpan.Zero ? Math.Min(1, sample.Elapsed / duration) : 1);
                if (first is { } f && v is { } now)
                    ctx.SetSummary(VoltageChange(f, now));

                if (sample.Elapsed >= duration)
                    return $"Rested for {Fmt.Duration(duration)}.";
            }
        }
    }

    private sealed class DischargePhase : BatteryPhase
    {
        public override string Key => "discharge";
        public override string DisplayName => "Discharge";
        public override string Description =>
            "Constant current out of the battery (the supply sinks it) until the cut-off voltage.";

        public override IReadOnlyList<ParameterDefinition> Settings { get; } =
        [
            Number("current", "Discharge current", "A", Auto, min: 0.0001),
            Number("cutoff", "Cut-off voltage", "V", Auto, min: 0),
            Number("dropout", "End below", "%", "85", min: 0, max: 100,
                help: "Also end if the current can't be held at this percentage of the set current (0 = off)."),
            TimeLimit(Auto),
        ];

        public override string Summarize(ArgumentValues s) =>
            $"{Fmt.Amps(s.Number("current"))} down to {Fmt.Volts(s.Number("cutoff"))}";

        public override IReadOnlyList<LabelledValue> SummarizeReadings(IReadOnlyList<Sample> samples, ArgumentValues s, ArgumentValues p) =>
            DischargeResults(Total(samples), p.Number("capacity")).ToList();

        public override async Task<string> RunAsync(IPhaseContext ctx)
        {
            var psu = ctx.Role<IPowerSupply>(SourceRole);
            var setCurrent = ctx.Settings.Number("current");
            var cutoff = ctx.Settings.Number("cutoff");
            var dropout = ctx.Settings.Number("dropout") / 100;
            var capacity = ctx.ProgrammeSettings.Number("capacity");

            // Programmed to 0 V, the supply sinks current from the battery up to its current limit.
            await psu.SetVoltageAsync(ElectricPotential.Zero);
            await psu.SetCurrentAsync(ElectricCurrent.FromAmperes(setCurrent));
            await psu.SetOutputEnabledAsync(true);
            try
            {
                var totals = new Totals();
                while (true)
                {
                    var sample = await ctx.NextSampleAsync();
                    var v = sample[VoltageChannel];
                    var i = sample[CurrentChannel];
                    CheckSafety(ctx, v);
                    totals.Add(sample.Time, v, i);

                    ctx.SetStatus($"{Fmt.Volts(v)} · {Fmt.Amps(i)} · {Fmt.AmpHours(totals.AmpHours)} out",
                        capacity > 0 ? Math.Min(1, totals.AmpHours / capacity) : null);
                    foreach (var result in DischargeResults(totals, capacity))
                        ctx.SetSummary(result);

                    if (v is { } volts && volts <= cutoff)
                        return $"Reached the cut-off voltage ({Fmt.Volts(volts)}).";
                    if (Settled(ctx) && dropout > 0 && i is { } current && Math.Abs(current) < setCurrent * dropout)
                        return $"Current dropped to {Fmt.Amps(Math.Abs(current))}, below {dropout:0%} of the set current.";
                    if (TimeUp(ctx, out var reason))
                        return reason;
                }
            }
            finally
            {
                await OutputOffAsync(ctx, psu);
            }
        }
    }

    // Charge (Ah) and energy (Wh) by the trapezoid rule over the readings.
    private sealed class Totals
    {
        private DateTimeOffset? _lastTime;
        private double? _lastV;
        private double? _lastI;

        public double AmpHours { get; private set; }
        public double WattHours { get; private set; }

        public void Add(DateTimeOffset time, double? volts, double? amps)
        {
            var i = amps is { } a ? Math.Abs(a) : (double?)null;
            if (_lastTime is { } t0 && i is { } i1 && _lastI is { } i0)
            {
                var hours = (time - t0).TotalHours;
                AmpHours += (i0 + i1) / 2 * hours;
                if (volts is { } v1 && _lastV is { } v0)
                    WattHours += (i0 * v0 + i1 * v1) / 2 * hours;
            }
            _lastTime = time;
            _lastV = volts;
            _lastI = i;
        }
    }

    private static ParameterDefinition Number(string key, string label, string unit, string @default,
        double? min = null, double? max = null, string? help = null, Func<ArgumentValues, bool>? appliesWhen = null) =>
        new()
        {
            Key = key, Label = label, Kind = ParameterKind.Number, Unit = unit, Default = @default,
            Min = min, Max = max, Help = help, AppliesWhen = appliesWhen,
        };
}
