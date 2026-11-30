using System.Collections.Concurrent;
using System.Runtime.InteropServices;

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

    // Diagnostics: SRQ dispatcher activity since start.
    private long _wakeups, _srqWakeups, _unclaimedWakeups, _backoffs;
    private readonly ConcurrentDictionary<int, long> _claimsByPad = new();

    public string DispatcherCounters() =>
        $"wakeups {Interlocked.Read(ref _wakeups)}, with SRQ {Interlocked.Read(ref _srqWakeups)}, unclaimed {Interlocked.Read(ref _unclaimedWakeups)}, back-offs {Interlocked.Read(ref _backoffs)}, claims by address "
        + string.Join(" ", _claimsByPad.OrderBy(c => c.Key).Select(c => $"{c.Key}:{c.Value}"));

    // How long a caller waits for the bus before giving up with GpibBusUnavailableException.
    // Normal exchanges take milliseconds to a few seconds; waiting this long means whatever has
    // the bus is stuck (seen when the adapter dropped off USB and its driver crashed mid-write:
    // the thread holding the lock was killed, and every page then waited for ever).
    private static readonly TimeSpan BusWaitLimit = TimeSpan.FromSeconds(20);

    // Who has the bus and since when, for that error message.
    private volatile string _holder = "";
    private long _heldSince;

    // The OS thread currently inside a native call for whoever has the bus (0: none). If the
    // adapter drops off USB mid-call, the linux-gpib driver can crash and the kernel kills that
    // thread: the bus lock is then never released and the driver stays broken until the Pi is
    // rebooted. Seeing that thread gone is how that's recognised (AdapterLost).
    private volatile int _nativeTid;
    private volatile string? _adapterLost;

    // Set (for good) when the adapter's driver has crashed; the reason, for the page.
    public string? AdapterLost => _adapterLost;
    public event Action? AdapterLostChanged;

    public const string AdapterLostMessage =
        "The GPIB adapter was lost: it dropped off USB and its driver crashed. Reboot the Pi to get it back.";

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
        await AcquireAsync($"a check for an instrument at GPIB {pad}").ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(() =>
            {
                using var _ = InNative();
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
            Interlocked.Increment(ref _wakeups);
            if (srq) Interlocked.Increment(ref _srqWakeups);
            if (_stopping)
                break;

            var claimed = false;
            var visited = new List<IServiceRequestHandler>(_handlers.Count);
            // Not a plain Wait(): if the bus is stuck, keep checking for shutdown.
            if (!_lock.Wait(TimeSpan.FromSeconds(1)))
            {
                if (_adapterLost is null)
                    CheckHolder();
                if (_adapterLost is not null)
                    break;
                continue;
            }
            NoteHolder("the reader for pushed readings");
            try
            {
                using var _ = InNative();
                if (_disposed)
                    break;
                foreach (var (pad, handler) in _handlers)
                {
                    visited.Add(handler);
                    try
                    {
                        var ud = GetOrOpenDevice(pad);
                        // Short: a switched-off instrument costs this on every poll until its
                        // stream gives up on it (IsSuspended), and readings are only read once
                        // they're ready.
                        NativeGpib.ibtmo(ud, GpibTimeout.T1s);
                        var session = new GpibSession(ud, pad);
                        if (srq && !handler.IsSuspended)
                        {
                            var status = session.SerialPoll();
                            if ((status & StatusRqs) != 0)
                            {
                                claimed = true;
                                _claimsByPad.AddOrUpdate(pad, 1, (_, n) => n + 1);
                            }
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
                Interlocked.Increment(ref _unclaimedWakeups);
                if (++unclaimed == 10)
                    Console.Error.WriteLine("GPIB: SRQ is asserted by an instrument that isn't being serviced; polling instead.");
                if (unclaimed >= 3)
                {
                    Interlocked.Increment(ref _backoffs);
                    Thread.Sleep(200);
                }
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
            // The 82357A doesn't always report an SRQ: with the Keithley 199 and the 66332A both
            // streaming, the PSU's SRQs went unnoticed until the 199's next one (both ran at the
            // 199's 5.7/s instead of the PSU's 11/s). The driver reads the SRQ line itself
            // whenever a wait starts or times out, so wait in short slices: an SRQ the adapter
            // does report still wakes us at once, and one it misses is seen within ~10 ms.
            NativeGpib.ibtmo(_boardDescriptor, GpibTimeout.T10ms);
            var until = Environment.TickCount64 + 300;
            do
            {
                var status = NativeGpib.ibwait(_boardDescriptor, (int)(IbSta.Srqi | IbSta.Timo));
                if ((status & (int)IbSta.Err) != 0)
                {
                    Thread.Sleep(100);
                    return false;
                }
                if ((status & (int)IbSta.Srqi) != 0)
                    return true;
            } while (Environment.TickCount64 < until && !_stopping);
            return false;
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
        await AcquireAsync($"an exchange with GPIB {pad}").ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            handler = notifyHandler ? _handlers.GetValueOrDefault(pad) : null;
            return await Task.Run(() =>
            {
                using var _ = InNative();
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

    private async Task AcquireAsync(string purpose)
    {
        // Wait in slices, checking that whoever has the bus is still alive.
        var until = Environment.TickCount64 + (long)BusWaitLimit.TotalMilliseconds;
        while (true)
        {
            if (_adapterLost is not null)
                throw new GpibBusUnavailableException(AdapterLostMessage);
            if (await _lock.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false))
                break;
            CheckHolder();
            if (_adapterLost is null && Environment.TickCount64 >= until)
            {
                var heldFor = TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _heldSince));
                throw new GpibBusUnavailableException(
                    $"The GPIB bus has been in use by {_holder} for {heldFor.TotalSeconds:0} s, so {purpose} was given up. "
                    + "If this keeps happening, restart the app (or the Pi): the GPIB adapter or its driver may have stopped responding.");
            }
        }
        if (_adapterLost is not null)
        {
            _lock.Release();
            throw new GpibBusUnavailableException(AdapterLostMessage);
        }
        NoteHolder(purpose);
    }

    // Marks this thread as inside a native call while it has the bus.
    private NativeCall InNative()
    {
        _nativeTid = CurrentOsThreadId();
        return new NativeCall(this);
    }

    private readonly struct NativeCall(GpibTransport transport) : IDisposable
    {
        public void Dispose() => transport._nativeTid = 0;
    }

    // The bus is taken and the thread that was using it no longer exists: the driver crashed
    // under it (see _nativeTid).
    private void CheckHolder()
    {
        var tid = _nativeTid;
        if (tid == 0 || _adapterLost is not null || !OperatingSystem.IsLinux())
            return;
        if (Directory.Exists($"/proc/self/task/{tid}"))
            return;
        if (tid != _nativeTid) // finished meanwhile
            return;
        _adapterLost = AdapterLostMessage;
        Console.Error.WriteLine($"GPIB: {AdapterLostMessage} (the thread using the bus, {tid}, is gone; it was {_holder})");
        try { AdapterLostChanged?.Invoke(); }
        catch (Exception ex) { Console.Error.WriteLine($"GPIB: adapter-lost subscriber failed: {ex.Message}"); }
    }

    private static int CurrentOsThreadId()
    {
        if (!OperatingSystem.IsLinux())
            return 0;
        try { return gettid(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return 0; }
    }

    [DllImport("libc", EntryPoint = "gettid")]
    private static extern int gettid();

    private void NoteHolder(string purpose)
    {
        _holder = purpose;
        Interlocked.Exchange(ref _heldSince, Environment.TickCount64);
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
