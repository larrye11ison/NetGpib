using System.Globalization;
using System.Text.RegularExpressions;

namespace NetGpib.Core.Instruments.Errors;

// One entry from an instrument's own error queue, e.g. -222,"Data out of range".
// Code is null when the instrument's reply didn't have a parseable numeric code.
public sealed record InstrumentError(int? Code, string Message)
{
    // Standard SCPI form: <signed code>,"<message>" - also accepts unquoted messages and a bare
    // number, which covers most "pretty much SCPI" instruments.
    private static readonly Regex ScpiForm = new(@"^\s*([+-]?\d+)\s*(?:,\s*""?(.*?)""?\s*)?$", RegexOptions.Compiled);

    public bool IsNoError => Code == 0;

    public static InstrumentError Parse(string reply)
    {
        var match = ScpiForm.Match(reply);
        if (!match.Success)
            return new InstrumentError(null, reply.Trim());

        var code = int.Parse(match.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return new InstrumentError(code, match.Groups[2].Value);
    }

    public override string ToString() =>
        Code is { } c ? (Message.Length > 0 ? $"{c} {Message}" : c.ToString(CultureInfo.InvariantCulture)) : Message;
}

// The instrument accepted the bytes on the bus but rejected (or failed to execute) the command,
// and said why. Distinct from GpibException, which means the bus exchange itself failed.
public sealed class InstrumentErrorException : Exception
{
    public string Command { get; }
    public IReadOnlyList<InstrumentError> Errors { get; }

    public InstrumentErrorException(string command, IReadOnlyList<InstrumentError> errors, Exception? inner = null)
        : base($"Instrument reported an error for \"{command}\": {string.Join("; ", errors)}", inner)
    {
        Command = command;
        Errors = errors;
    }
}
