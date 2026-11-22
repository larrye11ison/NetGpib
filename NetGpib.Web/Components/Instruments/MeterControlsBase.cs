using NetGpib.Core.Instruments;

namespace NetGpib.Web.Components.Instruments;

public abstract class MeterControlsBase : InstrumentControlsBase
{
    protected string? Reading;
    protected bool Overload;
    protected string? ReadError;
    protected bool Blip;

    protected abstract IMultimeter Meter { get; }

    // Display digit positions implied by the current resolution setting.
    protected abstract int SignificantDigits { get; }

    // Base unit for the selected function ("V", "A", "Ω"), or empty if not yet known.
    protected abstract string Unit { get; }

    protected void ToggleLive()
    {
        if (Reader.IsRunning)
        {
            StopLive();
            return;
        }

        ReadError = null;
        Live.SetRunning(true);
        Reader.Start(async ct =>
        {
            string text;
            bool overload;
            try
            {
                var value = await Meter.MeasureAsync();
                text = ReadingFormat.Fixed(value, SignificantDigits);
                overload = false;
            }
            catch (MultimeterOverloadException)
            {
                text = "OVLD";
                overload = true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                await InvokeAsync(() =>
                {
                    ReadError = $"Read failed: {ex.Message}";
                    StateHasChanged();
                });
                await Task.Delay(250, ct);
                return;
            }

            if (ct.IsCancellationRequested)
                return;

            await InvokeAsync(() =>
            {
                Reading = text;
                Overload = overload;
                ReadError = null;
                Blip = !Blip;
                Live.Publish(overload ? text : $"{text} {Unit}".TrimEnd(), overload);
                StateHasChanged();
            });
        });
    }
}
