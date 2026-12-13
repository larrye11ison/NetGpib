using NetGpib.Core.Discovery;

namespace NetGpib.Web.Components.Graph;

// What readings are recorded against: the named instrument ("i:<id>"), so its history follows
// it from adapter to adapter, or for an instrument with no name, its address ("a:125").
public static class SourceKey
{
    public static string For(DiscoveredInstrument found) =>
        found.InstrumentId is { } id ? Of(id) : OfAddress(found.Address);

    public static string Of(Guid instrument) => $"i:{instrument:N}";

    public static string OfAddress(int address) => $"a:{address}";

    // Something recorded at an address before instruments had names: the named instrument
    // expected at that GPIB address, picked by the name it was recorded under ("Agilent 34401A",
    // or a name) when there's more than one; else the address.
    public static string ForLegacy(InstrumentBook book, int address, string name)
    {
        var candidates = book.AtPad(NetGpib.Core.Gpib.GpibAddress.PadOf(address));
        var match = candidates.FirstOrDefault(r => r.Confirmed?.Address == address && (r.Nickname == name || r.Definition?.DisplayName == name))
            ?? candidates.FirstOrDefault(r => string.Equals(r.Nickname, name, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(r => r.Definition?.DisplayName == name)
            ?? (candidates.Count == 1 ? candidates[0] : null);
        return match is null ? OfAddress(address) : Of(match.Id);
    }

    // A source's name now: its named instrument's (which may have been renamed since), or fallback.
    public static string NameOf(string source, string fallback) =>
        InstrumentOf(source) is { } id && InstrumentBook.Current?.Find(id) is { } record ? record.Nickname : fallback;

    public static Guid? InstrumentOf(string source) =>
        source.StartsWith("i:", StringComparison.Ordinal) && Guid.TryParse(source.AsSpan(2), out var id) ? id : null;
}
