using Microsoft.AspNetCore.Components;
using NetGpib.Core.Instruments;
using NetGpib.Core.Instruments.Streaming;
using NetGpib.Web.Components.Graph;

namespace NetGpib.Web.Components.Instruments;

// Common plumbing for a per-instrument control surface rendered inside an InstrumentPanel.
public abstract class InstrumentControls : ComponentBase, IDisposable
{
    [Parameter, EditorRequired] public LiveReading Live { get; set; } = default!;

    // Device clear / raw command tools owned by the panel, rendered inside this surface's
    // "More settings" section so a card only ever has one disclosure.
    [Parameter] public RenderFragment? BusTools { get; set; }

    // Identify this card's readings in the graph.
    [Parameter] public int Address { get; set; }
    [Parameter] public string? InstrumentName { get; set; }

    // What its readings are recorded against (SourceKey): its named instrument, or its address.
    [Parameter] public string? Source { get; set; }

    [Inject] protected MeasurementLog Log { get; set; } = default!;
    [Inject] protected InstrumentStreams Streams { get; set; } = default!;

    protected readonly ReadingStats Stats = new();
    protected bool Busy;
    protected string? CommandError;

    // Why readings aren't arriving (from the stream), or null.
    protected string? StreamError;

    private InstrumentStream? _stream;
    private InstrumentStream.Lease? _lease;
    private Action<InstrumentReading>? _onReading;

    protected bool IsLive => _lease is not null;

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

    // Call from the reading handler after updating the reading fields. Every reading is
    // counted; the page is only re-rendered when the throttle allows (~20/s).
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
    // reading: the one this value came from (its time, so tabs showing the same instrument
    // record it once). raw: what the instrument sent, kept if the value looks like a glitch.
    protected void Plot(InstrumentReading reading, string channel, string unit, double? value, string? raw = null) =>
        Log.Record(Source ?? SourceKey.OfAddress(Address), Address, InstrumentName ?? $"{NetGpib.Core.Gpib.GpibAddress.Label(Address)}", channel, unit, reading.Time, value, raw);

    // Run button: the instrument measures continuously and pushes every reading (SRQ), shared
    // with anyone else watching it. onReading runs on the component's dispatcher.
    protected void StartStreaming(IInstrumentDriver driver, Action<InstrumentReading> onReading)
    {
        if (_lease is not null)
            return;

        var stream = Streams.For(driver);
        if (stream is null)
        {
            StreamError = "Readings from this instrument are already being streamed as a different instrument type.";
            return;
        }

        Stats.Reset();
        StreamError = stream.Error;
        _stream = stream;
        _onReading = onReading;
        stream.Reading += OnStreamReading;
        stream.StateChanged += OnStreamStateChanged;
        _lease = stream.Run();
        Live.SetRunning(true);
    }

    protected void StopStreaming()
    {
        if (_stream is { } stream)
        {
            stream.Reading -= OnStreamReading;
            stream.StateChanged -= OnStreamStateChanged;
        }
        _lease?.Dispose();
        _lease = null;
        _stream = null;
        _onReading = null;
        StreamError = null;
        Live.SetRunning(false);
    }

    private void OnStreamReading(InstrumentReading reading)
    {
        var handler = _onReading;
        if (handler is null)
            return;
        _ = InvokeAsync(() =>
        {
            if (_lease is null)
                return;
            var hadError = StreamError is not null;
            StreamError = null;
            handler(reading);
            if (hadError)
                StateHasChanged(); // make sure a cleared error disappears even if throttled
        });
    }

    private void OnStreamStateChanged()
    {
        var error = _stream?.Error;
        _ = InvokeAsync(() =>
        {
            if (_lease is null || StreamError == error)
                return;
            StreamError = error;
            StateHasChanged();
        });
    }

    public virtual void Dispose() => StopStreaming();
}
