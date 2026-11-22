namespace NetGpib.Core.Gpib;

public sealed class GpibException : Exception
{
    public int IbErr { get; }

    public GpibException(string message, int ibErr)
        : base($"{message} (iberr={ibErr})")
    {
        IbErr = ibErr;
    }
}
