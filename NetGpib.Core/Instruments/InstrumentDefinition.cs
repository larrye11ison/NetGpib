using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments;

public sealed class InstrumentDefinition
{
    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    public required bool SupportsIdn { get; init; }
    public Func<string, bool>? IdnMatch { get; init; }
    public required Func<GpibTransport, int, IInstrumentDriver> CreateDriver { get; init; }
}
