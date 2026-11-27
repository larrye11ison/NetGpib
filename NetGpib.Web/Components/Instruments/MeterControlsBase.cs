using NetGpib.Core.Instruments;

namespace NetGpib.Web.Components.Instruments;

public abstract class MeterControlsBase : InstrumentControlsBase
{
    protected string? Reading;
    protected bool Overload;

    protected abstract IMultimeter Meter { get; }

    // Display digit positions implied by the current resolution setting.
    protected abstract int SignificantDigits { get; }

    // Base unit for the selected function ("V", "A", "Ω"), or empty if not yet known.
    protected abstract string Unit { get; }

    // Graph channel name: should change with the measurement function (e.g. "DC V", "AC V").
    protected abstract string PlotChannel { get; }

    // Shown under the readout.
    protected string? ReadError => StreamError;

    protected void ToggleLive()
    {
        if (IsLive)
        {
            StopStreaming();
            return;
        }

        StartStreaming(Meter, reading =>
        {
            var value = reading.Find("reading")?.Value;
            var text = value is { } v ? ReadingFormat.Fixed(v, SignificantDigits) : "OVLD";
            Reading = text;
            Overload = value is null;
            Plot(PlotChannel, Unit, value);
            RecordReading(Overload ? text : $"{text} {Unit}".TrimEnd(), Overload);
        });
    }
}
