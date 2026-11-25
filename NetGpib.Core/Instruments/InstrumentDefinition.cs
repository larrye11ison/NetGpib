using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Catalog;

namespace NetGpib.Core.Instruments;

public sealed class InstrumentDefinition
{
    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    public required bool SupportsIdn { get; init; }
    public Func<string, bool>? IdnMatch { get; init; }
    public required Func<GpibTransport, int, IInstrumentDriver> CreateDriver { get; init; }

    // The driver's class, so a programme can tell what an instrument can do (e.g. "is it a
    // power supply?") without creating one.
    public required Type DriverType { get; init; }

    // Commands and measurements a programme can use.
    public InstrumentCatalog Catalog { get; init; } = InstrumentCatalog.Empty;

    // "Agilent 66332A DC Power Supply" -> "Agilent 66332A": brand and model.
    public string ShortName => string.Join(' ', DisplayName.Split(' ').Take(2));
}
