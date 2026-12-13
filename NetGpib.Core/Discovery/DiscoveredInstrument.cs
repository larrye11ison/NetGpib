namespace NetGpib.Core.Discovery;

// What model is at an address.
public enum InstrumentStatus
{
    // No saved instrument expected here and no successful *IDN? match.
    Unassigned,

    // Didn't identify itself (no *IDN?, or no answer), but an instrument of a known model is
    // expected at this GPIB address (InstrumentBook), so it's taken to be that model.
    Assumed,

    // Matched a known model by its *IDN? (or own identity query) just now.
    Identified,
}

// Which of the user's named instruments (InstrumentBook) it is.
public enum InstrumentMatch
{
    // None of them: no named instrument of this model is expected at this GPIB address.
    Unnamed,

    // The one of this model expected at this GPIB address, but nobody has said it's that one
    // (instruments without a serial number can't tell us). Shown as Unconfirmed.
    Likely,

    // More than one named instrument of this model is expected at this address.
    Ambiguous,

    // The user confirmed it's this one, here, and it hasn't gone away since.
    Confirmed,

    // Its *IDN? serial number says so.
    BySerial,
}

public sealed record DiscoveredInstrument
{
    public required int Address { get; init; }
    public required InstrumentStatus Status { get; init; }
    public string? DefinitionKey { get; init; }
    public string? DisplayName { get; init; }
    public string? RawIdn { get; init; }

    // The serial number it reported (null when it reports none, or "0").
    public string? Serial { get; init; }

    public InstrumentMatch Match { get; init; }

    // The named instrument it is (or likely is): set for Likely, Confirmed and BySerial.
    public Guid? InstrumentId { get; init; }
    public string? Nickname { get; init; }

    // Ambiguous: the named instruments it could be.
    public IReadOnlyList<Guid> Candidates { get; init; } = [];

    // Settled: no need to ask the user which instrument this is.
    public bool IsSure => Match is InstrumentMatch.Confirmed or InstrumentMatch.BySerial;

    // The nickname, or the model when it has none yet.
    public string Name => Nickname ?? DisplayName ?? "Unknown instrument";
}
