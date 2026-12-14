using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Catalog;

namespace NetGpib.Core.Instruments;

public sealed class InstrumentDefinition
{
    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    public required bool SupportsIdn { get; init; }
    public Func<string, bool>? IdnMatch { get; init; }

    // For a definition that covers several models (the HP 6060B/6063B): the name of the one that
    // answered this *IDN? reply, or null for DisplayName.
    public Func<string, string?>? DisplayNameForIdn { get; init; }

    // The instrument's name, from its *IDN? reply where there's one.
    public string DisplayNameFor(string? idn) => idn is not null && DisplayNameForIdn?.Invoke(idn) is { } name ? name : DisplayName;

    // What it answers with its identity (checked with IdnMatch). Instruments that only know
    // something other than *IDN? are asked this instead, and never sent *IDN? once assigned.
    public string IdQuery { get; init; } = "*IDN?";

    public bool UsesStandardIdn => SupportsIdn && IdQuery == "*IDN?";
    public required Func<GpibTransport, int, IInstrumentDriver> CreateDriver { get; init; }

    // The driver's class, so a programme can tell what an instrument can do (e.g. "is it a
    // power supply?") without creating one.
    public required Type DriverType { get; init; }

    // Commands and measurements a programme can use.
    public InstrumentCatalog Catalog { get; init; } = InstrumentCatalog.Empty;

    // "Agilent 66332A DC Power Supply" -> "Agilent 66332A": brand and model.
    public string ShortName => string.Join(' ', DisplayName.Split(' ').Take(2));

    // "Keithley 2001 Multimeter" -> "2001": the model alone, for naming it in results.
    public string Model => DisplayName.Split(' ').ElementAtOrDefault(1) ?? DisplayName;
}
