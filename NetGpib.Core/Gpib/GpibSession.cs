using System.Text;

namespace NetGpib.Core.Gpib;

// Exclusive access to one device for the duration of a GpibTransport.ExecuteAsync callback.
// Everything done through a session happens under a single hold of the bus lock, so a
// multi-step exchange (e.g. write a command, wait for it, serial poll, drain the error queue)
// can't be interleaved with another component's query to the same instrument - which would
// otherwise let that query's reply, or its error, be attributed to the wrong command.
//
// Methods are synchronous on purpose: they're blocking adapter calls, already running on a
// thread-pool thread inside ExecuteAsync.
public sealed class GpibSession
{
    private readonly IGpibAdapter _adapter;
    private readonly int _pad;

    internal GpibSession(IGpibAdapter adapter, int address)
    {
        _adapter = adapter;
        Address = address;
        _pad = GpibAddress.PadOf(address);
    }

    // The instrument's address across all buses (see GpibAddress).
    public int Address { get; }

    public void Write(string data) => _adapter.Write(_pad, Encoding.ASCII.GetBytes(data));

    public string Read(int bufferSize = 512) => _adapter.Read(_pad, bufferSize);

    public string Query(string command, int bufferSize = 512)
    {
        Write(command);
        return Read(bufferSize);
    }

    // Serial poll: the device's IEEE 488 status byte, read out-of-band (not through the reply
    // queue), so it can never get out of step with query/response traffic.
    public byte SerialPoll() => _adapter.SerialPoll(_pad);

    // Selected Device Clear (SDC) - bus-level reset of the device's message exchange: flushes
    // its input buffer and any unread reply. On IEEE 488.2 instruments it does not change
    // settings; on some older instruments it can reset to power-on state.
    public void Clear()
    {
        ClearIssued = true;
        _adapter.Clear(_pad);
    }

    // Set once Clear() has been called in this session, so an instrument that's streaming
    // readings can tell that it may have lost its setup (older meters reset on a device clear).
    public bool ClearIssued { get; internal set; }

    // Group Execute Trigger (GET), addressed to this device only.
    public void Trigger() => _adapter.Trigger(_pad);

    public void SetTimeout(int timeoutCode) => _adapter.SetTimeout(_pad, timeoutCode);

    // Whether anything is listening at this address - a quick bus check that doesn't involve
    // the instrument's firmware, so it can't time out on a switched-off one.
    public bool HasListener() => _adapter.FindListeners([_pad]).Contains(_pad);
}
