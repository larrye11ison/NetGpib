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
        },
        new InstrumentDefinition
        {
            Key = "hp-3478a",
            DisplayName = "HP 3478A Digital Multimeter",
            SupportsIdn = false,
            CreateDriver = (transport, pad) => new Hp3478A(transport, pad),
        },
        new InstrumentDefinition
        {
            Key = "keithley-199",
            DisplayName = "Keithley 199 System DMM",
            SupportsIdn = false,
            CreateDriver = (transport, pad) => new Keithley199(transport, pad),
        },
        new InstrumentDefinition
        {
            Key = "fluke-45",
            DisplayName = "Fluke 45 Dual Display Multimeter",
            SupportsIdn = true,
            IdnMatch = Fluke45.MatchesIdn,
            CreateDriver = (transport, pad) => new Fluke45(transport, pad),
        },
    };

    public static InstrumentDefinition? FindByKey(string key) =>
        Definitions.FirstOrDefault(d => d.Key == key);

    public static InstrumentDefinition? MatchIdn(string idn) =>
        Definitions.FirstOrDefault(d => d.SupportsIdn && d.IdnMatch?.Invoke(idn) == true);
}
