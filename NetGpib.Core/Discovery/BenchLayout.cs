namespace NetGpib.Core.Discovery;

public sealed class BenchLayoutEntry
{
    public int Address { get; set; }
    public bool Collapsed { get; set; }
}

public sealed class BenchLayout
{
    public List<BenchLayoutEntry> Entries { get; set; } = new();
}
