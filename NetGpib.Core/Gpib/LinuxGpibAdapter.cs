using System.Collections.Concurrent;
using System.Text;

namespace NetGpib.Core.Gpib;

// An adapter handled by linux-gpib (an Agilent 82357B, or any other board in gpib.conf),
// through libgpib. Each board is a separate bus, so several 82357Bs are just several of these.
//
// The adapter and native library only exist on the Pi, so everything is opened lazily on
// first real use - this keeps the project runnable for UI iteration on a dev machine that
// doesn't have libgpib at all.
public sealed class LinuxGpibAdapter(int boardIndex) : IGpibAdapter
{
    private readonly object _initLock = new();
    private readonly ConcurrentDictionary<int, int> _devices = new();
    private int _board = -1;

    public string? Description => $"linux-gpib board gpib{boardIndex}";

    public string Model => LinuxGpibBoards.Model(boardIndex);

    public void EnsureOpen()
    {
        if (_board >= 0)
            return;
        lock (_initLock)
        {
            if (_board >= 0)
                return;
            var ud = NativeGpib.ibfind($"gpib{boardIndex}");
            if (ud < 0)
                throw new GpibException($"Failed to find GPIB board 'gpib{boardIndex}'", NativeGpib.ThreadIberr());
            _board = ud;
        }
    }

    public void SetTimeout(int pad, int timeoutCode) => NativeGpib.ibtmo(Device(pad), timeoutCode);

    public void Write(int pad, byte[] data) =>
        Check(NativeGpib.ibwrt(Device(pad), data, data.Length), "ibwrt", pad);

    public string Read(int pad, int bufferSize)
    {
        var buffer = new byte[bufferSize];
        Check(NativeGpib.ibrd(Device(pad), buffer, buffer.Length), "ibrd", pad);
        var count = (int)NativeGpib.ThreadIbcntl();
        return Encoding.ASCII.GetString(buffer, 0, count).TrimEnd('\r', '\n');
    }

    public byte SerialPoll(int pad)
    {
        Check(NativeGpib.ibrsp(Device(pad), out var statusByte), "ibrsp", pad);
        return statusByte;
    }

    public void Clear(int pad) => Check(NativeGpib.ibclr(Device(pad)), "ibclr", pad);

    public void Trigger(int pad) => Check(NativeGpib.ibtrg(Device(pad)), "ibtrg", pad);

    public IReadOnlySet<int> FindListeners(IReadOnlyCollection<int> pads)
    {
        EnsureOpen();
        var found = new HashSet<int>();
        foreach (var pad in pads)
        {
            var status = NativeGpib.ibln(_board, pad, 0, out short listener);
            if ((status & (int)IbSta.Err) != 0)
            {
                var error = new GpibException($"ibln failed for pad {pad}", NativeGpib.ThreadIberr());
                // A check that failed for one address only: treat it as nobody there.
                if (error.IsAdapterFailure || pads.Count == 1)
                    throw error;
                continue;
            }
            if (listener != 0)
                found.Add(pad);
        }
        return found;
    }

    public bool CanWaitWithoutBus => true;

    public bool WaitForServiceRequest(TimeSpan maxWait, Func<bool> stopping)
    {
        try
        {
            EnsureOpen();
            // The 82357A doesn't always report an SRQ: with the Keithley 199 and the 66332A both
            // streaming, the PSU's SRQs went unnoticed until the 199's next one (both ran at the
            // 199's 5.7/s instead of the PSU's 11/s). The driver reads the SRQ line itself
            // whenever a wait starts or times out, so wait in short slices: an SRQ the adapter
            // does report still wakes us at once, and one it misses is seen within ~10 ms.
            NativeGpib.ibtmo(_board, GpibTimeout.T10ms);
            var until = Environment.TickCount64 + (long)maxWait.TotalMilliseconds;
            do
            {
                var status = NativeGpib.ibwait(_board, (int)(IbSta.Srqi | IbSta.Timo));
                if ((status & (int)IbSta.Err) != 0)
                {
                    Thread.Sleep(100);
                    return false;
                }
                if ((status & (int)IbSta.Srqi) != 0)
                    return true;
            } while (Environment.TickCount64 < until && !stopping());
            return false;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or GpibException)
        {
            Thread.Sleep(1000);
            return false;
        }
    }

    public bool IsServiceRequested() => WaitForServiceRequest(TimeSpan.Zero, () => true);

    private int Device(int pad)
    {
        EnsureOpen();
        return _devices.GetOrAdd(pad, p =>
        {
            var ud = NativeGpib.ibdev(boardIndex, p, 0, GpibTimeout.T3s, sendEoi: 1, eosMode: 0);
            if (ud < 0)
                throw new GpibException($"ibdev failed opening pad {p}", NativeGpib.ThreadIberr());
            return ud;
        });
    }

    private static void Check(int status, string call, int pad)
    {
        if ((status & (int)IbSta.Err) == 0)
            return;
        var iberr = NativeGpib.ThreadIberr();
        throw new GpibException($"{call} failed for pad {pad}{GpibException.Explain(iberr)}", iberr);
    }

    // Called by GpibBus with the bus lock held: going offline while another thread is
    // mid-exchange trips a libgpib assertion and aborts the whole process.
    public void Dispose()
    {
        foreach (var ud in _devices.Values)
            NativeGpib.ibonl(ud, 0);
        _devices.Clear();
    }
}
