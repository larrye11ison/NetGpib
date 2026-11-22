using UnitsNet;

namespace NetGpib.Core.Instruments;

public interface IPowerSupply : IInstrumentDriver
{
    Task SetVoltageAsync(ElectricPotential voltage);

    Task SetCurrentAsync(ElectricCurrent current);

    Task<ElectricPotential> MeasureVoltageAsync();

    Task<ElectricCurrent> MeasureCurrentAsync();

    Task<ElectricPotential> GetVoltageSetpointAsync();

    Task<ElectricCurrent> GetCurrentSetpointAsync();

    Task SetOutputEnabledAsync(bool enabled);

    Task<bool> GetOutputEnabledAsync();
}
