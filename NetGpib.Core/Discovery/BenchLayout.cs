namespace NetGpib.Core.Discovery;

public sealed class BenchLayoutEntry
{
    // The card: its named instrument ("i:<id>"), or for one with no name its address ("a:125").
    // Older layouts have only Address, and are matched to the named instrument expected there.
    public string? Key { get; set; }
    public int Address { get; set; }
    public bool Collapsed { get; set; }
}

public sealed class BenchLayout
{
    public List<BenchLayoutEntry> Entries { get; set; } = new();
}
