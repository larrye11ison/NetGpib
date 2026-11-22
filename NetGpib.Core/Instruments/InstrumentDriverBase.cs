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

    // True for IEEE 488.2 instruments, where Selected Device Clear only flushes the device's
    // input/output buffers. When set, any failed exchange is followed by a device clear so a
    // half-delivered response can't be picked up by the NEXT query and mistaken for its answer
    // (seen on the 66332A: a timed-out *IDN? left "EWLETT-PACKARD,..." to be read later).
    // Left false for the pre-488.2 meters, where device clear may reset them to power-on
    // defaults and wipe the user's function/range settings.
    protected virtual bool ResyncWithDeviceClear => false;

    public async Task<string> QueryAsync(string command)
    {
        try
        {
            return await Transport.QueryAsync(Address, command);
        }
        catch (GpibException) when (ResyncWithDeviceClear)
        {
            await TryDeviceClearAsync();
            throw;
        }
    }

    public async Task SendCommandAsync(string command)
    {
        try
        {
            await Transport.WriteAsync(Address, command);
        }
        catch (GpibException) when (ResyncWithDeviceClear)
        {
            await TryDeviceClearAsync();
            throw;
        }
    }

    private async Task TryDeviceClearAsync()
    {
        try
        {
            await Transport.DeviceClearAsync(Address);
        }
        catch (GpibException)
        {
            // Best effort - the original failure is what gets reported.
        }
    }
}
