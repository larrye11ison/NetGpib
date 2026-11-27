using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments.Errors;

// Error checking for SCPI / IEEE 488.2 instruments, using the status byte instead of querying
// the error queue after every command:
//
//   1. *OPC?  - waits until the instrument has finished parsing/executing everything sent so
//               far, so any error the command raises is already latched. (Writes complete as
//               soon as the bytes are accepted, which can be before the command is parsed.)
//   2. serial poll - reads the status byte out-of-band. If no error bit is set the command
//               succeeded, at the cost of one bus operation and nothing queued.
//   3. only if an error bit is set: drain the error queue, then *CLS.
//
// Status byte error bits used:
//   ESB (bit 5) - summary of the Standard Event Status Register. Initialize() sets *ESE so that
//                 command, execution, device-dependent and query errors all raise ESB. This is
//                 what works on pre-1999 SCPI instruments (e.g. the 66332A reports SCPI 1995).
//   EAV (bit 2) - "error queue not empty", defined from SCPI 1999 on; harmlessly 0 on older
//                 instruments that don't implement it.
//
// Options exist for "pretty much SCPI" instruments: a different error query (some use "ERR?"),
// a different error-bit mask, or no *OPC? support.
public sealed class ScpiErrorReporter : IErrorReporter
{
    public const byte StatusEav = 1 << 2;
    public const byte StatusEsb = 1 << 5;

    // *ESE bits: QYE (2) query error, DDE (3) device-dependent error, EXE (4) execution error,
    // CME (5) command error.
    private const int EseErrorBits = (1 << 2) | (1 << 3) | (1 << 4) | (1 << 5);

    public static ScpiErrorReporter Standard { get; } = new();

    public string ErrorQuery { get; init; } = "SYST:ERR?";
    public byte ErrorStatusMask { get; init; } = StatusEsb | StatusEav;
    public bool WaitWithOpcQuery { get; init; } = true;

    // The query that waits for the command to be processed. *OPC? also waits for any measurement
    // in progress to finish - which never happens on an instrument free-running with an infinite
    // trigger count (the Keithley 2001/2002 from the front panel): there *STB? does instead, as
    // queries are answered in order but without waiting for operations.
    public string SyncQuery { get; init; } = "*OPC?";

    // Guards against an instrument that never reports "no error" (or a misparsed reply).
    public int MaxErrorsPerRead { get; init; } = 20;

    public void Initialize(GpibSession session)
    {
        // Separate messages rather than "*CLS;*ESE 60": some near-SCPI parsers reject
        // compound common commands.
        session.Write("*CLS");
        session.Write($"*ESE {EseErrorBits}");
    }

    public IReadOnlyList<InstrumentError> CheckAfterCommand(GpibSession session)
    {
        if (WaitWithOpcQuery)
            session.Query(SyncQuery);

        var status = session.SerialPoll();
        return (status & ErrorStatusMask) == 0 ? [] : ReadErrors(session);
    }

    public IReadOnlyList<InstrumentError> ReadErrors(GpibSession session)
    {
        var errors = new List<InstrumentError>();
        for (var i = 0; i < MaxErrorsPerRead; i++)
        {
            var error = InstrumentError.Parse(session.Query(ErrorQuery));
            if (error.IsNoError)
                break;
            errors.Add(error);
        }

        // Clears the event status register too, so ESB doesn't stay latched and make every
        // following command look like it failed.
        session.Write("*CLS");
        return errors;
    }
}
