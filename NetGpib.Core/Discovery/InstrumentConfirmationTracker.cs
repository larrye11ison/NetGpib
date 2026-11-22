namespace NetGpib.Core.Discovery;

// Tracks which addresses the user has explicitly confirmed as correct during this app run.
// Intentionally in-memory and not persisted: a restart means instruments could have been
// moved, so confirmation should be re-asked next time, consistent with how "Assumed" itself
// is derived fresh on every scan. Shared across all pages/circuits (registered as a singleton)
// so confirming on one page is reflected everywhere, not just the page that did the confirming.
public sealed class InstrumentConfirmationTracker
{
    private readonly HashSet<int> _confirmed = new();
    private readonly object _lock = new();

    public void Confirm(int address)
    {
        lock (_lock)
        {
            _confirmed.Add(address);
        }
    }

    public bool IsConfirmed(int address)
    {
        lock (_lock)
        {
            return _confirmed.Contains(address);
        }
    }
}
