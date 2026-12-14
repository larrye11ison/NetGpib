using NetGpib.Core.Instruments.Catalog;

namespace NetGpib.Core.Instruments;

// Hardcoded, not plugin-based by design: adding a new instrument means adding a new
// InstrumentDefinition here, not building a runtime instrument-authoring UI.
public static class InstrumentRegistry
{
    public static readonly IReadOnlyList<InstrumentDefinition> Definitions = new[]
    {
        new InstrumentDefinition
        {
            Key = "agilent-66332a",
            DisplayName = "Agilent 66332A DC Power Supply",
            SupportsIdn = true,
            IdnMatch = idn => idn.Contains("66332A", StringComparison.OrdinalIgnoreCase),
            CreateDriver = (transport, pad) => new Agilent66332A(transport, pad),
            DriverType = typeof(Agilent66332A),
            Catalog = InstrumentCatalogs.ForAgilent66332A,
        },
        new InstrumentDefinition
        {
            Key = "sorensen-dlm-20-30",
            DisplayName = "Sorensen DLM20-30 DC Power Supply",
            SupportsIdn = true,
            IdnMatch = SorensenDlm2030.MatchesIdn,
            CreateDriver = (transport, pad) => new SorensenDlm2030(transport, pad),
            DriverType = typeof(SorensenDlm2030),
            Catalog = InstrumentCatalogs.ForSorensenDlm(20, 30),
        },
        new InstrumentDefinition
        {
            Key = "hp-6060b",
            DisplayName = "HP 6060B/6063B DC Electronic Load",
            SupportsIdn = true,
            IdnMatch = Hp6060B.MatchesIdn,
            DisplayNameForIdn = idn => LoadLimits.FromIdn(idn) is { } load ? $"HP {load.Model} DC Electronic Load" : null,
            CreateDriver = (transport, pad) => new Hp6060B(transport, pad),
            DriverType = typeof(Hp6060B),
            Catalog = InstrumentCatalogs.ForHp6060B,
        },
        new InstrumentDefinition
        {
            Key = "keithley-2420",
            DisplayName = "Keithley 2420 SourceMeter",
            SupportsIdn = true,
            IdnMatch = Keithley2420.MatchesIdn,
            CreateDriver = (transport, pad) => new Keithley2420(transport, pad),
            DriverType = typeof(Keithley2420),
            Catalog = InstrumentCatalogs.ForKeithley2420,
        },
        new InstrumentDefinition
        {
            Key = "hp-3478a",
            DisplayName = "HP 3478A Digital Multimeter",
            SupportsIdn = false,
            CreateDriver = (transport, pad) => new Hp3478A(transport, pad),
            DriverType = typeof(Hp3478A),
            Catalog = InstrumentCatalogs.ForHp3478A,
        },
        new InstrumentDefinition
        {
            Key = "keithley-199",
            DisplayName = "Keithley 199 System DMM",
            SupportsIdn = false,
            CreateDriver = (transport, pad) => new Keithley199(transport, pad),
            DriverType = typeof(Keithley199),
            Catalog = InstrumentCatalogs.ForKeithley199,
        },
        new InstrumentDefinition
        {
            Key = "fluke-45",
            DisplayName = "Fluke 45 Dual Display Multimeter",
            SupportsIdn = true,
            IdnMatch = Fluke45.MatchesIdn,
            CreateDriver = (transport, pad) => new Fluke45(transport, pad),
            DriverType = typeof(Fluke45),
            Catalog = InstrumentCatalogs.ForFluke45,
        },
        new InstrumentDefinition
        {
            Key = "agilent-34401a",
            DisplayName = "Agilent 34401A Multimeter",
            SupportsIdn = true,
            IdnMatch = Agilent34401A.MatchesIdn,
            CreateDriver = (transport, pad) => new Agilent34401A(transport, pad),
            DriverType = typeof(Agilent34401A),
            Catalog = InstrumentCatalogs.ForAgilent34401A,
        },
        new InstrumentDefinition
        {
            Key = "keithley-2001",
            DisplayName = "Keithley 2001 Multimeter",
            SupportsIdn = true,
            IdnMatch = Keithley2001.MatchesIdn,
            CreateDriver = (transport, pad) => new Keithley2001(transport, pad),
            DriverType = typeof(Keithley2001),
            Catalog = InstrumentCatalogs.ForKeithley2001,
        },
        new InstrumentDefinition
        {
            Key = "keithley-2002",
            DisplayName = "Keithley 2002 Multimeter",
            SupportsIdn = true,
            IdnMatch = Keithley2002.MatchesIdn,
            CreateDriver = (transport, pad) => new Keithley2002(transport, pad),
            DriverType = typeof(Keithley2002),
            Catalog = InstrumentCatalogs.ForKeithley2002,
        },
        new InstrumentDefinition
        {
            Key = "keithley-2700",
            DisplayName = "Keithley 2700 Multimeter/Data Acquisition System",
            SupportsIdn = true,
            IdnMatch = Keithley2700.MatchesIdn,
            CreateDriver = (transport, pad) => new Keithley2700(transport, pad),
            DriverType = typeof(Keithley2700),
            Catalog = InstrumentCatalogs.ForKeithley2700,
        },
        new InstrumentDefinition
        {
            Key = "edc-522",
            DisplayName = "Krohn-Hite 522 DC Voltage Standard",
            SupportsIdn = true,
            IdQuery = Edc522.IdQuery,
            IdnMatch = Edc522.MatchesIdn,
            CreateDriver = (transport, pad) => new Edc522(transport, pad),
            DriverType = typeof(Edc522),
            Catalog = InstrumentCatalogs.ForEdc522,
        },
        new InstrumentDefinition
        {
            Key = "edc-522-1v",
            DisplayName = "Krohn-Hite 522 DC Voltage Standard (1 V option)",
            SupportsIdn = true,
            IdQuery = Edc522.IdQuery,
            IdnMatch = Edc522.MatchesIdn,
            CreateDriver = (transport, pad) => new Edc522OneVolt(transport, pad),
            DriverType = typeof(Edc522OneVolt),
            Catalog = InstrumentCatalogs.ForEdc522OneVolt,
        },
    };

    // The definition of a driver's instrument.
    public static InstrumentDefinition? FindByDriver(IInstrumentDriver driver) =>
        Definitions.FirstOrDefault(d => d.DriverType == driver.GetType());

    public static InstrumentDefinition? FindByKey(string key) =>
        Definitions.FirstOrDefault(d => d.Key == key);

    // A *IDN? answer's instrument.
    public static InstrumentDefinition? MatchIdn(string idn) =>
        Definitions.FirstOrDefault(d => d.UsesStandardIdn && d.IdnMatch?.Invoke(idn) == true);
}
