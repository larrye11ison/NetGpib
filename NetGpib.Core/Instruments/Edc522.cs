using System.Globalization;
using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments;

// Krohn-Hite / EDC 522 programmable DC voltage and current standard. Command set from the
// 522 operator manual, section 3.4 (IEEE 488):
//
//   - The output is programmed with one 8-character string, sent with EOI on the last byte
//     (CR LF or LF also end it):  polarity, six magnitude digits, range.
//       polarity  "+", "-", or "0" for crowbar (output shorted to zero)
//       digits    most significant first, each 0-9, or "J" for 10 - so a range goes to
//                 111.111 0 % of its nominal value (e.g. 11.111 10 V on 10 V)
//       range     0 = 100 mV, 1 = 10 V, 2 = 100 V, 3 = 1000 V (option module), 4 = 10 mA,
//                 5 = 100 mA
//   - It's a "limited talker": send "ID?", "B" (the last 8 bytes it was sent) or "?" (what's
//     wrong), then read the answer.
//   - It asserts SRQ when something goes wrong (a bad string, an overload); "?" reads the
//     problem and clears the SRQ. An SRQ left standing would slow down every instrument
//     that pushes its readings, so every exchange here ends with "?".
//   - On an overload it crowbars itself to zero until it's sent a new setting.
//   - Only listens when its front-panel switch is on REMOTE; LOCAL overrides the bus. No
//     *IDN? (anything it doesn't understand is a DATA ERROR) and no device clear (DC0).
public enum Edc522Range
{
    Millivolts100 = 0,
    Volts10 = 1,
    Volts100 = 2,
    Volts1000 = 3,
    Milliamps10 = 4,
    Milliamps100 = 5,
}

public static class Edc522Ranges
{
    public static readonly IReadOnlyList<Edc522Range> All =
    [
        Edc522Range.Millivolts100, Edc522Range.Volts10, Edc522Range.Volts100, Edc522Range.Volts1000,
        Edc522Range.Milliamps10, Edc522Range.Milliamps100,
    ];

    public static bool IsCurrent(this Edc522Range range) => range is Edc522Range.Milliamps10 or Edc522Range.Milliamps100;

    // Base unit: "V" or "A".
    public static string Unit(this Edc522Range range) => range.IsCurrent() ? "A" : "V";

    // Weight of the least significant digit, in V or A (1 ppm of the nominal range).
    public static double Step(this Edc522Range range) => range switch
    {
        Edc522Range.Millivolts100 => 1e-7,
        Edc522Range.Volts10 => 1e-5,
        Edc522Range.Volts100 => 1e-4,
        Edc522Range.Volts1000 => 1e-3,
        Edc522Range.Milliamps10 => 1e-8,
        _ => 1e-7,
    };

    // Largest magnitude it can be set to: every digit at "J" (10).
    public const long MaxCounts = 1_111_110;
    public static double FullScale(this Edc522Range range) => MaxCounts * range.Step();

    public static string Label(this Edc522Range range) => range switch
    {
        Edc522Range.Millivolts100 => "100 mV",
        Edc522Range.Volts10 => "10 V",
        Edc522Range.Volts100 => "100 V",
        Edc522Range.Volts1000 => "1000 V",
        Edc522Range.Milliamps10 => "10 mA",
        _ => "100 mA",
    };

    // How a value on this range is shown: in the range's own unit (mV, V, mA) with the 1 ppm
    // resolution, e.g. 10 V -> "10.00000", 100 mV -> "100.0000".
    public static (double Scale, string Unit, int Decimals) Display(this Edc522Range range) => range switch
    {
        Edc522Range.Millivolts100 => (1e3, "mV", 4),
        Edc522Range.Volts10 => (1, "V", 5),
        Edc522Range.Volts100 => (1, "V", 4),
        Edc522Range.Volts1000 => (1, "V", 3),
        Edc522Range.Milliamps10 => (1e3, "mA", 5),
        _ => (1e3, "mA", 4),
    };

    public static string Format(this Edc522Range range, double value)
    {
        var (scale, unit, decimals) = range.Display();
        return (value * scale).ToString("F" + decimals, CultureInfo.InvariantCulture) + " " + unit;
    }

    // The smallest range that can be set to this value (V or A), or null if none can.
    public static Edc522Range? Fitting(double value, bool current)
    {
        var magnitude = Math.Abs(value);
        foreach (var range in All)
        {
            if (range.IsCurrent() != current || range == Edc522Range.Volts1000)
                continue;
            if (Math.Round(magnitude / range.Step()) <= MaxCounts)
                return range;
        }
        return null;
    }
}

// What the 522 is set to. Crowbar: output shorted to zero (Value is then what it will go back
// to); the 522 also crowbars itself after an overload.
public sealed record Edc522Setting(Edc522Range Range, double Value, bool Crowbar)
{
    // The 8-character string that programs it.
    public string ToCommand()
    {
        var step = Range.Step();
        var counts = (long)Math.Round(Math.Abs(Value) / step);
        if (counts > Edc522Ranges.MaxCounts)
            throw new ArgumentOutOfRangeException(nameof(Value),
                $"{Range.Format(Value)} is beyond the {Range.Label()} range (at most ±{Range.Format(Range.FullScale())}).");

        var polarity = Crowbar ? '0' : Value < 0 && counts > 0 ? '-' : '+';
        return polarity + EncodeDigits(counts) + (char)('0' + (int)Range);
    }

    // Six digits, most significant first, each 0-10 ("J" for 10). Ordinary decimal up to
    // 999 999; above that the top digits take 10s (1 000 000 = "J00000", 1 111 110 = "JJJJJJ").
    internal static string EncodeDigits(long counts)
    {
        var digits = new char[6];
        var remaining = counts;
        for (var i = 0; i < 6; i++)
        {
            var weight = (long)Math.Pow(10, 5 - i);
            var digit = Math.Min(10, remaining / weight);
            digits[i] = digit == 10 ? 'J' : (char)('0' + digit);
            remaining -= digit * weight;
        }
        if (remaining != 0)
            throw new ArgumentOutOfRangeException(nameof(counts));
        return new string(digits);
    }

    // Parses what "B" returns (the last string it was sent), or null if that wasn't a setting
    // (e.g. it was last sent something else).
    public static Edc522Setting? Parse(string text)
    {
        var s = text.Trim();
        if (s.Length < 8)
            return null;
        s = s[..8];
        if (s[0] is not ('+' or '-' or '0'))
            return null;
        long counts = 0;
        for (var i = 1; i <= 6; i++)
        {
            var c = char.ToUpperInvariant(s[i]);
            long digit = c == 'J' ? 10 : c is >= '0' and <= '9' ? c - '0' : -1;
            if (digit < 0)
                return null;
            counts = counts * 10 + digit;
        }
        if (s[7] is < '0' or > '5')
            return null;
        var range = (Edc522Range)(s[7] - '0');
        var value = counts * range.Step() * (s[0] == '-' ? -1 : 1);
        return new Edc522Setting(range, value, s[0] == '0');
    }
}

// The 522's answer to "?": "NOTHING WRONG", or one or more of DATA ERROR, NO 1000 VOLT MODULE
// INSTALLED, CURRENT OVERLOAD, OVERLOAD, NOT PROGRAMMED (since power-on).
public sealed record Edc522Status(string Text)
{
    public bool NothingWrong => Text.Contains("NOTHING WRONG", StringComparison.OrdinalIgnoreCase);
    public bool NotProgrammed => Text.Contains("NOT PROGRAMMED", StringComparison.OrdinalIgnoreCase);
    public bool Overload => Text.Contains("OVERLOAD", StringComparison.OrdinalIgnoreCase);

    // A real problem (not just "not programmed yet").
    public bool IsFault => !NothingWrong && !(NotProgrammed && Clean(Text) == "NOT PROGRAMMED");

    public override string ToString() => Clean(Text);

    private static string Clean(string text) =>
        string.Join(", ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}

public sealed class Edc522 : InstrumentDriverBase
{
    public const string IdQuery = "ID?";

    // What this app last set each 522 to, for when "B" doesn't give a setting back.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Edc522Setting> LastSent = new();

    public Edc522(GpibTransport transport, int address) : base(transport, address)
    {
    }

    // "ID?" answers "KROHN-HITE, 522, VER 2.10": the model only, like the other drivers.
    public static bool MatchesIdn(string idn)
    {
        var fields = idn.Split(',');
        return fields.Length >= 2 && fields[1].Trim() == "522";
    }

    public Task<string> IdentifyAsync() => QueryAsync(IdQuery);

    // What it was last set to (null if its last string wasn't a setting, e.g. since power-on),
    // and its status. Clears a standing SRQ.
    public Task<(Edc522Setting? Setting, Edc522Status Status)> GetStateAsync() =>
        ExchangeAsync("B", s =>
        {
            var setting = Edc522Setting.Parse(s.Query("B"));
            var status = new Edc522Status(s.Query("?"));
            if (setting is null && !status.NotProgrammed)
                setting = LastSent.GetValueOrDefault(Address);
            return (setting, status);
        });

    public Task<Edc522Status> GetStatusAsync() =>
        ExchangeAsync("?", s => new Edc522Status(s.Query("?")));

    // Programs the output. Throws if the 522 reports a problem with it (e.g. DATA ERROR, or
    // OVERLOAD: it has then crowbarred itself).
    public async Task SetAsync(Edc522Setting setting)
    {
        var command = setting.ToCommand();
        var status = await ExchangeAsync(command, s =>
        {
            s.Write(command);
            return new Edc522Status(s.Query("?"));
        }).ConfigureAwait(false);
        if (!status.IsFault)
            LastSent[Address] = setting;
        if (status.IsFault)
            throw new InvalidOperationException($"The 522 reported {status} after \"{command}\".");
    }

    // Sets the value (V or A) on the given range, or on the smallest range that fits.
    public Task SetValueAsync(double value, bool current, Edc522Range? range = null)
    {
        var r = range ?? Edc522Ranges.Fitting(value, current)
            ?? throw new ArgumentOutOfRangeException(nameof(value), $"{value} {(current ? "A" : "V")} is beyond every range of the 522.");
        if (r.IsCurrent() != current)
            throw new ArgumentException($"The {r.Label()} range is a {(r.IsCurrent() ? "current" : "voltage")} range.");
        return SetAsync(new Edc522Setting(r, value, Crowbar: false));
    }

    // Output to zero (crowbar), keeping the range and magnitude for when it's turned back on.
    public Task SetCrowbarAsync(Edc522Setting current, bool crowbar) =>
        SetAsync(current with { Crowbar = crowbar });

    public override string ToString() => $"EDC 522 at GPIB {Address}";
}
