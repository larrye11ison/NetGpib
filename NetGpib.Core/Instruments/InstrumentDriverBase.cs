using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Errors;

namespace NetGpib.Core.Instruments;

public abstract class InstrumentDriverBase : IInstrumentDriver
{
    private bool _errorReportingInitialized;

    protected GpibTransport Transport { get; }
    public int Address { get; }

    protected InstrumentDriverBase(GpibTransport transport, int address)
    {
        Transport = transport;
        Address = address;
    }

    // True for IEEE 488.2 instruments, where Selected Device Clear only flushes the device's
    // input/output buffers. When set, any failed exchange is followed by a device clear so a
    // half-delivered response can't be picked up by the NEXT query and mistaken for its answer
    // (seen on the 66332A: a timed-out *IDN? left "EWLETT-PACKARD,..." to be read later).
    // Left false for the pre-488.2 meters, where device clear may reset them to power-on
    // defaults and wipe the user's function/range settings.
    protected virtual bool ResyncWithDeviceClear => false;

    // How this instrument reports command errors, or null if it can't (or we don't check).
    // When set, every SendCommandAsync is verified, and a failed exchange is explained with
    // the instrument's own error message where it has one.
    protected virtual IErrorReporter? ErrorReporter => null;

    public Task<string> QueryAsync(string command) =>
        ExchangeAsync(command, s => s.Query(command));

    // For queries that can legitimately take longer than the default bus timeout, e.g. a
    // meter that only answers once its next measurement completes. Takes a GpibTimeout code.
    protected Task<string> QueryAsync(string command, int timeoutCode) =>
        ExchangeAsync(command, s => s.Query(command), timeoutCode);

    // Writes a command and, if this driver has an ErrorReporter, confirms the instrument
    // accepted it - throwing InstrumentErrorException with the instrument's own message if not.
    public Task SendCommandAsync(string command) =>
        ExchangeAsync(command, s =>
        {
            s.Write(command);
            CheckForErrors(s, command);
            return true;
        });

    // Runs a complete exchange in one GpibSession (exclusive bus access), with this driver's
    // error reporting and resync behaviour applied. Drivers with multi-step exchanges of their
    // own can call this directly.
    protected Task<T> ExchangeAsync<T>(string description, Func<GpibSession, T> exchange,
        int timeoutCode = GpibTimeout.T3s) =>
        Transport.ExecuteAsync(Address, s =>
        {
            try
            {
                EnsureErrorReportingInitialized(s);
                return exchange(s);
            }
            catch (GpibException ex) when (ResyncWithDeviceClear || ErrorReporter is not null)
            {
                // Throws InstrumentErrorException if the instrument can explain the failure;
                // otherwise falls through and the original bus error is rethrown.
                RecoverFromFailure(s, description, ex);
                throw;
            }
        }, timeoutCode);

    private void EnsureErrorReportingInitialized(GpibSession session)
    {
        if (_errorReportingInitialized || ErrorReporter is not { } reporter)
            return;

        reporter.Initialize(session);
        _errorReportingInitialized = true;
    }

    private void CheckForErrors(GpibSession session, string command)
    {
        if (ErrorReporter is not { } reporter)
            return;

        var errors = reporter.CheckAfterCommand(session);
        if (errors.Count > 0)
            throw new InstrumentErrorException(command, errors);
    }

    private void RecoverFromFailure(GpibSession session, string description, GpibException failure)
    {
        try
        {
            if (ResyncWithDeviceClear)
                session.Clear();

            if (ErrorReporter is { } reporter)
            {
                var errors = reporter.ReadErrors(session);
                if (errors.Count > 0)
                    throw new InstrumentErrorException(description, errors, failure);
            }
        }
        catch (GpibException)
        {
            // Recovery is best effort - the original failure is what gets reported.
        }
    }
}
