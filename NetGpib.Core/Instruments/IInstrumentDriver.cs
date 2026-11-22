namespace NetGpib.Core.Instruments;

public interface IInstrumentDriver
{
    int Address { get; }
    Task<string> QueryAsync(string command);
    Task SendCommandAsync(string command);
}
