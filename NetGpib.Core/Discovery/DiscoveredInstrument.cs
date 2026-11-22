namespace NetGpib.Core.Discovery;

public enum InstrumentStatus
{
    // No prior assignment and no successful *IDN? match.
    Unassigned,

    // No *IDN? support/response this session, but a prior manual (or earlier *IDN?-based)
    // assignment exists for this address. Unverified this session — the UI must call this
    // out, since instruments get moved between addresses.
    Assumed,

    // Matched a known instrument via a successful *IDN? this session.
    Identified,
}

public sealed class DiscoveredInstrument
{
    public required int Address { get; init; }
    public required InstrumentStatus Status { get; init; }
    public string? DefinitionKey { get; init; }
    public string? DisplayName { get; init; }
    public string? RawIdn { get; init; }
}
