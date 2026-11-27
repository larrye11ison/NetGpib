using NetGpib.Core.Instruments;
using NetGpib.Core.Instruments.Streaming;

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

    // How a reading is shown: by default to the resolution setting's digit count.
    protected virtual string FormatValue(InstrumentReading reading, double value) =>
        ReadingFormat.Fixed(value, SignificantDigits);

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
            var text = value is { } v ? FormatValue(reading, v) : "OVLD";
            Reading = text;
            Overload = value is null;
            Plot(reading, PlotChannel, Unit, value, reading.Find("reading")?.Raw);
            RecordReading(Overload ? text : $"{text} {Unit}".TrimEnd(), Overload);
        });
    }
}
