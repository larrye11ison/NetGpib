namespace NetGpib.Core.Instruments;

// Anything a programme can set to a DC voltage: a calibrator, a power supply, a SourceMeter.
// For programmes that only need *a* voltage and measure it themselves, so how exact or quiet
// the source is doesn't matter to them.
public interface IVoltageSource : IInstrumentDriver
{
    // The largest magnitude it can be set to (V).
    double MaxSourceVolts { get; }

    // Whether it can be set below zero (a calibrator or SMU can, a power supply can't).
    bool CanSourceNegative { get; }

    // Sets the output to this voltage, switching it on if it has an on/off switch.
    Task SourceVoltsAsync(double volts);

    // As safe as it goes: 0 V, or the output off.
    Task SourceOffAsync();
}
