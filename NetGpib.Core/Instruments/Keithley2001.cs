using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments;

// Keithley 2001 (7½ digits) and 2002 (8½ digits) multimeters. Both speak SCPI with the same
// command set, so one driver serves both; they differ in resolution (and in a few ranges the
// common list in KeithleyDmmRanges leaves out). Written from the 2001/2002 manuals' SCPI
// command summaries (SENSe, INITiate, SYSTem:AZERo, FORMat); see KeithleyDmm for what they
// share with the 2700.
public sealed class Keithley2001 : KeithleyDmm
{
    public Keithley2001(GpibTransport transport, int address) : base(transport, address)
    {
    }

    public override int MaxDigits => 8;

    public static bool MatchesIdn(string idn) => idn.Contains("MODEL 2001", StringComparison.OrdinalIgnoreCase);

    // DC volts, 2-year spec (ppm of reading + ppm of range), by range full scale, from the
    // DCV accuracy table in the 2001 repair manual.
    public static MeterAccuracy Spec(double fullScale) => fullScale switch
    {
        <= 0.25 => new(50, 6, "2-year"),
        <= 2.5 => new(32, 2, "2-year"),
        <= 25 => new(32, 4, "2-year"),
        <= 250 => new(52, 3, "2-year"),
        _ => new(55, 6, "2-year"),
    };

    public override MeterAccuracy DcVoltsAccuracy(double fullScale) => Spec(fullScale);
}

public sealed class Keithley2002 : KeithleyDmm
{
    public Keithley2002(GpibTransport transport, int address) : base(transport, address)
    {
    }

    public override int MaxDigits => 9;

    public static bool MatchesIdn(string idn) => idn.Contains("MODEL 2002", StringComparison.OrdinalIgnoreCase);

    // DC volts, 1-year absolute spec (ppm of reading + ppm of range), by range full scale, from
    // Keithley's SPEC-2002 Rev. I: the "normal accuracy" relative figures (1 PLC, normal
    // autozero, filter off - what PrepareForPrecisionAsync's settings are at least as good as;
    // the tighter "enhanced" table needs synchronous autozero, which it doesn't set) plus the
    // factory calibration uncertainty (3.2 ppm on 200 mV and 2 V, 2.6 ppm above). The 1000 V
    // range carries the worst case of its extra 20 ppm × (V/1000 V)² above 200 V.
    public override MeterAccuracy DcVoltsAccuracy(double fullScale) => fullScale switch
    {
        <= 0.25 => new(22.2, 12, "1-year"),
        <= 2.5 => new(13.2, 1.2, "1-year"),
        <= 25 => new(14.6, 0.4, "1-year"),
        <= 250 => new(24.6, 2.8, "1-year"),
        _ => new(44.6, 0.7, "1-year"),
    };
}
