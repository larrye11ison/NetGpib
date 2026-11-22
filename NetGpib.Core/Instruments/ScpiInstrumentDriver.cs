using System.Globalization;
using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Errors;

namespace NetGpib.Core.Instruments;

// Base for SCPI and "pretty much SCPI" instruments (34401A, Keithley 2001/2002, 2400-series
// SMUs, 66xxA supplies, ...). A new driver inheriting from this gets, without extra code:
//   - every command verified via the status byte (see ScpiErrorReporter), with the
//     instrument's own error message surfaced on failure, e.g. -222 "Data out of range";
//   - a device clear after any failed exchange, so a late or partial reply can never be read
//     as the answer to a later query;
//   - failed queries explained with the instrument's error ("-113 Undefined header" instead
//     of "ibrd failed").
//
// Quirky instruments override ErrorReporter with a configured ScpiErrorReporter (e.g.
// ErrorQuery = "ERR?"); non-SCPI ones should derive from InstrumentDriverBase instead and
// supply their own IErrorReporter.
public abstract class ScpiInstrumentDriver : InstrumentDriverBase
{
    protected ScpiInstrumentDriver(GpibTransport transport, int address) : base(transport, address)
    {
    }

    protected override bool ResyncWithDeviceClear => true;

    protected override IErrorReporter? ErrorReporter => ScpiErrorReporter.Standard;

    public Task<string> IdentifyAsync() => QueryAsync("*IDN?");

    protected async Task<double> QueryDoubleAsync(string query) => ParseDouble(await QueryAsync(query));

    protected async Task<bool> QueryBoolAsync(string query) => (await QueryAsync(query)).Trim() is "1" or "ON";

    protected static double ParseDouble(string raw) =>
        double.Parse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);

    protected static string FormatNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
