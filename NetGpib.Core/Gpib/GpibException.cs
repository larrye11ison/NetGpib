namespace NetGpib.Core.Gpib;

public sealed class GpibException : Exception
{
    // iberr values from gpib_user.h that mean the adapter itself is in trouble, not the
    // instrument: EDVR (an OS error - e.g. the USB adapter has gone) and ENEB (no such board).
    private const int Edvr = 0;
    private const int Eneb = 7;
    private const int Eabo = 6;
    private const int Earg = 4;

    // For adapters that aren't linux-gpib, to fail the same way it does.
    public const int AdapterGone = Edvr;
    public const int Aborted = Eabo;
    public const int InvalidArgument = Earg;

    public int IbErr { get; }

    public GpibException(string message, int ibErr)
        : base($"{message} (iberr={ibErr})")
    {
        IbErr = ibErr;
    }

    public bool IsAdapterFailure => IbErr is Edvr or Eneb;

    // A plain-words reason to append to the failed call, or "".
    public static string Explain(int ibErr) => ibErr switch
    {
        Edvr or Eneb => " - the GPIB adapter isn't working (unplugged, or its driver failed); "
            + "if plugging it back in doesn't help, restart the Pi",
        Eabo => " - timed out (the instrument didn't answer: switched off, disconnected, or busy)",
        _ => "",
    };
}

// Couldn't get the bus at all: something else has had it for far longer than any exchange
// should take.
public sealed class GpibBusUnavailableException(string message) : Exception(message);
