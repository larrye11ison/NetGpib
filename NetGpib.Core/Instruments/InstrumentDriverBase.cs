using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments;

public abstract class InstrumentDriverBase : IInstrumentDriver
{
    protected GpibTransport Transport { get; }
    public int Address { get; }

    protected InstrumentDriverBase(GpibTransport transport, int address)
    {
        Transport = transport;
        Address = address;
    }

    public Task<string> QueryAsync(string command) => Transport.QueryAsync(Address, command);

    public Task SendCommandAsync(string command) => Transport.WriteAsync(Address, command);
}
