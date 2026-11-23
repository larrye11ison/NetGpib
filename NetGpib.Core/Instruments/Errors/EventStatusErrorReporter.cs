using System.Globalization;
using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments.Errors;

// Error checking for IEEE 488.2 instruments that have the common commands (*ESR?, *ESE, *OPC?)
// but no SCPI error queue - e.g. the Fluke 45, which answers SYST:ERR? with a command error.
// The Standard Event Status Register only says which *kind* of error happened, so that is
// what gets reported.
//
// Same cheap path as ScpiErrorReporter: *OPC? so the command has been executed, then a serial
// poll; *ESR? (which reads and clears the register) only when ESB is set.
public sealed class EventStatusErrorReporter : IErrorReporter
{
    private const byte StatusEsb = 1 << 5;

    private static readonly (int Bit, string Message)[] ErrorBits =
    [
        (5, "Command error - not understood"),
        (4, "Execution error - parameter out of range, or not allowed in the current mode"),
        (3, "Device-dependent error"),
        (2, "Query error - no response available, or a reply was left unread"),
    ];

    private const int EseErrorBits = (1 << 2) | (1 << 3) | (1 << 4) | (1 << 5);

    public static EventStatusErrorReporter Standard { get; } = new();

    public void Initialize(GpibSession session)
    {
        session.Write("*CLS");
        session.Write($"*ESE {EseErrorBits}");
    }

    public IReadOnlyList<InstrumentError> CheckAfterCommand(GpibSession session)
    {
        session.Query("*OPC?");
        return (session.SerialPoll() & StatusEsb) == 0 ? [] : ReadErrors(session);
    }

    public IReadOnlyList<InstrumentError> ReadErrors(GpibSession session)
    {
        var reply = session.Query("*ESR?").Trim();
        if (!int.TryParse(reply, NumberStyles.Integer, CultureInfo.InvariantCulture, out var esr))
            return [new InstrumentError(null, $"Unreadable event status: {reply}")];

        return ErrorBits
            .Where(b => (esr & (1 << b.Bit)) != 0)
            .Select(b => new InstrumentError(null, b.Message))
            .ToList();
    }
}
