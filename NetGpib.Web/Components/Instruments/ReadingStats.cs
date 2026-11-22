using System.Diagnostics;

namespace NetGpib.Web.Components.Instruments;

// Per-card reading counter: total count (drives the activity ring), a measured readings/s
// over a sliding window, and a UI refresh throttle. Acquisition itself is never throttled -
// every reading is counted - only how often the page is re-rendered, since a fast meter
// (e.g. 3478A at 3.5 digits) would otherwise push a render over SignalR for every reading,
// far faster than anyone can see.
//
// Only touched from the component's dispatcher (inside InvokeAsync), so no locking needed.
public sealed class ReadingStats
{
    private static readonly long Window = Stopwatch.Frequency * 2;
    private static readonly long MinRenderInterval = Stopwatch.Frequency / 20;

    private readonly Queue<long> _timestamps = new();
    private long _lastRender;

    public long Count { get; private set; }

    // Number of throttled UI updates. Drives the activity ring: stepping the ring by Count
    // instead would skip several segments per frame at high rates and could even alias to a
    // standstill (the wagon-wheel effect) - stepping once per displayed update can't.
    public long Frame { get; private set; }

    // Readings per second over the last ~2 s; null until there are two readings to time.
    public double? Rate { get; private set; }

    public void Record()
    {
        var now = Stopwatch.GetTimestamp();
        Count++;
        _timestamps.Enqueue(now);
        while (now - _timestamps.Peek() > Window)
            _timestamps.Dequeue();

        Rate = _timestamps.Count >= 2
            ? (_timestamps.Count - 1) / ((double)(now - _timestamps.Peek()) / Stopwatch.Frequency)
            : null;
    }

    // True at most ~20 times per second.
    public bool ShouldRender()
    {
        var now = Stopwatch.GetTimestamp();
        if (now - _lastRender < MinRenderInterval)
            return false;
        _lastRender = now;
        Frame++;
        return true;
    }

    public void Reset()
    {
        _timestamps.Clear();
        Rate = null;
    }

    public static string FormatRate(double? rate) => rate switch
    {
        null => "",
        >= 10 => $"{rate:F0}/s",
        _ => $"{rate:F1}/s",
    };
}
