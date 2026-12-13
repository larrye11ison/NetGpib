namespace NetGpib.Web.Components.Graph;

// One browser session's view of the shared MeasurementLog: whether the graph is shown, which
// instruments are ticked, and which instrument cards are on the current page. Scoped (per
// circuit), so it survives navigating between pages but each tab has its own.
public sealed class GraphView
{
    private readonly HashSet<string> _present = new();

    public bool GraphVisible { get; set; }
    // Sources (SourceKey) whose readings are plotted.
    public HashSet<string> Plotted { get; } = new();

    // How much of the recording the graph shows: the last this-long, or null for all of it.
    // Only the view: every reading stays recorded.
    public TimeSpan? Window { get; set; }

    public event Action? Changed;

    public bool IsPresent(string source) => _present.Contains(source);

    public void SetPresent(string source, bool present)
    {
        if (present ? _present.Add(source) : _present.Remove(source))
            Changed?.Invoke();
    }
}
