namespace NetGpib.Web.Components.Instruments;

// The latest reading of a card, shared between the instrument's control surface (which
// produces it) and the compact readout in the card header (shown while collapsed). Event
// based so a new reading only re-renders the tiny header readout, not the whole card.
public sealed class LiveReading
{
    public string? Text { get; private set; }
    public bool Fault { get; private set; }
    public bool Running { get; private set; }

    // Reading count, for the header's activity ring.
    public long Tick { get; private set; }

    public event Action? Changed;

    public void Publish(string text, long tick, bool fault = false)
    {
        Text = text;
        Fault = fault;
        Tick = tick;
        Changed?.Invoke();
    }

    public void SetRunning(bool running)
    {
        Running = running;
        Changed?.Invoke();
    }
}
