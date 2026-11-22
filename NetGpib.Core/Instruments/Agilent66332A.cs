using System.Globalization;
using NetGpib.Core.Gpib;
using UnitsNet;

namespace NetGpib.Core.Instruments;

// Agilent/HP/Keysight 66332A dynamic measurement DC source. SCPI command set, shared across
// most of the 66xxxA "system DC source" family.
public sealed class Agilent66332A : InstrumentDriverBase, IPowerSupply
{
    public Agilent66332A(GpibTransport transport, int address) : base(transport, address)
    {
    }

    // SCPI / IEEE 488.2: device clear only flushes I/O buffers, output and setpoints are kept.
    protected override bool ResyncWithDeviceClear => true;

    public Task SetVoltageAsync(ElectricPotential voltage) =>
        SendCommandAsync($"VOLT {voltage.Volts.ToString(CultureInfo.InvariantCulture)}");

    public Task SetCurrentAsync(ElectricCurrent current) =>
        SendCommandAsync($"CURR {current.Amperes.ToString(CultureInfo.InvariantCulture)}");

    public async Task<ElectricPotential> MeasureVoltageAsync() =>
        ElectricPotential.FromVolts(ParseDouble(await QueryAsync("MEAS:VOLT?")));

    public async Task<ElectricCurrent> MeasureCurrentAsync() =>
        ElectricCurrent.FromAmperes(ParseDouble(await QueryAsync("MEAS:CURR?")));

    // Programmed setpoints (not measurements) - lets the UI show what the supply is currently
    // set to rather than assuming power-on defaults.
    public async Task<ElectricPotential> GetVoltageSetpointAsync() =>
        ElectricPotential.FromVolts(ParseDouble(await QueryAsync("VOLT?")));

    public async Task<ElectricCurrent> GetCurrentSetpointAsync() =>
        ElectricCurrent.FromAmperes(ParseDouble(await QueryAsync("CURR?")));

    public Task SetOutputEnabledAsync(bool enabled) =>
        SendCommandAsync(enabled ? "OUTPUT ON" : "OUTPUT OFF");

    public async Task<bool> GetOutputEnabledAsync() =>
        (await QueryAsync("OUTPUT?")).Trim() == "1";

    private static double ParseDouble(string raw) =>
        double.Parse(raw.Trim(), CultureInfo.InvariantCulture);
}
