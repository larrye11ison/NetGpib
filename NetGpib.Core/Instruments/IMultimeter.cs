using System.Globalization;
using System.Text.RegularExpressions;

namespace NetGpib.Core.Instruments;

public enum MultimeterFunction
{
    DcVoltage,
    AcVoltage,
    DcCurrent,
    AcCurrent,
    Resistance,
}

// How much a programme wants to trade speed for quiet readings. Each meter decides what that
// means for it (integration time, digital filter, rate).
public enum MeasurementCare
{
    Quick,
    Standard,
    Best,
}

// A fixed range by its full scale (as the meter names it: 0.2 for "200 mV").
public readonly record struct MeterRange(double FullScale, string Label)
{
    private static readonly Regex LabelPattern = new(@"^\s*([\d.]+)\s*([pnµumkMG]?)", RegexOptions.Compiled);

    // The listed range a range query's answer corresponds to, if any.
    public static MeterRange? Match(IEnumerable<MeterRange> ranges, double fullScale) =>
        ranges.Cast<MeterRange?>().FirstOrDefault(r => Math.Abs(Math.Log10(r!.Value.FullScale / fullScale)) < 0.1);

    // "300 mV" -> 0.3, "3 kΩ" -> 3000, "10 A" -> 10: for the meters whose ranges are codes.
    public static MeterRange FromLabel(string label)
    {
        var m = LabelPattern.Match(label);
        if (!m.Success)
            throw new FormatException($"Not a range label: '{label}'");
        var number = double.Parse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
        var scale = m.Groups[2].Value switch
        {
            "p" => 1e-12,
            "n" => 1e-9,
            "µ" or "u" => 1e-6,
            "m" => 1e-3,
            "k" => 1e3,
            "M" => 1e6,
            "G" => 1e9,
            _ => 1,
        };
        return new MeterRange(number * scale, label);
    }

    // The step of a display with this many digit positions, counted from the leading digit of
    // the full scale: 7 positions on 10 V (10.00000) is 10 µV, on 200 mV (199.9999) 0.1 µV.
    public static double Step(double fullScale, int positions) =>
        Math.Pow(10, Math.Floor(Math.Log10(fullScale) + 1e-9) + 1 - positions);
}

// A published accuracy spec for one range: ±(PpmOfReading × reading + PpmOfRange × full scale),
// over Period since calibration (e.g. "1-year").
public readonly record struct MeterAccuracy(double PpmOfReading, double PpmOfRange, string Period)
{
    // In the reading's unit. extraPpmOfReading: an allowance on top (time since calibration).
    public double Tolerance(double reading, double fullScale, double extraPpmOfReading = 0) =>
        ((PpmOfReading + extraPpmOfReading) * Math.Abs(reading) + PpmOfRange * fullScale) / 1e6;

    // Accuracy as ±(% of reading + counts), with counts of the given step: the way the
    // 5½-digit meters' manuals give it.
    public static MeterAccuracy FromCounts(double percentOfReading, int counts, double step, double fullScale, string period) =>
        new(percentOfReading * 1e4, counts * step / fullScale * 1e6, period);
}

// What a programme can do with any multimeter, without knowing which one it is.
public interface IMultimeter : IInstrumentDriver
{
    Task SetFunctionAsync(MultimeterFunction function);

    Task<double> MeasureAsync();

    // The fixed ranges for a function, smallest first.
    IReadOnlyList<MeterRange> Ranges(MultimeterFunction function);

    // How far past full scale a range reads (1.2 = 120 %), for choosing the range for a value.
    double OverRange { get; }

    // For the function the meter is on (set it first: on some meters a range code means
    // different things in different functions).
    Task SetRangeAsync(MultimeterFunction function, double fullScale);

    Task SetAutoRangeAsync(MultimeterFunction function);

    // Selects the function and sets the meter up for careful readings: integration time,
    // filter, autozero, input impedance, digits - whatever the meter has. Returns what it did,
    // for the run log.
    Task<string> PrepareForPrecisionAsync(MultimeterFunction function, MeasurementCare care);

    // The smallest step a reading shows on this range, as PrepareForPrecisionAsync left it.
    double Resolution(MultimeterFunction function, double fullScale, MeasurementCare care);

    // The meter's published DC volts accuracy on this range.
    MeterAccuracy DcVoltsAccuracy(double fullScale);
}

public static class MultimeterExtensions
{
    // The smallest range that holds this value (with a little margin below the over-range
    // limit), or the largest.
    public static double RangeFor(this IMultimeter meter, MultimeterFunction function, double value)
    {
        var ranges = meter.Ranges(function);
        var limit = meter.OverRange - 0.01;
        return ranges.Select(r => r.FullScale).FirstOrDefault(fs => Math.Abs(value) <= fs * limit, ranges[^1].FullScale);
    }

    // The next range up from this one, or null at the top.
    public static double? RangeAbove(this IMultimeter meter, MultimeterFunction function, double fullScale) =>
        meter.Ranges(function).Select(r => (double?)r.FullScale).FirstOrDefault(fs => fs > fullScale * 1.01);

    public static string RangeLabel(this IMultimeter meter, MultimeterFunction function, double fullScale) =>
        MeterRange.Match(meter.Ranges(function), fullScale)?.Label
        ?? fullScale.ToString("0.###", CultureInfo.InvariantCulture);
}

// Thrown by IMultimeter.MeasureAsync() implementations when the input is overloaded for the
// current function/range - a shared concept across multimeter drivers, not instrument-specific.
public sealed class MultimeterOverloadException : Exception
{
    public MultimeterOverloadException() : base("Input overloaded for the current function/range.")
    {
    }
}
