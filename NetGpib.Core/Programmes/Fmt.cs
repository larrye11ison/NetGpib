using System.Globalization;

namespace NetGpib.Core.Programmes;

// Readable values for status lines and summaries.
public static class Fmt
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Volts(double? v) => v is { } x ? x.ToString("0.0000", Inv) + " V" : "— V";

    public static string Amps(double? a) => a switch
    {
        null => "— A",
        { } x when Math.Abs(x) < 1 => (x * 1000).ToString("0.00", Inv) + " mA",
        { } x => x.ToString("0.0000", Inv) + " A",
    };

    public static string AmpHours(double ah) => Math.Abs(ah) < 1
        ? (ah * 1000).ToString("0.0", Inv) + " mAh"
        : ah.ToString("0.0000", Inv) + " Ah";

    public static string WattHours(double wh) => Math.Abs(wh) < 1
        ? (wh * 1000).ToString("0.0", Inv) + " mWh"
        : wh.ToString("0.0000", Inv) + " Wh";

    // Any reading with an SI prefix and 6 significant digits, e.g. "398.214 mA".
    public static string Value(double? v, string unit)
    {
        if (v is not { } x)
            return "—";
        (double Factor, string Prefix)[] prefixes = [(1e9, "G"), (1e6, "M"), (1e3, "k"), (1, ""), (1e-3, "m"), (1e-6, "µ"), (1e-9, "n")];
        var magnitude = Math.Abs(x);
        var (factor, prefix) = magnitude == 0 ? (1.0, "") : prefixes.FirstOrDefault(p => magnitude >= p.Factor * 0.9995, prefixes[^1]);
        return (x / factor).ToString("G6", Inv) + " " + prefix + unit;
    }

    public static string Duration(TimeSpan t) =>
        $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";
}
