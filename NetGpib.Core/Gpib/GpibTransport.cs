using System.Collections.Concurrent;

namespace NetGpib.Core.Gpib;

// Wraps the linux-gpib native calls behind an async-friendly API, serialized with a single
// SemaphoreSlim because the GPIB bus is physically one-exchange-at-a-time: concurrent requests
// from Blazor Server must not be allowed to interleave writes/reads on the wire.
//
// Instruments that push their readings (see IServiceRequestHandler) are serviced by a
// dispatcher thread that waits for SRQ *without* the lock, so while those instruments are busy
// measuring the bus is free for everything else.
public sealed class GpibTransport : IDisposable
{
    private const byte StatusRqs = 1 << 6;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ConcurrentDictionary<int, int> _deviceDescriptors = new();
    private readonly ConcurrentDictionary<int, IServiceRequestHandler> _handlers = new();
    private readonly AutoResetEvent _handlersChanged = new(false);
    private readonly object _initLock = new();
    private readonly string _boardName;
    private int _boardDescriptor = -1;
    private Thread? _dispatcher;
    private volatile bool _stopping;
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

    // Runs a multi-step exchange with exclusive use of the bus for its whole duration - see
    // GpibSession. The single-operation methods below are shorthands for one-step sessions.
    // If the instrument is streaming readings, its handler is told before and after.
    public Task<T> ExecuteAsync<T>(int pad, Func<GpibSession, T> exchange, int timeoutCode = GpibTimeout.T3s) =>
        RunLockedAsync(pad, timeoutCode, exchange, notifyHandler: true);

    // For a streaming instrument's own exchanges (starting, stopping, triggering): the same as
    // ExecuteAsync but without telling its handler, which is the one asking.
    internal Task<T> ExecuteForHandlerAsync<T>(int pad, Func<GpibSession, T> exchange, int timeoutCode = GpibTimeout.T3s) =>
        RunLockedAsync(pad, timeoutCode, exchange, notifyHandler: false);

    public Task WriteAsync(int pad, string data, int timeoutCode = GpibTimeout.T3s) =>
        ExecuteAsync(pad, s => { s.Write(data); return true; }, timeoutCode);

    public Task<string> ReadAsync(int pad, int timeoutCode = GpibTimeout.T3s, int bufferSize = 512) =>
        ExecuteAsync(pad, s => s.Read(bufferSize), timeoutCode);

    // Selected Device Clear (SDC) - a bus-level protocol reset of the device's parser state
    // machine, independent of whatever ASCII command sequence it thinks it's mid-way through.
    // Useful as a recovery action if a device ever stops responding to commands.
    public Task DeviceClearAsync(int pad) =>
        ExecuteAsync(pad, s => { s.Clear(); return true; });

    public Task<string> QueryAsync(int pad, string command, int timeoutCode = GpibTimeout.T3s, int bufferSize = 512) =>
        ExecuteAsync(pad, s => s.Query(command, bufferSize), timeoutCode);

    // ------------------------------------------------------------------ service requests

    // One handler per address. Starts the SRQ dispatcher on first use.
    internal void RegisterHandler(int pad, IServiceRequestHandler handler)
    {
        ThrowIfDisposed();
        EnsureInitialized();
        _handlers[pad] = handler;
        lock (_initLock)
        {
            if (_dispatcher is null)
            {
                _dispatcher = new Thread(DispatchLoop) { IsBackground = true, Name = "GPIB SRQ dispatcher" };
                _dispatcher.Start();
            }
        }
        _handlersChanged.Set();
    }

    internal void UnregisterHandler(int pad, IServiceRequestHandler handler) =>
        _handlers.TryRemove(KeyValuePair.Create(pad, handler));

    private void DispatchLoop()
    {
        var unclaimed = 0;
        while (!_stopping)
        {
            if (_handlers.IsEmpty)
            {
                _handlersChanged.WaitOne(TimeSpan.FromSeconds(1));
                continue;
            }

            var srq = WaitForServiceRequest();
            if (_stopping)
                break;

            var claimed = false;
            var visited = new List<IServiceRequestHandler>(_handlers.Count);
            _lock.Wait();
            try
            {
                if (_disposed)
                    break;
                foreach (var (pad, handler) in _handlers)
                {
                    visited.Add(handler);
                    try
                    {
                        var ud = GetOrOpenDevice(pad);
                        NativeGpib.ibtmo(ud, GpibTimeout.T3s);
                        var session = new GpibSession(ud, pad);
                        if (srq)
                        {
                            var status = session.SerialPoll();
                            claimed |= (status & StatusRqs) != 0;
                            handler.OnStatus(session, status);
                        }
                        handler.OnTick(session);
                    }
                    catch (Exception ex)
                    {
                        handler.OnFault(ex);
                    }
                }
            }
            finally
            {
                _lock.Release();
            }

            foreach (var handler in visited)
                Flush(handler);

            // SRQ held by something nobody here is servicing (an instrument we aren't streaming
            // from, or one that asserts SRQ at power-on): don't spin on it - fall back to
            // checking a few times a second until it goes away.
            if (srq && !claimed)
            {
                if (++unclaimed == 10)
                    Console.Error.WriteLine("GPIB: SRQ is asserted by an instrument that isn't being serviced; polling instead.");
                if (unclaimed >= 3)
                    Thread.Sleep(200);
            }
            else
            {
                unclaimed = 0;
            }
        }
    }

    // Blocks for up to ~300 ms without the bus lock. True when SRQ is asserted.
    private bool WaitForServiceRequest()
    {
        try
        {
            NativeGpib.ibtmo(_boardDescriptor, GpibTimeout.T300ms);
            var status = NativeGpib.ibwait(_boardDescriptor, (int)(IbSta.Srqi | IbSta.Timo));
            if ((status & (int)IbSta.Err) != 0)
            {
                Thread.Sleep(100);
                return false;
            }
            return (status & (int)IbSta.Srqi) != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Thread.Sleep(1000);
            return false;
        }
    }

    private static void Flush(IServiceRequestHandler handler)
    {
        try
        {
            handler.Flush();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"GPIB: reading subscriber failed: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ plumbing

    private async Task<T> RunLockedAsync<T>(int pad, int timeoutCode, Func<GpibSession, T> exchange, bool notifyHandler)
    {
        EnsureInitialized();
        IServiceRequestHandler? handler = null;
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            handler = notifyHandler ? _handlers.GetValueOrDefault(pad) : null;
            return await Task.Run(() =>
            {
                var ud = GetOrOpenDevice(pad);
                var session = new GpibSession(ud, pad);
                if (handler is not null)
                {
                    NativeGpib.ibtmo(ud, GpibTimeout.T3s);
                    Notify(handler, h => h.BeforeExchange(session));
                    session.ClearIssued = false; // only clears by the exchange itself count
                }
                NativeGpib.ibtmo(ud, timeoutCode);
                try
                {
                    return exchange(session);
                }
                finally
                {
                    if (handler is not null)
                    {
                        NativeGpib.ibtmo(ud, GpibTimeout.T3s);
                        Notify(handler, h => h.AfterExchange(session));
                    }
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
            if (handler is not null)
                Flush(handler);
        }
    }

    private static void Notify(IServiceRequestHandler handler, Action<IServiceRequestHandler> call)
    {
        try
        {
            call(handler);
        }
        catch (Exception ex)
        {
            handler.OnFault(ex);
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

    // Stops the SRQ dispatcher, then takes the bus lock before going offline: calling ibonl
    // while another thread is mid-exchange (e.g. a live-reading loop blocked in ibrd at app
    // shutdown) trips a libgpib assertion (conf_lock_board: conf->has_lock == 0) and aborts the
    // whole process. The lock is deliberately not disposed, so late callers get a clean
    // ObjectDisposedException below instead of racing a disposed semaphore.
    public void Dispose()
    {
        if (_disposed) return;
        _stopping = true;
        _handlersChanged.Set();
        _dispatcher?.Join(TimeSpan.FromSeconds(2));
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
