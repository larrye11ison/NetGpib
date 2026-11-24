using Microsoft.AspNetCore.Components;
using NetGpib.Web.Components.Graph;

namespace NetGpib.Web.Components.Instruments;

// Common plumbing for a per-instrument control surface rendered inside an InstrumentPanel.
public abstract class InstrumentControlsBase : ComponentBase, IDisposable
{
    [Parameter, EditorRequired] public LiveReading Live { get; set; } = default!;

    // Device clear / raw command tools owned by the panel, rendered inside this surface's
    // "More settings" section so a card only ever has one disclosure.
    [Parameter] public RenderFragment? BusTools { get; set; }

    // Identify this card's readings in the graph.
    [Parameter] public int Address { get; set; }
    [Parameter] public string? InstrumentName { get; set; }

    [Inject] protected MeasurementLog Log { get; set; } = default!;

    protected readonly ContinuousReader Reader = new();
    protected readonly ReadingStats Stats = new();
    protected bool Busy;
    protected string? CommandError;

    protected bool IsLive => Reader.IsRunning;

    // Runs a GPIB command from a UI action: never lets an exception escape (which would tear
    // down the Blazor circuit), and only applies the UI state change once the command
    // succeeded, so highlighted buttons reflect what was actually sent to the instrument.
    protected async Task RunCommandAsync(Func<Task> action, Action? onSuccess = null)
    {
        Busy = true;
        CommandError = null;
        try
        {
            await action();
            onSuccess?.Invoke();
        }
        catch (Exception ex)
        {
            CommandError = ex.Message;
        }
        finally
        {
            Busy = false;
        }
    }

    // Call from inside InvokeAsync after updating the reading fields. Every reading is counted;
    // the page is only re-rendered when the throttle allows (~20/s).
    protected void RecordReading(string compactText, bool fault = false)
    {
        Stats.Record();
        if (!Stats.ShouldRender())
            return;

        Live.Publish(compactText, Stats.Frame, fault);
        StateHasChanged();
    }

    // Records one channel's reading for the graph (every reading, unthrottled). value null =
    // no number this time (overload etc.), drawn as a gap. Channel names should change with
    // the measurement function ("DC V" vs "AC V") so different quantities never share a line.
    protected void Plot(string channel, string unit, double? value) =>
        Log.Record(Address, InstrumentName ?? $"GPIB {Address}", channel, unit, value);

    protected void StartLive(Func<CancellationToken, Task> iteration)
    {
        Stats.Reset();
        Live.SetRunning(true);
        Reader.Start(iteration);
    }

    protected void StopLive()
    {
        Reader.Stop();
        Live.SetRunning(false);
    }

    public virtual void Dispose() => Reader.Stop();
}
