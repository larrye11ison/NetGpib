using Microsoft.AspNetCore.Components;

namespace NetGpib.Web.Components.Instruments;

// Common plumbing for a per-instrument control surface rendered inside an InstrumentPanel.
public abstract class InstrumentControlsBase : ComponentBase, IDisposable
{
    [Parameter, EditorRequired] public LiveReading Live { get; set; } = default!;

    // Device clear / raw command tools owned by the panel, rendered inside this surface's
    // "More settings" section so a card only ever has one disclosure.
    [Parameter] public RenderFragment? BusTools { get; set; }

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
