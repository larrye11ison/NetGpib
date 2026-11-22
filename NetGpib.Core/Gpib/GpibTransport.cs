using System.Collections.Concurrent;
using System.Text;

namespace NetGpib.Core.Gpib;

// Wraps the linux-gpib native calls behind an async-friendly API, serialized with a single
// SemaphoreSlim because the GPIB bus is physically one-exchange-at-a-time: concurrent requests
// from Blazor Server must not be allowed to interleave writes/reads on the wire.
public sealed class GpibTransport : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ConcurrentDictionary<int, int> _deviceDescriptors = new();
    private readonly object _initLock = new();
    private readonly string _boardName;
    private int _boardDescriptor = -1;
    private bool _disposed;

    // The adapter and native library only exist on the Pi, so initialization is lazy and
    // happens on first real use - this keeps the project buildable/runnable for UI iteration
    // on a dev machine that doesn't have libgpib at all.
    public GpibTransport(string boardName = "gpib0")
    {
        _boardName = boardName;
    }

    public async Task<bool> CheckListenerAsync(int pad)
    {
        EnsureInitialized();
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(() =>
            {
                var status = NativeGpib.ibln(_boardDescriptor, pad, 0, out short found);
                if ((status & (int)IbSta.Err) != 0)
                    throw new GpibException($"ibln failed for pad {pad}", NativeGpib.ThreadIberr());
                return found != 0;
            }).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task WriteAsync(int pad, string data, int timeoutCode = GpibTimeout.T3s) =>
        RunLockedAsync(pad, timeoutCode, ud =>
        {
            var bytes = Encoding.ASCII.GetBytes(data);
            var status = NativeGpib.ibwrt(ud, bytes, bytes.Length);
            if ((status & (int)IbSta.Err) != 0)
                throw new GpibException($"ibwrt failed for pad {pad}", NativeGpib.ThreadIberr());
            return true;
        });

    public Task<string> ReadAsync(int pad, int timeoutCode = GpibTimeout.T3s, int bufferSize = 512) =>
        RunLockedAsync(pad, timeoutCode, ud => ReadRaw(ud, pad, bufferSize));

    // Selected Device Clear (SDC) - a bus-level protocol reset of the device's parser state
    // machine, independent of whatever ASCII command sequence it thinks it's mid-way through.
    // Useful as a recovery action if a device ever stops responding to commands.
    public Task DeviceClearAsync(int pad) =>
        RunLockedAsync(pad, GpibTimeout.T3s, ud =>
        {
            var status = NativeGpib.ibclr(ud);
            if ((status & (int)IbSta.Err) != 0)
                throw new GpibException($"ibclr failed for pad {pad}", NativeGpib.ThreadIberr());
            return true;
        });

    public Task<string> QueryAsync(int pad, string command, int timeoutCode = GpibTimeout.T3s, int bufferSize = 512) =>
        RunLockedAsync(pad, timeoutCode, ud =>
        {
            var bytes = Encoding.ASCII.GetBytes(command);
            var writeStatus = NativeGpib.ibwrt(ud, bytes, bytes.Length);
            if ((writeStatus & (int)IbSta.Err) != 0)
                throw new GpibException($"ibwrt failed for pad {pad}", NativeGpib.ThreadIberr());

            return ReadRaw(ud, pad, bufferSize);
        });

    private static string ReadRaw(int ud, int pad, int bufferSize)
    {
        var buffer = new byte[bufferSize];
        var readStatus = NativeGpib.ibrd(ud, buffer, buffer.Length);
        if ((readStatus & (int)IbSta.Err) != 0)
            throw new GpibException($"ibrd failed for pad {pad}", NativeGpib.ThreadIberr());

        var count = (int)NativeGpib.ThreadIbcntl();
        return Encoding.ASCII.GetString(buffer, 0, count).TrimEnd('\r', '\n');
    }

    private async Task<T> RunLockedAsync<T>(int pad, int timeoutCode, Func<int, T> action)
    {
        EnsureInitialized();
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(() =>
            {
                var ud = GetOrOpenDevice(pad);
                NativeGpib.ibtmo(ud, timeoutCode);
                return action(ud);
            }).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private int GetOrOpenDevice(int pad) =>
        _deviceDescriptors.GetOrAdd(pad, p =>
        {
            var ud = NativeGpib.ibdev(0, p, 0, GpibTimeout.T3s, sendEoi: 1, eosMode: 0);
            if (ud < 0)
                throw new GpibException($"ibdev failed opening pad {p}", NativeGpib.ThreadIberr());
            return ud;
        });

    private void EnsureInitialized()
    {
        if (_boardDescriptor >= 0)
            return;

        lock (_initLock)
        {
            if (_boardDescriptor >= 0)
                return;

            var ud = NativeGpib.ibfind(_boardName);
            if (ud < 0)
                throw new GpibException($"Failed to find GPIB board '{_boardName}'", NativeGpib.ThreadIberr());
            _boardDescriptor = ud;
        }
    }

    // Takes the bus lock before going offline: calling ibonl while another thread is mid-exchange
    // (e.g. a live-reading loop blocked in ibrd at app shutdown) trips a libgpib assertion
    // (conf_lock_board: conf->has_lock == 0) and aborts the whole process. The lock is
    // deliberately not disposed, so late callers get a clean ObjectDisposedException below
    // instead of racing a disposed semaphore.
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var acquired = _lock.Wait(TimeSpan.FromSeconds(5));
        try
        {
            foreach (var ud in _deviceDescriptors.Values)
                NativeGpib.ibonl(ud, 0);
            _deviceDescriptors.Clear();
        }
        finally
        {
            if (acquired)
                _lock.Release();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
