namespace NetGpib.Core.Instruments;

public enum MultimeterFunction
{
    DcVoltage,
    AcVoltage,
    DcCurrent,
    AcCurrent,
    Resistance,
}

public interface IMultimeter : IInstrumentDriver
{
    Task SetFunctionAsync(MultimeterFunction function);

    Task<double> MeasureAsync();
}

// Thrown by IMultimeter.MeasureAsync() implementations when the input is overloaded for the
// current function/range - a shared concept across multimeter drivers, not instrument-specific.
public sealed class MultimeterOverloadException : Exception
{
    public MultimeterOverloadException() : base("Input overloaded for the current function/range.")
    {
    }
}
