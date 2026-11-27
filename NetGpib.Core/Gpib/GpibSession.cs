using System.Text;

namespace NetGpib.Core.Gpib;

// Exclusive access to one device for the duration of a GpibTransport.ExecuteAsync callback.
// Everything done through a session happens under a single hold of the bus lock, so a
// multi-step exchange (e.g. write a command, wait for it, serial poll, drain the error queue)
// can't be interleaved with another component's query to the same instrument - which would
// otherwise let that query's reply, or its error, be attributed to the wrong command.
//
// Methods are synchronous on purpose: they're blocking native calls, already running on a
// thread-pool thread inside ExecuteAsync.
public sealed class GpibSession
{
    private readonly int _ud;

    internal GpibSession(int ud, int address)
    {
        _ud = ud;
        Address = address;
    }

    public int Address { get; }

    public void Write(string data)
    {
        var bytes = Encoding.ASCII.GetBytes(data);
        Check(NativeGpib.ibwrt(_ud, bytes, bytes.Length), "ibwrt");
    }

    public string Read(int bufferSize = 512)
    {
        var buffer = new byte[bufferSize];
        Check(NativeGpib.ibrd(_ud, buffer, buffer.Length), "ibrd");
        var count = (int)NativeGpib.ThreadIbcntl();
        return Encoding.ASCII.GetString(buffer, 0, count).TrimEnd('\r', '\n');
    }

    public string Query(string command, int bufferSize = 512)
    {
        Write(command);
        return Read(bufferSize);
    }

    // Serial poll: the device's IEEE 488 status byte, read out-of-band (not through the reply
    // queue), so it can never get out of step with query/response traffic.
    public byte SerialPoll()
    {
        Check(NativeGpib.ibrsp(_ud, out var statusByte), "ibrsp");
        return statusByte;
    }

    // Selected Device Clear (SDC) - bus-level reset of the device's message exchange: flushes
    // its input buffer and any unread reply. On IEEE 488.2 instruments it does not change
    // settings; on some older instruments it can reset to power-on state.
    public void Clear()
    {
        ClearIssued = true;
        Check(NativeGpib.ibclr(_ud), "ibclr");
    }

    // Set once Clear() has been called in this session, so an instrument that's streaming
    // readings can tell that it may have lost its setup (older meters reset on a device clear).
    public bool ClearIssued { get; internal set; }

    // Group Execute Trigger (GET), addressed to this device only.
    public void Trigger() => Check(NativeGpib.ibtrg(_ud), "ibtrg");

    public void SetTimeout(int timeoutCode) => NativeGpib.ibtmo(_ud, timeoutCode);

    // Whether anything is listening at this address - a quick bus check that doesn't involve
    // the instrument's firmware, so it can't time out on a switched-off one.
    public bool HasListener()
    {
        Check(NativeGpib.ibln(_ud, Address, 0, out short found), "ibln");
        return found != 0;
    }

    private void Check(int status, string call)
    {
        if ((status & (int)IbSta.Err) == 0)
            return;
        var iberr = NativeGpib.ThreadIberr();
        throw new GpibException($"{call} failed for pad {Address}{GpibException.Explain(iberr)}", iberr);
    }
}
