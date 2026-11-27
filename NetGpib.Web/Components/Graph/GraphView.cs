namespace NetGpib.Web.Components.Graph;

// One browser session's view of the shared MeasurementLog: whether the graph is shown, which
// instruments are ticked, and which instrument cards are on the current page. Scoped (per
// circuit), so it survives navigating between pages but each tab has its own.
public sealed class GraphView
{
    private readonly HashSet<int> _present = new();

    public bool GraphVisible { get; set; }
    public HashSet<int> Plotted { get; } = new();

    // How much of the recording the graph shows: the last this-long, or null for all of it.
    // Only the view: every reading stays recorded.
    public TimeSpan? Window { get; set; }

    public event Action? Changed;

    public bool IsPresent(int address) => _present.Contains(address);

    public void SetPresent(int address, bool present)
    {
        if (present ? _present.Add(address) : _present.Remove(address))
            Changed?.Invoke();
    }
}
