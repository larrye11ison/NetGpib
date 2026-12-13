using NetGpib.Core.Gpib;

namespace NetGpib.Core.Instruments.Streaming;

// The readings of one instrument, pushed by the instrument itself (see StreamProtocol) and
// published to whoever is interested: bench cards, the graph, a running programme.
//
// What the instrument is doing follows from who's using it:
//   - Run()  (a bench card's Run button): continuous, every reading published;
//   - Hold() (a running programme): triggered, idle until ReadAsync asks for a reading;
//   - otherwise off, back in its normal mode.
// Continuous wins: ReadAsync while it's running just waits for the next reading.
public sealed class InstrumentStream : IServiceRequestHandler
{
    private const int FailuresBeforeSuspending = 3;
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(5);

    private readonly GpibTransport _transport;
    private readonly StreamProtocol _protocol;

    // How long the instrument can take for a reading before it counts as lost.
    public TimeSpan Patience => _protocol.Patience;
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private readonly object _gate = new();
    private readonly List<TaskCompletionSource<InstrumentReading>> _waiters = new();

    // Filled with the bus held, emptied (to subscribers) without it - see Flush.
    private readonly List<InstrumentReading> _unpublished = new();
    private readonly List<(TaskCompletionSource<InstrumentReading> Waiter, InstrumentReading Reading)> _answered = new();

    private int _runs;
    private int _holds;
    private bool _shutdown;

    // Only touched with the bus held.
    private bool _triggerPending;
    private DateTimeOffset _expectingSince = DateTimeOffset.Now;

    // Consecutive bus errors, and whether it has been given up on as switched off (see
    // OnFault/OnTick). Only touched with the bus held; _suspended also read by ReadAsync.
    private int _failures;
    private volatile bool _suspended;
    private DateTimeOffset _nextProbe;

    private string? _error;
    private bool _stateChanged;

    internal InstrumentStream(GpibTransport transport, StreamProtocol protocol, Type driverType)
    {
        _transport = transport;
        _protocol = protocol;
        DriverType = driverType;
    }

    public int Address => _protocol.Address;
    public Type DriverType { get; }
    public StreamMode Mode => _protocol.Mode;
    public InstrumentReading? Latest { get; private set; }

    // Why readings aren't arriving, or null when they are (or nothing is expected).
    public string? Error
    {
        get { lock (_gate) return _error; }
    }

    // Raised off the bus, on the dispatcher's thread: keep handlers quick (InvokeAsync etc.).
    public event Action<InstrumentReading>? Reading;

    // Mode or Error changed.
    public event Action? StateChanged;

    internal bool IsIdle
    {
        get { lock (_gate) return _runs == 0 && _holds == 0 && _waiters.Count == 0; }
    }

    private StreamMode Desired
    {
        get
        {
            lock (_gate)
            {
                if (_shutdown)
                    return StreamMode.Off;
                if (_runs > 0)
                    return StreamMode.Continuous;
                return _holds > 0 || _waiters.Count > 0 ? StreamMode.Triggered : StreamMode.Off;
            }
        }
    }

    // Continuous readings until the lease is disposed.
    public Lease Run()
    {
        lock (_gate)
            _runs++;
        _ = ApplyAsync();
        return new Lease(this, run: true);
    }

    // Keeps the instrument in triggered mode, so ReadAsync doesn't have to set it up each time.
    public Lease Hold()
    {
        lock (_gate)
            _holds++;
        _ = ApplyAsync();
        return new Lease(this, run: false);
    }

    // A reading taken after this call: triggered now, or the next continuous one.
    public async Task<InstrumentReading> ReadAsync(TimeSpan timeout, CancellationToken cancellation = default)
    {
        var waiter = new TaskCompletionSource<InstrumentReading>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
            _waiters.Add(waiter);
        try
        {
            await ApplyAsync().ConfigureAwait(false);
            if (_suspended)
                throw new InvalidOperationException(Error ?? $"{GpibAddress.Label(Address)} isn't answering.");
            if (Mode == StreamMode.Triggered)
            {
                await _transport.ExecuteForHandlerAsync(Address, s =>
                {
                    if (!_triggerPending && _protocol.Mode == StreamMode.Triggered)
                    {
                        _protocol.Trigger(s);
                        _triggerPending = true;
                        _expectingSince = DateTimeOffset.Now;
                    }
                    return true;
                }).ConfigureAwait(false);
            }
            else if (Mode == StreamMode.Off)
            {
                throw new InvalidOperationException(Error ?? $"{GpibAddress.Label(Address)} isn't streaming.");
            }
            return await waiter.Task.WaitAsync(timeout, cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"No reading from {GpibAddress.Label(Address)} within {timeout.TotalSeconds:0.#} s.");
        }
        finally
        {
            bool idle;
            lock (_gate)
            {
                _waiters.Remove(waiter);
                idle = _runs == 0 && _holds == 0 && _waiters.Count == 0;
            }
            if (idle)
                _ = ApplyAsync();
        }
    }

    // For app shutdown: put the instrument back in its normal mode.
    internal async Task ShutdownAsync()
    {
        lock (_gate)
            _shutdown = true;
        await ApplyAsync().ConfigureAwait(false);
    }

    // Brings the instrument's mode in line with Desired (it can change while this runs).
    private async Task ApplyAsync()
    {
        await _applyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            for (var pass = 0; pass < 3; pass++)
            {
                var desired = Desired;
                if (desired == _protocol.Mode)
                    return;
                try
                {
                    if (desired != StreamMode.Off)
                        _transport.RegisterHandler(Address, this);
                    else
                        _transport.UnregisterHandler(Address, this);

                    await _transport.ExecuteForHandlerAsync(Address, s =>
                    {
                        if (desired == StreamMode.Off)
                        {
                            if (_suspended)
                                _protocol.Abandon(); // nothing there to put back
                            else
                                _protocol.Stop(s);
                        }
                        else
                        {
                            _protocol.Start(s, desired);
                            _triggerPending = false;
                            _expectingSince = DateTimeOffset.Now;
                        }
                        _suspended = false;
                        _failures = 0;
                        return true;
                    }).ConfigureAwait(false);
                    SetError(null);
                }
                catch (Exception ex)
                {
                    _transport.UnregisterHandler(Address, this);
                    var message = desired == StreamMode.Off
                        ? $"Couldn't put {GpibAddress.Label(Address)} back to normal: {ex.Message}"
                        : $"Couldn't start readings from {GpibAddress.Label(Address)}: {ex.Message}";
                    SetError(message);
                    FailWaiters(new InvalidOperationException(message, ex));
                    return;
                }
                finally
                {
                    RaiseStateChanged();
                }
            }
        }
        finally
        {
            _applyLock.Release();
        }
    }

    // ------------------------------------------------------------------ IServiceRequestHandler

    void IServiceRequestHandler.OnStatus(GpibSession session, byte status)
    {
        if (_protocol.Mode == StreamMode.Off)
            return;
        _failures = 0; // it answered the serial poll
        if (_protocol.Service(session, status) is { } reading)
            Received(reading);
    }

    bool IServiceRequestHandler.IsSuspended => _suspended;

    void IServiceRequestHandler.OnTick(GpibSession session)
    {
        if (_suspended)
        {
            ProbeForReturn(session);
            return;
        }

        var mode = _protocol.Mode;
        if (mode != StreamMode.Off)
            _protocol.Tick(session);
        var expecting = mode == StreamMode.Continuous || (mode == StreamMode.Triggered && _triggerPending);
        if (!expecting || DateTimeOffset.Now - _expectingSince < _protocol.Patience)
            return;

        _expectingSince = DateTimeOffset.Now;
        SetError($"No reading for {_protocol.Patience.TotalSeconds:0} s - setting the instrument up again.");
        _protocol.Rearm(session);
        if (_triggerPending)
            _protocol.Trigger(session);
    }

    void IServiceRequestHandler.BeforeExchange(GpibSession session)
    {
        if (_protocol.Mode != StreamMode.Off && !_suspended)
            _protocol.BeforeExchange(session);
    }

    void IServiceRequestHandler.AfterExchange(GpibSession session)
    {
        if (_protocol.Mode == StreamMode.Off || _suspended)
            return;
        var cleared = session.ClearIssued;
        _protocol.AfterExchange(session);
        if (cleared && _triggerPending)
            _protocol.Trigger(session);
    }

    void IServiceRequestHandler.OnFault(Exception error)
    {
        // Bus errors in a row: it's been switched off or unplugged. Stop polling it and
        // setting it up again - each attempt times out with the bus held, and a storm of them
        // was running when the adapter dropped off USB (and its driver crashed) after two
        // streaming meters were switched off. Just check now and then whether it's back.
        if (error is GpibException && ++_failures >= FailuresBeforeSuspending)
        {
            _suspended = true;
            _triggerPending = false;
            _nextProbe = DateTimeOffset.Now + ProbeInterval;
            var message = $"{GpibAddress.Label(Address)} isn't answering (switched off or disconnected?). "
                + $"Checking every {ProbeInterval.TotalSeconds:0} s; readings carry on when it's back.";
            SetError(message);
            FailWaiters(new InvalidOperationException(message, error));
            return;
        }

        SetError(error.Message);
        // Whatever was in flight is probably lost: let the watchdog set it up again soon.
        _expectingSince = DateTimeOffset.Now - _protocol.Patience + TimeSpan.FromSeconds(1);
    }

    // While suspended: a listener check (bus-level, so it can't time out on a dead instrument)
    // every ProbeInterval; once something answers at the address, set it up again.
    private void ProbeForReturn(GpibSession session)
    {
        if (DateTimeOffset.Now < _nextProbe)
            return;
        _nextProbe = DateTimeOffset.Now + ProbeInterval;
        if (!session.HasListener())
            return;

        _suspended = false;
        _failures = 0;
        _expectingSince = DateTimeOffset.Now;
        SetError($"{GpibAddress.Label(Address)} is answering again - setting it up.");
        // A failure here counts towards suspending it again. In triggered mode the next
        // ReadAsync triggers it (waiters were failed when it was suspended).
        _protocol.Rearm(session);
    }

    void IServiceRequestHandler.Flush()
    {
        List<InstrumentReading> readings;
        List<(TaskCompletionSource<InstrumentReading> Waiter, InstrumentReading Reading)> answered;
        bool changed;
        lock (_gate)
        {
            if (_unpublished.Count == 0 && _answered.Count == 0 && !_stateChanged)
                return;
            readings = _unpublished.ToList();
            answered = _answered.ToList();
            _unpublished.Clear();
            _answered.Clear();
            changed = _stateChanged;
            _stateChanged = false;
        }

        foreach (var (waiter, reading) in answered)
            waiter.TrySetResult(reading);
        foreach (var reading in readings)
            Reading?.Invoke(reading);
        if (changed)
            StateChanged?.Invoke();
    }

    // ------------------------------------------------------------------ helpers

    private void Received(InstrumentReading reading)
    {
        _failures = 0;
        _triggerPending = false;
        _expectingSince = DateTimeOffset.Now;
        Latest = reading;
        lock (_gate)
        {
            _unpublished.Add(reading);
            foreach (var waiter in _waiters)
                _answered.Add((waiter, reading));
            if (_error is not null)
            {
                _error = null;
                _stateChanged = true;
            }
        }
    }

    private void SetError(string? error)
    {
        lock (_gate)
        {
            if (_error == error)
                return;
            _error = error;
            _stateChanged = true;
        }
    }

    private void RaiseStateChanged()
    {
        lock (_gate)
            _stateChanged = false;
        StateChanged?.Invoke();
    }

    private void FailWaiters(Exception error)
    {
        List<TaskCompletionSource<InstrumentReading>> waiters;
        lock (_gate)
            waiters = _waiters.ToList();
        foreach (var waiter in waiters)
            waiter.TrySetException(error);
    }

    private void Release(bool run)
    {
        lock (_gate)
        {
            if (run)
                _runs = Math.Max(0, _runs - 1);
            else
                _holds = Math.Max(0, _holds - 1);
        }
    }

    // Disposing it gives up that use of the stream; the instrument goes back to normal when
    // nothing else is using it.
    public sealed class Lease : IDisposable, IAsyncDisposable
    {
        private InstrumentStream? _stream;
        private readonly bool _run;

        internal Lease(InstrumentStream stream, bool run)
        {
            _stream = stream;
            _run = run;
        }

        public InstrumentStream Stream => _stream ?? throw new ObjectDisposedException(nameof(Lease));

        public void Dispose() => _ = DisposeAsync().AsTask();

        public async ValueTask DisposeAsync()
        {
            var stream = Interlocked.Exchange(ref _stream, null);
            if (stream is null)
                return;
            stream.Release(_run);
            await stream.ApplyAsync().ConfigureAwait(false);
        }
    }
}
