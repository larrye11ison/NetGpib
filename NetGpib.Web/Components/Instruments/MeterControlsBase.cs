using NetGpib.Core.Instruments;

namespace NetGpib.Web.Components.Instruments;

public abstract class MeterControlsBase : InstrumentControlsBase
{
    protected string? Reading;
    protected bool Overload;
    protected string? ReadError;

    protected abstract IMultimeter Meter { get; }

    // Display digit positions implied by the current resolution setting.
    protected abstract int SignificantDigits { get; }

    // Base unit for the selected function ("V", "A", "Ω"), or empty if not yet known.
    protected abstract string Unit { get; }

    // Graph channel name: should change with the measurement function (e.g. "DC V", "AC V").
    protected abstract string PlotChannel { get; }

    protected void ToggleLive()
    {
        if (Reader.IsRunning)
        {
            StopLive();
            return;
        }

        ReadError = null;
        StartLive(async ct =>
        {
            string text;
            bool overload;
            double? value = null;
            try
            {
                value = await Meter.MeasureAsync();
                text = ReadingFormat.Fixed(value.Value, SignificantDigits);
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
                var hadError = ReadError is not null;
                Reading = text;
                Overload = overload;
                ReadError = null;
                Plot(PlotChannel, Unit, value);
                RecordReading(overload ? text : $"{text} {Unit}".TrimEnd(), overload);
                if (hadError)
                    StateHasChanged(); // make sure a cleared error disappears even if throttled
            });
        });
    }
}
