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
    };

    public static InstrumentDefinition? FindByKey(string key) =>
        Definitions.FirstOrDefault(d => d.Key == key);

    public static InstrumentDefinition? MatchIdn(string idn) =>
        Definitions.FirstOrDefault(d => d.SupportsIdn && d.IdnMatch?.Invoke(idn) == true);
}
