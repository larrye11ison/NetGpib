using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments.Errors;

// How a particular instrument family tells us a command failed. Pluggable per driver:
// ScpiErrorReporter covers SCPI and "pretty much SCPI" instruments (with options for their
// quirks); pre-SCPI instruments with their own scheme (e.g. an "ERROR" query, or a status-byte
// convention of their own) implement this interface directly.
//
// All methods run inside a single GpibSession, i.e. with exclusive use of the bus, so the
// errors read back are guaranteed to belong to the command just sent.
public interface IErrorReporter
{
    // One-time setup when a driver first talks to the instrument (e.g. enable the status bits
    // that error checking relies on, and clear stale errors from before we connected).
    void Initialize(GpibSession session);

    // Called right after a command is written. Returns the errors that command raised, already
    // cleared from the instrument - empty means the command succeeded.
    IReadOnlyList<InstrumentError> CheckAfterCommand(GpibSession session);

    // Reads and clears whatever is in the instrument's error queue. Used after a failed
    // exchange (once the device has been resynced) to turn "read timed out" into the
    // instrument's own explanation, such as -113 Undefined header.
    IReadOnlyList<InstrumentError> ReadErrors(GpibSession session);
}
