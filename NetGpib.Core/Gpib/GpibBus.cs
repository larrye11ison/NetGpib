using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace NetGpib.Core.Gpib;

// One GPIB bus: its adapter behind an async-friendly API, serialized with a SemaphoreSlim
// because a GPIB bus is physically one-exchange-at-a-time: concurrent requests from Blazor
// Server must not be allowed to interleave writes/reads on the wire. Each bus has its own lock
// and its own SRQ dispatcher, so a slow instrument on one bus never holds up another.
//
// Instruments that push their readings (see IServiceRequestHandler) are serviced by a
// dispatcher thread that waits for SRQ *without* the lock where the adapter allows it, so while
// those instruments are busy measuring the bus is free for everything else.
public sealed class GpibBus : IDisposable
{
    private const byte StatusRqs = 1 << 6;

    private readonly IGpibAdapter _adapter;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ConcurrentDictionary<int, IServiceRequestHandler> _handlers = new();
    private readonly AutoResetEvent _handlersChanged = new(false);
    private readonly object _dispatcherLock = new();

    // Diagnostics: SRQ dispatcher activity since start.
    private long _wakeups, _srqWakeups, _unclaimedWakeups, _backoffs;
    private readonly ConcurrentDictionary<int, long> _claimsByPad = new();

    // How long a caller waits for the bus before giving up with GpibBusUnavailableException.
    // Normal exchanges take milliseconds to a few seconds; waiting this long means whatever has
    // the bus is stuck (seen when the adapter dropped off USB and its driver crashed mid-write:
    // the thread holding the lock was killed, and every page then waited for ever).
    private static readonly TimeSpan BusWaitLimit = TimeSpan.FromSeconds(20);

    // Who has the bus and since when, for that error message.
    private volatile string _holder = "";
    private long _heldSince;

    // The OS thread currently inside an adapter call for whoever has the bus (0: none). If a
    // linux-gpib adapter drops off USB mid-call, its driver can crash and the kernel kills that
    // thread: the bus lock is then never released and the driver stays broken until the Pi is
    // rebooted. Seeing that thread gone is how that's recognised (AdapterLost).
    private volatile int _nativeTid;
    private volatile string? _adapterLost;

    // The last adapter failure (unplugged, not answering), cleared by the next exchange that
    // works. Unlike AdapterLost, the bus can come back from this by itself.
    private volatile string? _offline;

    private Thread? _dispatcher;
    private volatile bool _stopping;
    private bool _disposed;

    public GpibBus(GpibBusOptions options, IGpibAdapter adapter)
    {
        Options = options;
        _adapter = adapter;
    }

    public GpibBusOptions Options { get; }
    public int Id => Options.Id;
    public string Name => Options.Name;
    public string? AdapterDescription => _adapter.Description;

    // The adapter itself, for what only one kind can tell (e.g. an AR488's port and name).
    public IGpibAdapter Adapter => _adapter;

    // Something is streaming readings from an instrument on this bus.
    public bool IsStreaming => !_handlers.IsEmpty;

    // When an exchange last worked (the adapter answered), or null if none has yet.
    public DateTimeOffset? LastWorked { get; private set; }

    public string AdapterLostMessage =>
        $"The GPIB adapter for {Name} was lost: it dropped off USB and its driver crashed. Reboot the Pi to get it back.";

    // Set (for good) when the adapter's driver has crashed; the reason, for the page.
    public string? AdapterLost => _adapterLost;

    // Why this bus isn't working right now, or null if it is (as far as anyone knows).
    public string? Problem => _adapterLost ?? _offline;

    // AdapterLost or Problem changed.
    public event Action? StatusChanged;

    public string DispatcherCounters() =>
        $"{Name}: wakeups {Interlocked.Read(ref _wakeups)}, with SRQ {Interlocked.Read(ref _srqWakeups)}, unclaimed {Interlocked.Read(ref _unclaimedWakeups)}, back-offs {Interlocked.Read(ref _backoffs)}, claims by address "
        + string.Join(" ", _claimsByPad.OrderBy(c => c.Key).Select(c => $"{c.Key}:{c.Value}"));

    // Which of these primary addresses have a listener.
    public async Task<IReadOnlySet<int>> FindListenersAsync(IReadOnlyCollection<int> pads)
    {
        await AcquireAsync($"a search for instruments on {Name}").ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(() => Tracked(() => _adapter.FindListeners(pads))).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    // Something done to the adapter itself (e.g. storing a new name in it), with the bus to
    // itself, like a scan.
    public async Task<T> WithAdapterAsync<T>(string what, Func<IGpibAdapter, T> action)
    {
        await AcquireAsync($"{what} on {Name}").ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await Task.Run(() => Tracked(() => action(_adapter))).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    internal Task<T> ExecuteAsync<T>(int address, Func<GpibSession, T> exchange, int timeoutCode, bool notifyHandler) =>
        RunLockedAsync(address, timeoutCode, exchange, notifyHandler);

    // ------------------------------------------------------------------ service requests

    // One handler per address. Starts the SRQ dispatcher on first use.
    internal void RegisterHandler(int address, IServiceRequestHandler handler)
    {
        ThrowIfDisposed();
        _handlers[address] = handler;
        lock (_dispatcherLock)
        {
            if (_dispatcher is null)
            {
                _dispatcher = new Thread(DispatchLoop) { IsBackground = true, Name = $"GPIB SRQ dispatcher ({Name})" };
                _dispatcher.Start();
            }
        }
        _handlersChanged.Set();
    }

    internal void UnregisterHandler(int address, IServiceRequestHandler handler) =>
        _handlers.TryRemove(KeyValuePair.Create(address, handler));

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
                foreach (var (address, handler) in _handlers)
                {
                    visited.Add(handler);
                    try
                    {
                        var session = new GpibSession(_adapter, address);
                        // Short: a switched-off instrument costs this on every poll until its
                        // stream gives up on it (IsSuspended), and readings are only read once
                        // they're ready.
                        session.SetTimeout(GpibTimeout.T1s);
                        if (srq && !handler.IsSuspended)
                        {
                            var status = session.SerialPoll();
                            if ((status & StatusRqs) != 0)
                            {
                                claimed = true;
                                _claimsByPad.AddOrUpdate(address, 1, (_, n) => n + 1);
                            }
                            handler.OnStatus(session, status);
                        }
                        handler.OnTick(session);
                    }
                    catch (Exception ex)
                    {
                        NoteFailure(ex);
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
                    Console.Error.WriteLine($"GPIB: SRQ on {Name} is asserted by an instrument that isn't being serviced; polling instead.");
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

    // Blocks for up to ~300 ms (without the bus lock where the adapter allows). True when SRQ
    // is asserted.
    private bool WaitForServiceRequest()
    {
        var maxWait = TimeSpan.FromMilliseconds(300);
        if (_adapter.CanWaitWithoutBus)
            return _adapter.WaitForServiceRequest(maxWait, () => _stopping);

        // Polled (AR488): one quick check of the SRQ line at a time, giving the bus back in
        // between so other exchanges aren't held up.
        var until = Environment.TickCount64 + (long)maxWait.TotalMilliseconds;
        do
        {
            if (!_lock.Wait(TimeSpan.FromSeconds(1)))
                return false;
            bool srq;
            try
            {
                NoteHolder("the SRQ check");
                srq = Tracked(_adapter.IsServiceRequested);
            }
            catch (Exception ex)
            {
                NoteFailure(ex);
                srq = false;
            }
            finally
            {
                _lock.Release();
            }
            if (srq)
                return true;
            Thread.Sleep(_offline is null ? 15 : 1000);
        } while (Environment.TickCount64 < until && !_stopping);
        return false;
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

    private async Task<T> RunLockedAsync<T>(int address, int timeoutCode, Func<GpibSession, T> exchange, bool notifyHandler)
    {
        IServiceRequestHandler? handler = null;
        await AcquireAsync($"an exchange with {GpibAddress.Label(address)}").ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            handler = notifyHandler ? _handlers.GetValueOrDefault(address) : null;
            return await Task.Run(() => Tracked(() =>
            {
                var session = new GpibSession(_adapter, address);
                if (handler is not null)
                {
                    session.SetTimeout(GpibTimeout.T3s);
                    Notify(handler, h => h.BeforeExchange(session));
                    session.ClearIssued = false; // only clears by the exchange itself count
                }
                session.SetTimeout(timeoutCode);
                try
                {
                    return exchange(session);
                }
                finally
                {
                    if (handler is not null)
                    {
                        session.SetTimeout(GpibTimeout.T3s);
                        Notify(handler, h => h.AfterExchange(session));
                    }
                }
            })).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
            if (handler is not null)
                Flush(handler);
        }
    }

    // Runs an adapter call (with the bus held), keeping track of whether the adapter works.
    private T Tracked<T>(Func<T> call)
    {
        using var _ = InNative();
        try
        {
            var result = call();
            NoteSuccess();
            return result;
        }
        catch (Exception ex)
        {
            NoteFailure(ex);
            throw;
        }
    }

    private void NoteSuccess()
    {
        LastWorked = DateTimeOffset.Now;
        if (_offline is null)
            return;
        _offline = null;
        Console.Error.WriteLine($"GPIB: {Name} is working again.");
        RaiseStatusChanged();
    }

    // Any GPIB error that isn't an adapter failure means the adapter answered, so it's there.
    private void NoteFailure(Exception ex)
    {
        if (ex is GpibException { IsAdapterFailure: true } or DllNotFoundException)
        {
            var message = $"{Name}: {ex.Message}";
            if (_offline == message)
                return;
            _offline = message;
            Console.Error.WriteLine($"GPIB: {message}");
            RaiseStatusChanged();
        }
        else if (ex is GpibException)
        {
            NoteSuccess();
        }
    }

    private void RaiseStatusChanged()
    {
        try { StatusChanged?.Invoke(); }
        catch (Exception ex) { Console.Error.WriteLine($"GPIB: bus status subscriber failed: {ex.Message}"); }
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
                    $"{Name} has been in use by {_holder} for {heldFor.TotalSeconds:0} s, so {purpose} was given up. "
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

    // Marks this thread as inside an adapter call while it has the bus.
    private NativeCall InNative()
    {
        _nativeTid = CurrentOsThreadId();
        return new NativeCall(this);
    }

    private readonly struct NativeCall(GpibBus bus) : IDisposable
    {
        public void Dispose() => bus._nativeTid = 0;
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
        RaiseStatusChanged();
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

    // Stops the SRQ dispatcher, then takes the bus lock before closing the adapter: calling
    // ibonl while another thread is mid-exchange (e.g. a live-reading loop blocked in ibrd at
    // app shutdown) trips a libgpib assertion (conf_lock_board: conf->has_lock == 0) and aborts
    // the whole process. The lock is deliberately not disposed, so late callers get a clean
    // ObjectDisposedException instead of racing a disposed semaphore.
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
            _adapter.Dispose();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        finally
        {
            if (acquired)
                _lock.Release();
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
