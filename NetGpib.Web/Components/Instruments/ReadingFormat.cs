using System.Globalization;

namespace NetGpib.Web.Components.Instruments;

public static class ReadingFormat
{
    // Fixed-decimal-places formatting (not "G" format) so trailing zeros are always shown -
    // otherwise the displayed digit count visibly changes from one reading to the next
    // whenever a value happens to round to fewer significant figures.
    //
    // "N.5 digit" DMM convention: total digit positions = N + 1. Integer digits are clamped
    // to a minimum of 0: a real fixed-width display doesn't keep adding decimal places the
    // smaller the value gets (that's strict significant-figure counting, not what a DMM does).
    public static string Fixed(double value, int significantDigits)
    {
        var integerDigits = value == 0 ? 1 : Math.Max((int)Math.Floor(Math.Log10(Math.Abs(value))) + 1, 0);
        var decimalPlaces = Math.Max(significantDigits - integerDigits, 0);
        return value.ToString($"F{decimalPlaces}", CultureInfo.InvariantCulture);
    }
}
