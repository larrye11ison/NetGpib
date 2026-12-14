using System.Globalization;
using UnitsNet;

namespace NetGpib.Core.Instruments.Catalog;

// The catalog for each supported instrument: the commands a programme can send before a phase
// and the measurements it can take. Kept next to each other so the four read alike.
public static class InstrumentCatalogs
{
    // ---------------------------------------------------------------- Agilent 66332A

    public static InstrumentCatalog ForAgilent66332A { get; } = new(
    [
        new InstrumentCommand
        {
            Key = "output",
            Label = "Output on/off",
            Parameters = [Toggle("on", "Output on")],
            Execute = (d, a, _) => Psu(d).SetOutputEnabledAsync(a.Toggle("on")),
        },
        new InstrumentCommand
        {
            Key = "voltage",
            Label = "Set voltage",
            Parameters = [Number("volts", "Voltage", "V", 0, 20.475, "0")],
            Execute = (d, a, _) => Psu(d).SetVoltageAsync(ElectricPotential.FromVolts(a.Number("volts"))),
        },
        new InstrumentCommand
        {
            Key = "current",
            Label = "Set current limit",
            Parameters = [Number("amps", "Current limit", "A", 0, 5.1188, "0.1")],
            Execute = (d, a, _) => Psu(d).SetCurrentAsync(ElectricCurrent.FromAmperes(a.Number("amps"))),
        },
        new InstrumentCommand
        {
            Key = "current-range",
            Label = "Current measurement range",
            Help = "Readback resolution only; the low range saturates above about 20 mA.",
            Parameters =
            [
                Choice("range", "Range", _ =>
                [
                    new(nameof(Agilent66332aCurrentRange.Low), "20 mA"),
                    new(nameof(Agilent66332aCurrentRange.High), "5 A"),
                ], nameof(Agilent66332aCurrentRange.High)),
            ],
            Execute = (d, a, _) => Psu(d).SetCurrentRangeAsync(a.Enum<Agilent66332aCurrentRange>("range")),
        },
    ],
    [
        new InstrumentMeasurement
        {
            Key = "voltage",
            Label = "Voltage",
            Unit = "V",
            Read = async d => (await Psu(d).MeasureVoltageAsync()).Volts,
        },
        new InstrumentMeasurement
        {
            Key = "current",
            Label = "Current",
            Unit = "A",
            Read = async d => (await Psu(d).MeasureCurrentAsync()).Amperes,
        },
    ]);

    private static Agilent66332A Psu(IInstrumentDriver d) => (Agilent66332A)d;

    // ---------------------------------------------------------------- Sorensen DLM

    public static InstrumentCatalog ForSorensenDlm(double maxVolts, double maxAmps) => new(
    [
        new InstrumentCommand
        {
            Key = "output",
            Label = "Output on/off",
            Parameters = [Toggle("on", "Output on")],
            Execute = (d, a, _) => Dlm(d).SetOutputEnabledAsync(a.Toggle("on")),
        },
        new InstrumentCommand
        {
            Key = "voltage",
            Label = "Set voltage",
            Parameters = [Number("volts", "Voltage", "V", 0, maxVolts, "0")],
            Execute = (d, a, _) => Dlm(d).SetVoltageAsync(ElectricPotential.FromVolts(a.Number("volts"))),
        },
        new InstrumentCommand
        {
            Key = "current",
            Label = "Set current limit",
            Parameters = [Number("amps", "Current limit", "A", 0, maxAmps, "1")],
            Execute = (d, a, _) => Dlm(d).SetCurrentAsync(ElectricCurrent.FromAmperes(a.Number("amps"))),
        },
        new InstrumentCommand
        {
            Key = "ovp",
            Label = "Set overvoltage protection",
            Help = "The output shuts down if it goes above this.",
            Parameters = [Number("volts", "OVP", "V", 0, maxVolts * 1.1, (maxVolts * 1.1).ToString("R", CultureInfo.InvariantCulture))],
            Execute = (d, a, _) => Dlm(d).SetOvpAsync(ElectricPotential.FromVolts(a.Number("volts"))),
        },
    ],
    [
        new InstrumentMeasurement
        {
            Key = "voltage",
            Label = "Voltage",
            Unit = "V",
            Read = async d => (await Dlm(d).MeasureVoltageAsync()).Volts,
        },
        new InstrumentMeasurement
        {
            Key = "current",
            Label = "Current",
            Unit = "A",
            Read = async d => (await Dlm(d).MeasureCurrentAsync()).Amperes,
        },
    ]);

    private static SorensenDlm Dlm(IInstrumentDriver d) => (SorensenDlm)d;

    // ---------------------------------------------------------------- HP 6060B electronic load

    public static InstrumentCatalog ForHp6060B { get; } = new(
    [
        new InstrumentCommand
        {
            Key = "input",
            Label = "Input on/off",
            Parameters = [Toggle("on", "Input on")],
            Execute = (d, a, _) => Load(d).SetInputEnabledAsync(a.Toggle("on")),
        },
        new InstrumentCommand
        {
            Key = "current",
            Label = "Constant current",
            Help = "Sets the current and selects constant-current mode. 6060B: 0-60 A; 6063B: 0-10 A.",
            Parameters = [Number("amps", "Current", "A", 0, LoadLimits.Widest.MaxAmps, "0")],
            Execute = async (d, a, _) =>
            {
                await Load(d).SetCurrentAsync(a.Number("amps"));
                await Load(d).SetModeAsync(LoadMode.Current);
            },
        },
        new InstrumentCommand
        {
            Key = "resistance",
            Label = "Constant resistance",
            Help = "Sets the resistance and selects constant-resistance mode. 6060B: 0.033-10000 Ω; 6063B: 0.2-50000 Ω.",
            Parameters = [Number("ohms", "Resistance", "Ω", LoadLimits.Widest.MinOhms, LoadLimits.Widest.MaxOhms, "1000")],
            Execute = async (d, a, _) =>
            {
                await Load(d).SetResistanceAsync(a.Number("ohms"));
                await Load(d).SetModeAsync(LoadMode.Resistance);
            },
        },
        new InstrumentCommand
        {
            Key = "voltage",
            Label = "Constant voltage",
            Help = "Sets the voltage and selects constant-voltage mode. 6060B: 0-60 V; 6063B: 0-240 V.",
            Parameters = [Number("volts", "Voltage", "V", 0, LoadLimits.Widest.MaxVolts, "60")],
            Execute = async (d, a, _) =>
            {
                await Load(d).SetVoltageAsync(a.Number("volts"));
                await Load(d).SetModeAsync(LoadMode.Voltage);
            },
        },
    ],
    [
        new InstrumentMeasurement
        {
            Key = "voltage",
            Label = "Voltage",
            Unit = "V",
            Read = async d => await Load(d).MeasureVoltageAsync(),
        },
        new InstrumentMeasurement
        {
            Key = "current",
            Label = "Current",
            Unit = "A",
            Read = async d => await Load(d).MeasureCurrentAsync(),
        },
        new InstrumentMeasurement
        {
            Key = "power",
            Label = "Power",
            Unit = "W",
            Read = async d => await Load(d).MeasurePowerAsync(),
        },
    ]);

    private static Hp6060B Load(IInstrumentDriver d) => (Hp6060B)d;

    // ---------------------------------------------------------------- Keithley 2420

    private static IReadOnlyList<ParameterChoice> SmuRangeChoices(SmuSource source) =>
    [
        new("auto", "Auto"),
        .. Keithley2420.Ranges(source).Select(r => new ParameterChoice(r.FullScale.ToString("R", CultureInfo.InvariantCulture), r.Label)),
    ];

    private static double? SmuRangeArg(ArgumentValues a) => a["range"] == "auto" ? null : a.Number("range");

    public static InstrumentCatalog ForKeithley2420 { get; } = new(
    [
        new InstrumentCommand
        {
            Key = "output",
            Label = "Output on/off",
            Parameters = [Toggle("on", "Output on")],
            Execute = (d, a, _) => Smu(d).SetOutputEnabledAsync(a.Toggle("on")),
        },
        new InstrumentCommand
        {
            Key = "source-voltage",
            Label = "Source voltage",
            Help = "Voltage source with a current limit (compliance). Up to 3.15 A at 21 V, 1.05 A at 63 V. Negative current is sunk.",
            Parameters =
            [
                Number("volts", "Voltage", "V", -Keithley2420.MaxVolts, Keithley2420.MaxVolts, "0"),
                Number("limit", "Current limit", "A", Keithley2420.MinCurrentLimit, Keithley2420.MaxAmps, "0.1"),
                Choice("range", "Source range", _ => SmuRangeChoices(SmuSource.Voltage), "auto"),
            ],
            Execute = (d, a, _) => Smu(d).SetSourceAsync(SmuSource.Voltage, a.Number("volts"), a.Number("limit"), SmuRangeArg(a)),
        },
        new InstrumentCommand
        {
            Key = "source-current",
            Label = "Source current",
            Help = "Current source with a voltage limit (compliance). Negative current is sunk.",
            Parameters =
            [
                Number("amps", "Current", "A", -Keithley2420.MaxAmps, Keithley2420.MaxAmps, "0"),
                Number("limit", "Voltage limit", "V", Keithley2420.MinVoltageLimit, Keithley2420.MaxVolts, "5"),
                Choice("range", "Source range", _ => SmuRangeChoices(SmuSource.Current), "auto"),
            ],
            Execute = (d, a, _) => Smu(d).SetSourceAsync(SmuSource.Current, a.Number("amps"), a.Number("limit"), SmuRangeArg(a)),
        },
        new InstrumentCommand
        {
            Key = "nplc",
            Label = "Integration time",
            Help = "Power-line cycles per reading: longer is quieter but slower.",
            Parameters =
            [
                Choice("nplc", "NPLC", _ => Keithley2420.Nplcs
                    .Select(n => new ParameterChoice(n.ToString("R", CultureInfo.InvariantCulture), n.ToString("0.##", CultureInfo.InvariantCulture)))
                    .ToList(), "1"),
            ],
            Execute = (d, a, _) => Smu(d).SetNplcAsync(a.Number("nplc")),
        },
        new InstrumentCommand
        {
            Key = "sense",
            Label = "Remote sense",
            Help = "4-wire: voltage is measured (and regulated) at the sense leads, not the output terminals.",
            Parameters = [Toggle("on", "4-wire")],
            Execute = (d, a, _) => Smu(d).SetRemoteSenseAsync(a.Toggle("on")),
        },
        new InstrumentCommand
        {
            Key = "off-state",
            Label = "Output-off state",
            Help = "High impedance opens the output relay. Normal stays connected at 0 V with a small current limit; Zero at 0 V with the full limit (sinks from a battery).",
            Parameters =
            [
                Choice("state", "When off", _ => ParameterChoice.FromEnum<SmuOutputOffState>(SmuOffStateLabel),
                    nameof(SmuOutputOffState.HighImpedance)),
            ],
            Execute = (d, a, _) => Smu(d).SetOutputOffStateAsync(a.Enum<SmuOutputOffState>("state")),
        },
    ],
    [
        new InstrumentMeasurement
        {
            Key = "voltage",
            Label = "Voltage",
            Unit = "V",
            Read = async d => (await Smu(d).MeasureAsync()).Voltage,
        },
        new InstrumentMeasurement
        {
            Key = "current",
            Label = "Current",
            Unit = "A",
            Read = async d => (await Smu(d).MeasureAsync()).Current,
        },
    ]);

    private static Keithley2420 Smu(IInstrumentDriver d) => (Keithley2420)d;

    public static string SmuOffStateLabel(SmuOutputOffState s) => s switch
    {
        SmuOutputOffState.HighImpedance => "High impedance",
        SmuOutputOffState.Normal => "Normal",
        SmuOutputOffState.Zero => "Zero",
        SmuOutputOffState.Guard => "Guard",
        _ => s.ToString(),
    };

    // ---------------------------------------------------------------- Krohn-Hite / EDC 522

    private const string AutoRange = "Auto";

    private static IReadOnlyList<ParameterChoice> Edc522RangeChoices(Edc522Model model, bool current) =>
        [
            new(AutoRange, "Auto"),
            .. model.Ranges.Where(r => r.IsCurrent() == current)
                .Select(r => new ParameterChoice(r.ToString(), r == Edc522Range.Volts1000 ? "1000 V (module)" : r.Label())),
        ];

    private static Edc522Range? Edc522RangeArg(ArgumentValues a) =>
        a.Text("range") is var text && text != AutoRange && Enum.TryParse<Edc522Range>(text, out var r) ? r : null;

    public static InstrumentCatalog ForEdc522 { get; } = Edc522Catalog(Edc522Model.Standard);
    public static InstrumentCatalog ForEdc522OneVolt { get; } = Edc522Catalog(Edc522Model.WithOneVoltRange);

    private static InstrumentCatalog Edc522Catalog(Edc522Model model)
    {
        var maxVolts = model.Has(Edc522Range.Volts1000) ? 1111.11 : 111.111;
        return new(
        [
            new InstrumentCommand
            {
                Key = "voltage",
                Label = "Set voltage",
                Help = "Auto picks the smallest range that holds the value.",
                Parameters =
                [
                    Number("volts", "Voltage", "V", -maxVolts, maxVolts, "10"),
                    Choice("range", "Range", _ => Edc522RangeChoices(model, current: false), AutoRange),
                ],
                Execute = (d, a, _) => Edc(d).SetValueAsync(a.Number("volts"), current: false, Edc522RangeArg(a)),
            },
            new InstrumentCommand
            {
                Key = "current",
                Label = "Set current",
                Help = "Auto picks the smallest range that holds the value (10 mA or 100 mA).",
                Parameters =
                [
                    Number("amps", "Current", "A", -0.111111, 0.111111, "0.001"),
                    Choice("range", "Range", _ => Edc522RangeChoices(model, current: true), AutoRange),
                ],
                Execute = (d, a, _) => Edc(d).SetValueAsync(a.Number("amps"), current: true, Edc522RangeArg(a)),
            },
            new InstrumentCommand
            {
                Key = "crowbar",
                Label = "Crowbar (output to zero)",
                Help = "Shorts the output to zero, keeping the setting for when it's turned off again.",
                Parameters = [Toggle("on", "Crowbar on", "true")],
                Execute = async (d, a, _) =>
                {
                    var (setting, _) = await Edc(d).GetStateAsync();
                    await Edc(d).SetCrowbarAsync(setting ?? new Edc522Setting(Edc522Range.Volts10, 0, false), a.Toggle("on"));
                },
            },
        ],
        [
            new InstrumentMeasurement
            {
                Key = "setting",
                Label = "Set value",
                // V or A, depending on the range it's set to.
                Read = async d =>
                {
                    var (setting, _) = await Edc(d).GetStateAsync();
                    return setting is null ? null : setting.Crowbar ? 0 : setting.Value;
                },
            },
        ]);
    }

    private static Edc522 Edc(IInstrumentDriver d) => (Edc522)d;

    // ---------------------------------------------------------------- Fluke 45

    public static InstrumentCatalog ForFluke45 { get; } = new(
    [
        new InstrumentCommand
        {
            Key = "configure",
            Label = "Function, rate and range",
            Help = "Primary display. Range codes depend on the rate (slow has different full scales).",
            Parameters =
            [
                Choice("function", "Function", _ => ParameterChoice.FromEnum<Fluke45Function>(FlukeFunctionLabel),
                    nameof(Fluke45Function.VoltsDc)),
                Choice("rate", "Rate", _ => ParameterChoice.FromEnum<Fluke45Rate>(r => r.ToString()),
                    nameof(Fluke45Rate.Medium)),
                Choice("range", "Range", a =>
                {
                    var function = a.Enum<Fluke45Function>("function");
                    if (!Fluke45Ranges.HasRanges(function))
                        return [new("fixed", "Fixed")];
                    return
                    [
                        new("auto", "Auto"),
                        .. Fluke45Ranges.For(function, a.Enum<Fluke45Rate>("rate"))
                            .Select(r => new ParameterChoice(r.Code.ToString(CultureInfo.InvariantCulture), r.Label)),
                    ];
                }, "auto"),
            ],
            Execute = async (d, a, _) =>
            {
                var fluke = (Fluke45)d;
                var function = a.Enum<Fluke45Function>("function");
                await fluke.SetFunctionAsync(function); // re-engages autorange
                await fluke.SetRateAsync(a.Enum<Fluke45Rate>("rate"));
                if (Fluke45Ranges.HasRanges(function) && a["range"] != "auto")
                    await fluke.SetRangeAsync(a.Integer("range"));
            },
        },
        new InstrumentCommand
        {
            Key = "secondary",
            Label = "Secondary display",
            Help = "Not available with AC+DC or continuity on the primary display.",
            Parameters =
            [
                Choice("function", "Function", _ =>
                [
                    new("off", "Off"),
                    .. Fluke45.SecondaryFunctions.Select(f => new ParameterChoice(f.ToString(), FlukeFunctionLabel(f))),
                ], "off"),
            ],
            Execute = (d, a, _) => ((Fluke45)d).SetSecondaryFunctionAsync(
                a["function"] == "off" ? null : a.Enum<Fluke45Function>("function")),
        },
    ],
    [
        new InstrumentMeasurement
        {
            Key = "primary",
            Label = "Primary display",
            Read = async d => FlukeValue((await ((Fluke45)d).MeasureDisplaysAsync()).Primary),
        },
        new InstrumentMeasurement
        {
            Key = "secondary",
            Label = "Secondary display",
            Read = async d => (await ((Fluke45)d).MeasureDisplaysAsync()).Secondary is { } s
                ? FlukeValue(s)
                : throw new InvalidOperationException("The secondary display is off."),
        },
    ],
    prepare: d => ((Fluke45)d).EnsureInternalTriggerAsync());

    private static double? FlukeValue(Fluke45Reading r) => r.IsOverload || r.IsUnderload ? null : r.Value;

    public static string FlukeFunctionLabel(Fluke45Function f) => f switch
    {
        Fluke45Function.VoltsDc => "DC V",
        Fluke45Function.VoltsAc => "AC V",
        Fluke45Function.VoltsAcDc => "AC+DC V",
        Fluke45Function.AmpsDc => "DC A",
        Fluke45Function.AmpsAc => "AC A",
        Fluke45Function.AmpsAcDc => "AC+DC A",
        Fluke45Function.Ohms => "Ω",
        Fluke45Function.Frequency => "Hz",
        Fluke45Function.Diode => "Diode",
        Fluke45Function.Continuity => "Continuity",
        _ => f.ToString(),
    };

    // ---------------------------------------------------------------- HP 3478A

    public static InstrumentCatalog ForHp3478A { get; } = new(
    [
        new InstrumentCommand
        {
            Key = "configure",
            Label = "Function and range",
            Parameters =
            [
                Choice("function", "Function", _ => ParameterChoice.FromEnum<Hp3478aFunction>(HpFunctionLabel),
                    nameof(Hp3478aFunction.DcVoltage)),
                Choice("range", "Range", a => Hp3478aRanges.For(a.Enum<Hp3478aFunction>("function"))
                    .Select(r => new ParameterChoice(r.RangeCode?.ToString(CultureInfo.InvariantCulture) ?? "auto", r.Label))
                    .ToList(), "auto"),
            ],
            Execute = async (d, a, _) =>
            {
                var hp = (Hp3478A)d;
                await hp.SetFunctionAsync(a.Enum<Hp3478aFunction>("function")); // also selects autorange
                if (a["range"] != "auto")
                    await hp.SetRangeAsync(a.Integer("range"));
            },
        },
        new InstrumentCommand
        {
            Key = "digits",
            Label = "Resolution",
            Parameters =
            [
                Choice("digits", "Digits", _ =>
                [
                    new(nameof(Hp3478aDigits.ThreeAndHalf), "3½"),
                    new(nameof(Hp3478aDigits.FourAndHalf), "4½"),
                    new(nameof(Hp3478aDigits.FiveAndHalf), "5½"),
                ], nameof(Hp3478aDigits.FiveAndHalf)),
            ],
            Execute = (d, a, _) => ((Hp3478A)d).SetDigitsAsync(a.Enum<Hp3478aDigits>("digits")),
        },
        new InstrumentCommand
        {
            Key = "autozero",
            Label = "Autozero",
            Parameters = [Toggle("on", "Autozero on", "true")],
            Execute = (d, a, _) => ((Hp3478A)d).SetAutozeroAsync(a.Toggle("on")),
        },
        new InstrumentCommand
        {
            Key = "display",
            Label = "Display text",
            Help = "Leave empty to go back to the normal reading display.",
            Parameters = [new ParameterDefinition { Key = "text", Label = "Text", Kind = ParameterKind.Text }],
            Execute = (d, a, _) => ((Hp3478A)d).SetDisplayTextAsync(a.Text("text")),
        },
    ],
    [
        new InstrumentMeasurement { Key = "reading", Label = "Reading", Read = ReadMeter },
    ],
    // Readings are taken by just reading the meter, which only answers on internal trigger.
    prepare: d => ((Hp3478A)d).SetTriggerAsync(Hp3478aTrigger.Internal));

    private static string HpFunctionLabel(Hp3478aFunction f) => f switch
    {
        Hp3478aFunction.DcVoltage => "DC V",
        Hp3478aFunction.AcVoltage => "AC V",
        Hp3478aFunction.Resistance2Wire => "Ω 2-wire",
        Hp3478aFunction.Resistance4Wire => "Ω 4-wire",
        Hp3478aFunction.DcCurrent => "DC A",
        Hp3478aFunction.AcCurrent => "AC A",
        Hp3478aFunction.ExtendedOhms => "Extended Ω",
        _ => f.ToString(),
    };

    // ---------------------------------------------------------------- Keithley 199

    public static InstrumentCatalog ForKeithley199 { get; } = new(
    [
        new InstrumentCommand
        {
            Key = "configure",
            Label = "Function and range",
            Parameters =
            [
                Choice("function", "Function", _ => ParameterChoice.FromEnum<Keithley199Function>(KeithleyFunctionLabel),
                    nameof(Keithley199Function.DcVoltage)),
                Choice("range", "Range", a => Keithley199Ranges.For(a.Enum<Keithley199Function>("function"))
                    .Select(r => new ParameterChoice(r.RangeCode.ToString(CultureInfo.InvariantCulture), r.Label))
                    .ToList(), "0"),
            ],
            Execute = async (d, a, _) =>
            {
                var k = (Keithley199)d;
                await k.SetFunctionAsync(a.Enum<Keithley199Function>("function")); // also selects autorange
                if (a.Integer("range") != 0)
                    await k.SetRangeAsync(a.Integer("range"));
            },
        },
        new InstrumentCommand
        {
            Key = "rate",
            Label = "Integration rate",
            Parameters =
            [
                Choice("rate", "Rate", _ =>
                [
                    new(nameof(Keithley199Rate.FourAndHalfDigitFast), "4½ digits, fast"),
                    new(nameof(Keithley199Rate.FiveAndHalfDigitLineCycle), "5½ digits, line cycle"),
                ], nameof(Keithley199Rate.FiveAndHalfDigitLineCycle)),
            ],
            Execute = (d, a, _) => ((Keithley199)d).SetRateAsync(a.Enum<Keithley199Rate>("rate")),
        },
        new InstrumentCommand
        {
            Key = "filter",
            Label = "Filter",
            Parameters =
            [
                Choice("filter", "Filter", _ =>
                [
                    new(nameof(Keithley199Filter.Off), "Off"),
                    new(nameof(Keithley199Filter.Internal), "Internal"),
                    new(nameof(Keithley199Filter.FrontPanel), "Front panel"),
                ], nameof(Keithley199Filter.Off)),
            ],
            Execute = (d, a, _) => ((Keithley199)d).SetFilterAsync(a.Enum<Keithley199Filter>("filter")),
        },
        new InstrumentCommand
        {
            Key = "zero",
            Label = "Zero",
            Parameters = [Toggle("on", "Zero on")],
            Execute = (d, a, _) => ((Keithley199)d).SetZeroAsync(a.Toggle("on")),
        },
        new InstrumentCommand
        {
            Key = "scanner",
            Label = "Scanner channel",
            Help = "Model 1992 scanner card: closing a channel opens the one closed before.",
            Parameters =
            [
                Choice("channel", "Channel", _ =>
                [
                    new("0", "All open"),
                    .. Enumerable.Range(1, 8).Select(i => new ParameterChoice(i.ToString(CultureInfo.InvariantCulture), $"Close {i}")),
                ], "0"),
            ],
            Execute = (d, a, _) => a.Integer("channel") is var ch and > 0
                ? ((Keithley199)d).CloseChannelAsync(ch)
                : ((Keithley199)d).OpenAllChannelsAsync(),
        },
    ],
    [
        new InstrumentMeasurement { Key = "reading", Label = "Reading", Read = ReadMeter },
    ]);

    private static string KeithleyFunctionLabel(Keithley199Function f) => f switch
    {
        Keithley199Function.DcVoltage => "DC V",
        Keithley199Function.AcVoltage => "AC V",
        Keithley199Function.Resistance => "Ω",
        Keithley199Function.DcCurrent => "DC A",
        Keithley199Function.AcCurrent => "AC A",
        Keithley199Function.AcVoltageDb => "AC V dB",
        Keithley199Function.AcCurrentDb => "AC A dB",
        _ => f.ToString(),
    };

    // ---------------------------------------------------------------- Agilent 34401A

    public static InstrumentCatalog ForAgilent34401A { get; } = new(
    [
        new InstrumentCommand
        {
            Key = "configure",
            Label = "Function and range",
            Parameters =
            [
                Choice("function", "Function", _ => ParameterChoice.FromEnum<Agilent34401aFunction>(Agilent34401aFunctionLabel),
                    nameof(Agilent34401aFunction.DcVoltage)),
                Choice("range", "Range", a =>
                [
                    new("auto", "Auto"),
                    .. Agilent34401aRanges.For(a.Enum<Agilent34401aFunction>("function"))
                        .Select(r => new ParameterChoice(r.FullScale.ToString("R", CultureInfo.InvariantCulture), r.Label)),
                ], "auto"),
            ],
            Execute = async (d, a, _) =>
            {
                var dmm = (Agilent34401A)d;
                var function = a.Enum<Agilent34401aFunction>("function");
                await dmm.SetFunctionAsync(function);
                if (a["range"] == "auto")
                    await dmm.SetAutoRangeAsync(function);
                else
                    await dmm.SetRangeAsync(function, a.Number("range"));
            },
        },
        new InstrumentCommand
        {
            Key = "nplc",
            Label = "Integration time",
            Help = "Power-line cycles per reading, for the function selected on the meter; also sets the resolution. DC functions only.",
            Parameters =
            [
                Choice("nplc", "NPLC", _ => Agilent34401A.NplcChoices
                    .Select(n => new ParameterChoice(n.ToString("R", CultureInfo.InvariantCulture), Agilent34401aNplcLabel(n)))
                    .ToList(), "10"),
            ],
            Execute = async (d, a, _) =>
            {
                var dmm = (Agilent34401A)d;
                var function = (await dmm.GetStateAsync())?.Function
                    ?? throw new InvalidOperationException("The meter is on a function this app doesn't cover; pick one with \"Function and range\" first.");
                await dmm.SetNplcAsync(function, a.Number("nplc"));
            },
        },
        new InstrumentCommand
        {
            Key = "autozero",
            Label = "Autozero",
            Parameters = [Toggle("on", "Autozero on", "true")],
            Execute = (d, a, _) => ((Agilent34401A)d).SetAutozeroAsync(a.Toggle("on")),
        },
        new InstrumentCommand
        {
            Key = "input-impedance",
            Label = "DC input impedance",
            Help = "10 GΩ on the 100 mV, 1 V and 10 V ranges instead of 10 MΩ.",
            Parameters = [Toggle("high", "10 GΩ")],
            Execute = (d, a, _) => ((Agilent34401A)d).SetInputHighImpedanceAsync(a.Toggle("high")),
        },
        new InstrumentCommand
        {
            Key = "display",
            Label = "Display text",
            Help = "Up to 12 characters. Leave empty to go back to the normal reading display.",
            Parameters = [new ParameterDefinition { Key = "text", Label = "Text", Kind = ParameterKind.Text }],
            Execute = (d, a, _) => ((Agilent34401A)d).SetDisplayTextAsync(a.Text("text")),
        },
    ],
    [
        new InstrumentMeasurement { Key = "reading", Label = "Reading", Read = ReadMeter },
    ]);

    public static string Agilent34401aFunctionLabel(Agilent34401aFunction f) => f switch
    {
        Agilent34401aFunction.DcVoltage => "DC V",
        Agilent34401aFunction.AcVoltage => "AC V",
        Agilent34401aFunction.DcCurrent => "DC A",
        Agilent34401aFunction.AcCurrent => "AC A",
        Agilent34401aFunction.Resistance2Wire => "Ω 2-wire",
        Agilent34401aFunction.Resistance4Wire => "Ω 4-wire",
        _ => f.ToString(),
    };

    // "10 (6½)": the integration time and the resolution it gives.
    public static string Agilent34401aNplcLabel(double nplc) =>
        $"{nplc.ToString("0.##", CultureInfo.InvariantCulture)} ({Agilent34401A.DigitPositions(nplc) - 1}½)";

    // ---------------------------------------------------------------- Keithley 2001 / 2002 / 2700

    // What the catalog needs to know about a model (the same facts its driver reports).
    private sealed record KeithleyModel(
        int MaxDigits,
        Func<KeithleyDmmFunction, IReadOnlyList<MeterRange>> Ranges,
        IReadOnlyList<double> Nplcs,
        bool AdvancedFilterSwitch,
        double MaxNoiseWindow,
        string DefaultNoiseWindow,
        IReadOnlyList<double> Bandwidths,
        bool Scanner);

    private static readonly KeithleyModel Keithley2001Model = new(8, KeithleyDmmRanges.For, KeithleyDmm.DefaultNplcs,
        AdvancedFilterSwitch: true, KeithleyFilter.MaxNoiseWindow, "5", [], Scanner: false);

    public static InstrumentCatalog ForKeithley2001 { get; } = KeithleyCatalog(Keithley2001Model);

    public static InstrumentCatalog ForKeithley2002 { get; } = KeithleyCatalog(Keithley2001Model with { MaxDigits = 9 });

    public static InstrumentCatalog ForKeithley2700 { get; } = KeithleyCatalog(new KeithleyModel(7, Keithley2700Ranges.For,
        Keithley2700.Nplcs, AdvancedFilterSwitch: false, Keithley2700.NoiseWindowMax, "10", Keithley2700.Bandwidths, Scanner: true));

    private static InstrumentCatalog KeithleyCatalog(KeithleyModel model) => new(
    [
        .. KeithleyDmmCommands(model),
        .. model.Bandwidths.Count == 0 ? [] : new[]
        {
            new InstrumentCommand
            {
                Key = "bandwidth",
                Label = "AC bandwidth",
                Help = "For AC volts or amps (whichever the meter is on): the lowest signal frequency measured accurately. Lower is slower.",
                Parameters =
                [
                    Choice("hz", "Bandwidth", _ => model.Bandwidths
                        .Select(b => new ParameterChoice(b.ToString("R", CultureInfo.InvariantCulture), $"{b:0} Hz"))
                        .ToList(), "30"),
                ],
                Execute = async (d, a, _) =>
                {
                    var k = (KeithleyDmm)d;
                    await k.SetBandwidthAsync(await KeithleyCurrentFunction(k), a.Number("hz"));
                },
            },
        },
        .. !model.Scanner ? [] : new[]
        {
            new InstrumentCommand
            {
                Key = "channel",
                Label = "Close channel",
                Help = "Closes one card channel (slot × 100 + number, e.g. 101) and opens the others; the meter switches to that channel's function. The INPUTS switch must be on REAR.",
                Parameters = [Number("channel", "Channel", "", Keithley2700.MinChannel, Keithley2700.MaxChannel, "101")],
                Execute = (d, a, _) => ((Keithley2700)d).CloseChannelAsync((int)Math.Round(a.Number("channel"))),
            },
            new InstrumentCommand
            {
                Key = "open-all",
                Label = "Open all channels",
                Execute = (d, _, _) => ((Keithley2700)d).OpenAllChannelsAsync(),
            },
        },
    ],
    [
        new InstrumentMeasurement { Key = "reading", Label = "Reading", Read = ReadMeter },
    ]);

    private static IEnumerable<InstrumentCommand> KeithleyDmmCommands(KeithleyModel model) =>
    [
        new InstrumentCommand
        {
            Key = "configure",
            Label = "Function and range",
            Parameters =
            [
                Choice("function", "Function", _ => ParameterChoice.FromEnum<KeithleyDmmFunction>(KeithleyDmmFunctionLabel),
                    nameof(KeithleyDmmFunction.DcVoltage)),
                Choice("range", "Range", a =>
                [
                    new("auto", "Auto"),
                    .. model.Ranges(a.Enum<KeithleyDmmFunction>("function"))
                        .Select(r => new ParameterChoice(r.FullScale.ToString("R", CultureInfo.InvariantCulture), r.Label)),
                ], "auto"),
            ],
            Execute = async (d, a, _) =>
            {
                var k = (KeithleyDmm)d;
                var function = a.Enum<KeithleyDmmFunction>("function");
                await k.SetFunctionAsync(function);
                if (a["range"] == "auto")
                    await k.SetAutoRangeAsync(function);
                else
                    await k.SetRangeAsync(function, a.Number("range"));
            },
        },
        new InstrumentCommand
        {
            Key = "digits",
            Label = "Resolution",
            Help = "For the function selected on the meter.",
            Parameters =
            [
                Choice("digits", "Digits", _ => Enumerable.Range(KeithleyDmm.MinDigits, model.MaxDigits - KeithleyDmm.MinDigits + 1)
                    .Select(n => new ParameterChoice(n.ToString(CultureInfo.InvariantCulture), KeithleyDigitsLabel(n)))
                    .ToList(), (model.MaxDigits - 1).ToString(CultureInfo.InvariantCulture)),
            ],
            Execute = async (d, a, _) =>
            {
                var k = (KeithleyDmm)d;
                await k.SetDigitsAsync(await KeithleyCurrentFunction(k), a.Integer("digits"));
            },
        },
        new InstrumentCommand
        {
            Key = "nplc",
            Label = "Integration time",
            Help = "Power-line cycles per reading, for the function selected on the meter: longer is quieter but slower.",
            Parameters =
            [
                Choice("nplc", "NPLC", _ => model.Nplcs
                    .Select(n => new ParameterChoice(n.ToString("R", CultureInfo.InvariantCulture), n.ToString("0.##", CultureInfo.InvariantCulture)))
                    .ToList(), "1"),
            ],
            Execute = async (d, a, _) =>
            {
                var k = (KeithleyDmm)d;
                await k.SetNplcAsync(await KeithleyCurrentFunction(k), a.Number("nplc"));
            },
        },
        new InstrumentCommand
        {
            Key = "filter",
            Label = "Filter",
            Help = "Averaging filter for the function selected on the meter. Moving: each reading averages the last N conversions. Repeating: each reading averages N new ones. Advanced: a conversion outside the noise window (% of range) restarts the average.",
            Parameters =
            [
                Toggle("on", "Filter on"),
                Choice("type", "Type", _ => ParameterChoice.FromEnum<KeithleyFilterType>(t => t.ToString()),
                    nameof(KeithleyFilterType.Moving)),
                Number("count", "Count", "", KeithleyFilter.MinCount, KeithleyFilter.MaxCount, "10"),
                .. model.AdvancedFilterSwitch ? [Toggle("advanced", "Advanced")] : Array.Empty<ParameterDefinition>(),
                Number("window", "Noise window", "%", 0, model.MaxNoiseWindow, model.DefaultNoiseWindow),
            ],
            Execute = async (d, a, _) =>
            {
                var k = (KeithleyDmm)d;
                var function = await KeithleyCurrentFunction(k);
                await k.SetFilterTypeAsync(function, a.Enum<KeithleyFilterType>("type"));
                await k.SetFilterCountAsync(function, (int)Math.Round(a.Number("count")));
                await k.SetNoiseWindowAsync(function, a.Number("window"));
                if (k.HasAdvancedFilterSwitch)
                    await k.SetAdvancedFilterAsync(function, a.Toggle("advanced"));
                await k.SetFilterAsync(function, a.Toggle("on"));
            },
        },
        new InstrumentCommand
        {
            Key = "autozero",
            Label = "Autozero",
            Parameters = [Toggle("on", "Autozero on", "true")],
            Execute = (d, a, _) => ((KeithleyDmm)d).SetAutozeroAsync(a.Toggle("on")),
        },
    ];

    private static async Task<KeithleyDmmFunction> KeithleyCurrentFunction(KeithleyDmm k) =>
        (await k.GetStateAsync())?.Function
        ?? throw new InvalidOperationException("The meter is on a function this app doesn't cover; pick one with \"Function and range\" first.");

    public static string KeithleyDmmFunctionLabel(KeithleyDmmFunction f) => f switch
    {
        KeithleyDmmFunction.DcVoltage => "DC V",
        KeithleyDmmFunction.AcVoltage => "AC V",
        KeithleyDmmFunction.DcCurrent => "DC A",
        KeithleyDmmFunction.AcCurrent => "AC A",
        KeithleyDmmFunction.Resistance2Wire => "Ω 2-wire",
        KeithleyDmmFunction.Resistance4Wire => "Ω 4-wire",
        _ => f.ToString(),
    };

    // ":DIG" n = (n-1)½ digits.
    public static string KeithleyDigitsLabel(int n) => $"{n - 1}½";

    // ---------------------------------------------------------------- shared

    private static async Task<double?> ReadMeter(IInstrumentDriver d)
    {
        try
        {
            return await ((IMultimeter)d).MeasureAsync();
        }
        catch (MultimeterOverloadException)
        {
            return null;
        }
    }

    private static ParameterDefinition Number(string key, string label, string unit, double min, double max, string @default) =>
        new() { Key = key, Label = label, Kind = ParameterKind.Number, Unit = unit, Min = min, Max = max, Default = @default };

    private static ParameterDefinition Toggle(string key, string label, string @default = "false") =>
        new() { Key = key, Label = label, Kind = ParameterKind.Toggle, Default = @default };

    private static ParameterDefinition Choice(string key, string label,
        Func<ArgumentValues, IReadOnlyList<ParameterChoice>> choices, string @default) =>
        new() { Key = key, Label = label, Kind = ParameterKind.Choice, Choices = choices, Default = @default };
}
