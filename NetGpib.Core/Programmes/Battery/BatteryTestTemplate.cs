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
// Current sign convention: positive = into the battery (charging). Charge and energy totals
// use the magnitude, so a current channel wired the other way round still adds up correctly.
public sealed class BatteryTestTemplate : ProgrammeTemplate
{
    public const string SourceRole = "source";
    public const string VoltageChannel = "voltage";
    public const string CurrentChannel = "current";

    public override string Key => "battery-test";
    public override string DisplayName => "Battery test";
    public override string Description =>
        "Charge, rest, discharge and storage-charge a battery, measuring the charge and energy of each phase.";

    public override IReadOnlyList<ParameterDefinition> Settings { get; } =
    [
        Number("capacity", "Rated capacity", "Ah", "1", min: 0.001,
            help: "Used for the C-rate hints and the discharge progress."),
        Number("maxVoltage", "Abort above", "V", "4.25", min: 0,
            help: "Safety limit: the programme stops if the battery voltage goes above this."),
        Number("minVoltage", "Abort below", "V", "2.5", min: 0,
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
        storage.Settings["voltage"] = "3.7";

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

    // C-rate next to every current setting.
    public override string? Hint(ParameterDefinition setting, ArgumentValues values, ArgumentValues programmeSettings)
    {
        if (setting.Unit != "A")
            return null;
        try
        {
            var capacity = programmeSettings.Number("capacity");
            return capacity > 0 ? (values.Number(setting.Key) / capacity).ToString("0.###", CultureInfo.InvariantCulture) + " C" : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ phases

    private abstract class BatteryPhase : PhaseType
    {
        public override IReadOnlyList<string> ChannelKeys => [VoltageChannel, CurrentChannel];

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
            "Constant current up to the charge voltage, then constant voltage until the current tapers off.";

        public override IReadOnlyList<ParameterDefinition> Settings { get; } =
        [
            Number("voltage", "Charge voltage", "V", "4.2", min: 0, max: 30),
            Number("current", "Charge current", "A", "0.4", min: 0.0001),
            Number("endCurrent", "End current", "A", "0.04", min: 0, help: "The phase ends when the current falls to this."),
            TimeLimit("10"),
        ];

        public override string Summarize(ArgumentValues s) =>
            $"{Fmt.Volts(s.Number("voltage"))}, {Fmt.Amps(s.Number("current"))} until below {Fmt.Amps(s.Number("endCurrent"))}";

        public override async Task<string> RunAsync(IPhaseContext ctx)
        {
            var psu = ctx.Role<IPowerSupply>(SourceRole);
            var setCurrent = ctx.Settings.Number("current");
            var endCurrent = ctx.Settings.Number("endCurrent");

            await psu.SetCurrentAsync(ElectricCurrent.FromAmperes(setCurrent));
            await psu.SetVoltageAsync(ElectricPotential.FromVolts(ctx.Settings.Number("voltage")));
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

                    var mode = i is { } a && a >= setCurrent * 0.95 ? "CC" : "CV";
                    ctx.SetStatus($"{mode} · {Fmt.Volts(v)} · {Fmt.Amps(i)} · {Fmt.AmpHours(totals.AmpHours)} in");
                    ctx.SetSummary("Charge in", Fmt.AmpHours(totals.AmpHours));
                    ctx.SetSummary("Energy in", Fmt.WattHours(totals.WattHours));

                    if (Settled(ctx) && i is { } current && Math.Abs(current) <= endCurrent)
                        return $"Current fell to {Fmt.Amps(current)}.";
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
                    ctx.SetSummary("Voltage change", $"{(now - f >= 0 ? "+" : "")}{Fmt.Volts(now - f)}");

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
            Number("current", "Discharge current", "A", "0.2", min: 0.0001),
            Number("cutoff", "Cut-off voltage", "V", "3.0", min: 0),
            Number("dropout", "End below", "%", "85", min: 0, max: 100,
                help: "Also end if the current can't be held at this percentage of the set current (0 = off)."),
            TimeLimit("0"),
        ];

        public override string Summarize(ArgumentValues s) =>
            $"{Fmt.Amps(s.Number("current"))} down to {Fmt.Volts(s.Number("cutoff"))}";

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
                    ctx.SetSummary("Capacity", Fmt.AmpHours(totals.AmpHours));
                    ctx.SetSummary("Energy out", Fmt.WattHours(totals.WattHours));
                    if (capacity > 0)
                        ctx.SetSummary("Of rated", (totals.AmpHours / capacity).ToString("0.0 %", CultureInfo.InvariantCulture));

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
        double? min = null, double? max = null, string? help = null) =>
        new() { Key = key, Label = label, Kind = ParameterKind.Number, Unit = unit, Default = @default, Min = min, Max = max, Help = help };
}

