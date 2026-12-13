using System.Globalization;
using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments;

// Krohn-Hite / EDC 522 programmable DC voltage and current standard. Command set from the
// 522 operator manual, section 3.4 (IEEE 488), and what a real one (with the 1 V option) did:
//
//   - The output is programmed with one 8-character string, sent with EOI on the last byte
//     (CR LF or LF also end it):  polarity, six magnitude digits, range code.
//       polarity  "+", "-", or "0" for crowbar (output shorted to zero)
//       digits    most significant first, each 0-9, or "J" for 10 - so a range goes to
//                 111.111 0 % of its nominal value (e.g. 11.111 10 V on 10 V)
//       range     standard:            0 = 100 mV, 1 = 10 V, 2 = 100 V, 3 = 1000 V (module),
//                                      4 = 10 mA, 5 = 100 mA
//                 with the 1 V option  0 = 100 mV, 1 = 1 V, 2 = 10 V, 3 = 100 V,
//                 (RA-7):              4 = 10 mA, 5 = 100 mA
//                 (seen: "+2000002" gave 2 V on a 522 with the option - "2" is its 10 V range)
//   - It's a "limited talker": send "?" (what's wrong), "B" (its input buffer: the last
//     setting, but overwritten by any longer string since - "ID?" turned "+2000002" into
//     "ID?00002") or "ID?" (newer firmware only; older ones answer with the "?" status),
//     then read the answer.
//   - It asserts SRQ when something goes wrong (a bad string, an overload); "?" reads the
//     problem and clears the SRQ. An SRQ left standing would slow down every instrument
//     that pushes its readings, so every exchange here ends with "?".
//   - On an overload it crowbars itself to zero until it's sent a new setting. The crowbar
//     string works but is always answered with DATA ERROR (on the one tried).
//   - It needs a moment after a setting before it answers "?" (see AskStatus).
//   - Only listens when its front-panel switch is on REMOTE; LOCAL overrides the bus. No
//     *IDN? (anything it doesn't understand is a DATA ERROR) and no device clear (DC0).
public enum Edc522Range
{
    Millivolts100,
    Volts1,
    Volts10,
    Volts100,
    Volts1000,
    Milliamps10,
    Milliamps100,
}

public static class Edc522Ranges
{
    public static bool IsCurrent(this Edc522Range range) => range is Edc522Range.Milliamps10 or Edc522Range.Milliamps100;

    // Base unit: "V" or "A".
    public static string Unit(this Edc522Range range) => range.IsCurrent() ? "A" : "V";

    // Weight of the least significant digit, in V or A (1 ppm of the nominal range).
    public static double Step(this Edc522Range range) => range switch
    {
        Edc522Range.Millivolts100 => 1e-7,
        Edc522Range.Volts1 => 1e-6,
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
        Edc522Range.Volts1 => "1 V",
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
        Edc522Range.Volts1 => (1, "V", 6),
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
}

// Which ranges a 522 has and the code that selects each: the 1 V option (RA-7) takes code 1
// and moves 10 V and 100 V up one, in place of the 1000 V module.
public sealed class Edc522Model
{
    public static readonly Edc522Model Standard = new(oneVoltRange: false);
    public static readonly Edc522Model WithOneVoltRange = new(oneVoltRange: true);

    private readonly Edc522Range[] _byCode;

    private Edc522Model(bool oneVoltRange)
    {
        OneVoltRange = oneVoltRange;
        _byCode = oneVoltRange
            ? [Edc522Range.Millivolts100, Edc522Range.Volts1, Edc522Range.Volts10, Edc522Range.Volts100, Edc522Range.Milliamps10, Edc522Range.Milliamps100]
            : [Edc522Range.Millivolts100, Edc522Range.Volts10, Edc522Range.Volts100, Edc522Range.Volts1000, Edc522Range.Milliamps10, Edc522Range.Milliamps100];
    }

    public bool OneVoltRange { get; }

    // In order: voltage ranges smallest first, then current.
    public IReadOnlyList<Edc522Range> Ranges => _byCode;

    public bool Has(Edc522Range range) => Array.IndexOf(_byCode, range) >= 0;

    public char Code(Edc522Range range) =>
        Array.IndexOf(_byCode, range) is var i and >= 0
            ? (char)('0' + i)
            : throw new ArgumentException($"This 522 has no {range.Label()} range.");

    public Edc522Range? RangeOf(char code) => code is >= '0' and <= '5' ? _byCode[code - '0'] : null;

    // The smallest range that can be set to this value (V or A), or null if none can. Never
    // the 1000 V module: only on request.
    public Edc522Range? Fitting(double value, bool current)
    {
        var magnitude = Math.Abs(value);
        foreach (var range in _byCode)
        {
            if (range.IsCurrent() != current || range == Edc522Range.Volts1000)
                continue;
            if (Math.Round(magnitude / range.Step()) <= Edc522Ranges.MaxCounts)
                return range;
        }
        return null;
    }

    // The 8-character string that programs it.
    public string Command(Edc522Setting setting)
    {
        var range = setting.Range;
        var counts = (long)Math.Round(Math.Abs(setting.Value) / range.Step());
        if (counts > Edc522Ranges.MaxCounts)
            throw new ArgumentOutOfRangeException(nameof(setting),
                $"{range.Format(setting.Value)} is beyond the {range.Label()} range (at most ±{range.Format(range.FullScale())}).");

        var polarity = setting.Crowbar ? '0' : setting.Value < 0 && counts > 0 ? '-' : '+';
        return polarity + (setting.Digits ?? EncodeDigits(counts)) + Code(range);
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

    // Parses what "B" returns, or null if the buffer doesn't hold a setting.
    public Edc522Setting? Parse(string text)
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
        if (RangeOf(s[7]) is not { } range)
            return null;
        var value = counts * range.Step() * (s[0] == '-' ? -1 : 1);
        return new Edc522Setting(range, value, s[0] == '0');
    }
}

// What the 522 is set to. Crowbar: output shorted to zero (Value is then what it will go back
// to); the 522 also crowbars itself after an overload.
public sealed record Edc522Setting(Edc522Range Range, double Value, bool Crowbar)
{
    // The six digits to send instead of the usual ones, for the same value made another way
    // ("0J0000" rather than "100000"): checks one digit's weight against another's. Must add up
    // to Value.
    public string? Digits { get; init; }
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

public class Edc522 : InstrumentDriver, IVoltageSource
{
    // Identified by its "?" status answer: "ID?" is unknown to older firmware, and lands in the
    // buffer "B" reads back, while "?" leaves it alone.
    public const string IdQuery = "?";

    // What this app last set each 522 to, for when "B" doesn't give a setting back.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Edc522Setting> LastSent = new();

    public Edc522(GpibTransport transport, int address) : this(transport, address, Edc522Model.Standard)
    {
    }

    protected Edc522(GpibTransport transport, int address, Edc522Model model) : base(transport, address)
    {
        Model = model;
    }

    public Edc522Model Model { get; }

    // "ID?" answers "KROHN-HITE, 522, VER 2.10" on newer firmware (matched on the model, like
    // the other drivers). "?" - and "ID?" on older firmware - answers with a status message,
    // distinctive enough to go by.
    public static bool MatchesIdn(string idn)
    {
        var fields = idn.Split(',');
        if (fields.Length >= 2 && fields[1].Trim() == "522")
            return true;
        var text = idn.Trim().ToUpperInvariant();
        return text.Length > 0 && StatusMessages.Any(m => text.StartsWith(m, StringComparison.Ordinal));
    }

    private static readonly string[] StatusMessages =
        ["NOTHING WRONG", "NOT PROGRAMMED", "DATA ERROR", "OVERLOAD", "CURRENT OVERLOAD", "NO 1000 VOLT MODULE"];

    // What it was last set to (null if that's unknown, e.g. since power-on), and its status.
    // Clears a standing SRQ.
    public Task<(Edc522Setting? Setting, Edc522Status Status)> GetStateAsync() =>
        ExchangeAsync("B", s =>
        {
            var setting = Model.Parse(Ask(s, "B"));
            var status = new Edc522Status(Ask(s, "?"));
            if (setting is null && !status.NotProgrammed)
                setting = LastSent.GetValueOrDefault(Address);
            return (setting, ForSetting(status, setting));
        });

    public Task<Edc522Status> GetStatusAsync() =>
        ExchangeAsync("?", s => new Edc522Status(Ask(s, "?")));

    // Programs the output. Throws if the 522 reports a problem with it (e.g. DATA ERROR, or
    // OVERLOAD: it has then crowbarred itself).
    public async Task SetAsync(Edc522Setting setting)
    {
        var command = Model.Command(setting);
        var status = await ExchangeAsync(command, s =>
        {
            // Clear anything left from before (e.g. a bus scan's "*IDN?"), so it isn't taken as
            // the answer for this setting.
            try
            {
                Ask(s, "?");
            }
            catch (GpibException)
            {
            }
            s.Write(command);
            return AskStatus(s, setting);
        }).ConfigureAwait(false);
        if (status.IsFault)
            throw new InvalidOperationException($"The 522 reported {status} after \"{command}\".");
        LastSent[Address] = setting;
    }

    // "?" straight after a setting: it needs a moment to take the setting in first - asked
    // at once it sometimes doesn't answer at all, or takes the "?" into the setting buffer.
    // 50 ms was always enough; one retry covers the rest.
    private static Edc522Status AskStatus(GpibSession s, Edc522Setting setting)
    {
        Thread.Sleep(50);
        return ForSetting(new Edc522Status(Ask(s, "?")), setting);
    }

    // A query, asked again once if it isn't answered: now and then (first thing after a while,
    // or right after a string it rejected) the 522 doesn't answer the first time.
    private static string Ask(GpibSession s, string query)
    {
        try
        {
            return s.Query(query);
        }
        catch (GpibException ex) when (ex.IbErr == 6)
        {
            Thread.Sleep(200);
            return s.Query(query);
        }
    }

    // The crowbar string does short the output, but this firmware always reports DATA ERROR
    // for it (seen: "01000002" -> DATA ERROR, and the output went to 0). Not an error then.
    private static Edc522Status ForSetting(Edc522Status status, Edc522Setting? setting) =>
        setting is { Crowbar: true } && status.ToString() == "DATA ERROR" ? new Edc522Status("NOTHING WRONG") : status;

    // Sets the value (V or A) on the given range, or on the smallest range that fits.
    public Task SetValueAsync(double value, bool current, Edc522Range? range = null)
    {
        var r = range ?? Model.Fitting(value, current)
            ?? throw new ArgumentOutOfRangeException(nameof(value), $"{value} {(current ? "A" : "V")} is beyond every range of the 522.");
        if (r.IsCurrent() != current)
            throw new ArgumentException($"The {r.Label()} range is a {(r.IsCurrent() ? "current" : "voltage")} range.");
        return SetAsync(new Edc522Setting(r, value, Crowbar: false));
    }

    // Output to zero (crowbar), keeping the range and magnitude for when it's turned back on.
    public Task SetCrowbarAsync(Edc522Setting current, bool crowbar) =>
        SetAsync(current with { Crowbar = crowbar });

    // ------------------------------------------------------------------ IVoltageSource

    // Its largest voltage range short of the 1000 V module (111.111 V on the 100 V range).
    public double MaxSourceVolts =>
        Model.Ranges.Where(r => !r.IsCurrent() && r != Edc522Range.Volts1000).Max(r => r.FullScale());

    public bool CanSourceNegative => true;

    // On the smallest range that holds it.
    public Task SourceVoltsAsync(double volts) => SetValueAsync(volts, current: false);

    // 0 V rather than crowbar: the crowbar string is answered with DATA ERROR.
    public Task SourceOffAsync() => SetAsync(new Edc522Setting(Edc522Range.Volts10, 0, Crowbar: false));

    public override string ToString() => $"EDC 522 at {GpibAddress.Label(Address)}";
}

// A 522 with the 1 V range option (RA-7): a separate instrument type, since nothing on the
// bus tells the two apart.
public sealed class Edc522OneVolt(GpibTransport transport, int address)
    : Edc522(transport, address, Edc522Model.WithOneVoltRange);
