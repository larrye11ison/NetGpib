using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Streaming;
using UnitsNet;

namespace NetGpib.Core.Instruments;

// Current *measurement* range. The output itself is single-range (20 V / 5 A); this selects
// the readback resolution. Low is for small currents - readings saturate above ~20 mA.
public enum Agilent66332aCurrentRange
{
    High,
    Low,
}

// HP/Agilent/Keysight 66332A dynamic measurement DC source. SCPI command set, shared across
// most of the 66xxxA "system DC source" family. Error checking and resync come from
// ScpiInstrumentDriver. Verified on the user's unit (firmware A.01.03, SCPI 1995.0):
// SENS:CURR:RANG MIN = 20 mA, MAX = 5.1188 A; no SENS:CURR:RANG:AUTO on this firmware.
public sealed class Agilent66332A : ScpiInstrumentDriver, IPowerSupply, IStreamingInstrument
{
    // Readback at or below this is the low (20 mA) range; the high range reads back ~5.1 A.
    private const double LowRangeCeilingAmps = 0.05;

    public Agilent66332A(GpibTransport transport, int address) : base(transport, address)
    {
    }

    public Task SetVoltageAsync(ElectricPotential voltage) =>
        SendCommandAsync($"VOLT {FormatNumber(voltage.Volts)}");

    public Task SetCurrentAsync(ElectricCurrent current) =>
        SendCommandAsync($"CURR {FormatNumber(current.Amperes)}");

    public async Task<ElectricPotential> MeasureVoltageAsync() =>
        ElectricPotential.FromVolts(await QueryDoubleAsync("MEAS:VOLT?"));

    public async Task<ElectricCurrent> MeasureCurrentAsync() =>
        ElectricCurrent.FromAmperes(await QueryDoubleAsync("MEAS:CURR?"));

    // Programmed setpoints (not measurements) - lets the UI show what the supply is currently
    // set to rather than assuming power-on defaults.
    public async Task<ElectricPotential> GetVoltageSetpointAsync() =>
        ElectricPotential.FromVolts(await QueryDoubleAsync("VOLT?"));

    public async Task<ElectricCurrent> GetCurrentSetpointAsync() =>
        ElectricCurrent.FromAmperes(await QueryDoubleAsync("CURR?"));

    public Task SetOutputEnabledAsync(bool enabled) =>
        SendCommandAsync(enabled ? "OUTP ON" : "OUTP OFF");

    public Task<bool> GetOutputEnabledAsync() => QueryBoolAsync("OUTP?");

    public Task SetCurrentRangeAsync(Agilent66332aCurrentRange range) =>
        SendCommandAsync(range == Agilent66332aCurrentRange.Low ? "SENS:CURR:RANG MIN" : "SENS:CURR:RANG MAX");

    // Voltage and current in one compound query ("v;i"), answered via SRQ on MAV, so the bus is
    // free during the ~30 ms acquisition of each. Measurement only - nothing about the output
    // changes. NOT YET TRIED on the user's supply.
    public StreamProtocol CreateStreamProtocol() =>
        new DeferredQueryProtocol(Address, "MEAS:VOLT?;:MEAS:CURR?", ParseReadback);

    public static InstrumentReading ParseReadback(int address, string raw)
    {
        var parts = raw.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
            throw new IOException($"Expected voltage;current from the 66332A, got '{raw}'");
        return new InstrumentReading(address, DateTimeOffset.Now,
        [
            new ReadingValue("voltage", ParseDouble(parts[0]), parts[0]),
            new ReadingValue("current", ParseDouble(parts[1]), parts[1]),
        ]);
    }

    public async Task<Agilent66332aCurrentRange> GetCurrentRangeAsync() =>
        await QueryDoubleAsync("SENS:CURR:RANG?") <= LowRangeCeilingAmps
            ? Agilent66332aCurrentRange.Low
            : Agilent66332aCurrentRange.High;
}
