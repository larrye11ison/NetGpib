using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments.Streaming;

// One InstrumentStream per address, shared by everything in the app (all browser sessions and
// any running programme), since there is only one instrument to stream from.
public sealed class InstrumentStreams(GpibTransport transport)
{
    private readonly object _gate = new();
    private readonly Dictionary<int, InstrumentStream> _streams = new();

    // The stream for this driver's instrument, or null if the driver can't stream (or the
    // address is streaming as a different instrument type and still in use).
    public InstrumentStream? For(IInstrumentDriver driver)
    {
        if (driver is not IStreamingInstrument streaming)
            return null;

        lock (_gate)
        {
            if (_streams.TryGetValue(driver.Address, out var existing))
            {
                if (existing.DriverType == driver.GetType())
                    return existing;
                if (!existing.IsIdle)
                    return null;
            }

            var stream = new InstrumentStream(transport, streaming.CreateStreamProtocol(), driver.GetType());
            _streams[driver.Address] = stream;
            return stream;
        }
    }

    // App shutdown: every instrument back to its normal mode, before the transport goes away.
    public void StopAll(TimeSpan timeout)
    {
        List<InstrumentStream> streams;
        lock (_gate)
            streams = _streams.Values.ToList();
        try
        {
            Task.WhenAll(streams.Select(s => s.ShutdownAsync())).Wait(timeout);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Couldn't stop every instrument stream: {ex.Message}");
        }
    }
}
