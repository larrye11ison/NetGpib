using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments.Streaming;
using UnitsNet;

namespace NetGpib.Core.Instruments;

// Sorensen DLM-series DC supply with the M9 GPIB/RS-232 option, programmed in SCPI (1995.0).
// From the "DCS, DLM, PRO-T Series M9 Option Programming" manual:
//   - *IDN? -> "Sorensen, DLM20-30, <serial>, <fw>,<fw>" (the manual's example is a DCS33-33);
//   - SOUR:VOLT / SOUR:CURR set, SOUR:VOLT? / SOUR:CURR? read back the setpoints, and
//     MEAS:VOLT? / MEAS:CURR? measure; OUTP:STAT ON|OFF switches the output (opens/closes the
//     isolation relay). OUTP:STAT? isn't in the manual but answers 1/0 (checked on the
//     user's unit: M9 firmware 3.15 / 1.14);
//   - STAT:PROT:COND? (not latched): bit 0 CV, 1 CC, 3 OVP tripped, 4 over-temperature,
//     5 external shutdown, 6 foldback;
//   - status byte: bit 2 error queue not empty, bit 4 MAV, bit 5 ESB - so the standard SCPI
//     error checking and SRQ-on-MAV streaming both work as they do on the 66332A.
// Don't send *RST: on the M9 it resets the output to ON. And never a device clear (SDC/DCL): the
// M9 treats it like its CLR command and resets the supply to its power-on state - 0 V, 0 A, the
// relays cycled (heard as three clicks). With the current limit at 0 the output then creeps up
// very slowly once a voltage is set, as the output capacitors charge on almost no current.
// So no resync-by-clear after a failed exchange, and readback cancels a query by reading it.
// A single-quadrant supply: it can't sink current, so it can charge a battery but not discharge it.
public abstract class SorensenDlm : ScpiInstrumentDriver, IPowerSupply, IVoltageSource, IStreamingInstrument
{
    protected SorensenDlm(GpibTransport transport, int address) : base(transport, address)
    {
    }

    protected override bool ResyncWithDeviceClear => false;

    // The model's full-scale output, e.g. 20 V / 30 A for the DLM 20-30.
    public abstract double MaxVolts { get; }

    public abstract double MaxAmps { get; }

    // The OVP trip point can be set up to 110 % of full scale.
    public double MaxOvpVolts => MaxVolts * 1.1;

    // "Sorensen, DLM20-30, ..." - compared with the spaces taken out, in case the model is spaced
    // ("DLM 20-30"), and allowing the "E" suffix of supplies sold with the interface built in.
    protected static bool MatchesIdn(string idn, string model)
    {
        var compact = idn.Replace(" ", "").ToUpperInvariant();
        return compact.StartsWith("SORENSEN,", StringComparison.Ordinal)
            && (compact.Contains("," + model + ",", StringComparison.Ordinal)
                || compact.Contains("," + model + "E,", StringComparison.Ordinal));
    }

    public Task SetVoltageAsync(ElectricPotential voltage) =>
        SendCommandAsync($"SOUR:VOLT {FormatNumber(voltage.Volts)}");

    public Task SetCurrentAsync(ElectricCurrent current) =>
        SendCommandAsync($"SOUR:CURR {FormatNumber(current.Amperes)}");

    public async Task<ElectricPotential> MeasureVoltageAsync() =>
        ElectricPotential.FromVolts(await QueryDoubleAsync("MEAS:VOLT?"));

    public async Task<ElectricCurrent> MeasureCurrentAsync() =>
        ElectricCurrent.FromAmperes(await QueryDoubleAsync("MEAS:CURR?"));

    public async Task<ElectricPotential> GetVoltageSetpointAsync() =>
        ElectricPotential.FromVolts(await QueryDoubleAsync("SOUR:VOLT?"));

    public async Task<ElectricCurrent> GetCurrentSetpointAsync() =>
        ElectricCurrent.FromAmperes(await QueryDoubleAsync("SOUR:CURR?"));

    public Task SetOutputEnabledAsync(bool enabled) =>
        SendCommandAsync(enabled ? "OUTP:STAT ON" : "OUTP:STAT OFF");

    public Task<bool> GetOutputEnabledAsync() => QueryBoolAsync("OUTP:STAT?");

    public Task SetOvpAsync(ElectricPotential voltage) =>
        SendCommandAsync($"SOUR:VOLT:PROT {FormatNumber(voltage.Volts)}");

    public async Task<ElectricPotential> GetOvpAsync() =>
        ElectricPotential.FromVolts(await QueryDoubleAsync("SOUR:VOLT:PROT?"));

    public async Task<SorensenDlmStatus> GetStatusAsync() =>
        new((int)await QueryDoubleAsync("STAT:PROT:COND?"));

    // Voltage, current and the protection condition (CV / CC / OVP ...), one query at a time,
    // each answered via SRQ on MAV. Measurement only - nothing about the output changes.
    public StreamProtocol CreateStreamProtocol() =>
        new DeferredQueryProtocol(Address, ["MEAS:VOLT?", "MEAS:CURR?", "STAT:PROT:COND?"], ParseReadback)
        {
            CancelByReading = true,
        };

    public static InstrumentReading ParseReadback(int address, string raw)
    {
        var parts = raw.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length != 3)
            throw new IOException($"Expected voltage;current;status from the DLM, got '{raw}'");
        return new InstrumentReading(address, DateTimeOffset.Now,
        [
            new ReadingValue("voltage", ParseDouble(parts[0]), parts[0]),
            new ReadingValue("current", ParseDouble(parts[1]), parts[1]),
            new ReadingValue("status", ParseDouble(parts[2]), parts[2]),
        ]);
    }

    // ------------------------------------------------------------------ IVoltageSource

    public double MaxSourceVolts => MaxVolts;

    public bool CanSourceNegative => false;

    public async Task SourceVoltsAsync(double volts)
    {
        await SetVoltageAsync(ElectricPotential.FromVolts(volts));
        await SetOutputEnabledAsync(true);
    }

    public async Task SourceOffAsync()
    {
        await SetVoltageAsync(ElectricPotential.FromVolts(0));
        await SetOutputEnabledAsync(false);
    }
}

// STAT:PROT:COND? - the supply's present state, not latched. The CV / CC bits can't be relied on: on the
// user's unit they read 0 nearly every time, even regulating into a load (see SorensenDlmControls).
public readonly record struct SorensenDlmStatus(int Bits)
{
    public bool ConstantVoltage => (Bits & 0x01) != 0;
    public bool ConstantCurrent => (Bits & 0x02) != 0;
    public bool OverVoltageTripped => (Bits & 0x08) != 0;
    public bool OverTemperature => (Bits & 0x10) != 0;
    public bool ExternalShutdown => (Bits & 0x20) != 0;
    public bool Foldback => (Bits & 0x40) != 0;

    // A fault that has shut the output down, for showing on the display; null if none. The
    // shutdown bit is also set whenever the output is simply programmed off (OUTP:STAT OFF), so
    // it only counts as a fault while the output is meant to be on (or its state is unknown).
    public string? Fault(bool? outputOn) =>
        OverVoltageTripped ? "OVP"
        : OverTemperature ? "OTP"
        : ExternalShutdown && outputOn != false ? "SHUTDOWN"
        : Foldback ? "FOLDBACK"
        : null;
}

// Sorensen DLM 20-30: 20 V / 30 A, 600 W.
public sealed class SorensenDlm2030 : SorensenDlm
{
    public SorensenDlm2030(GpibTransport transport, int address) : base(transport, address)
    {
    }

    public override double MaxVolts => 20;

    public override double MaxAmps => 30;

    public static bool MatchesIdn(string idn) => MatchesIdn(idn, "DLM20-30");
}
