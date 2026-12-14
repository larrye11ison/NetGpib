namespace NetGpib.Core.Gpib;

// Every GPIB bus on the Pi, behind one API addressed by instrument address (see GpibAddress:
// bus number * 100 + primary address). Each call goes to that address's bus, which has its own
// lock and SRQ dispatcher (GpibBus), so the buses work independently: one that's slow, stuck or
// unplugged doesn't hold up the others.
//
// Adapters connect lazily on first real use, so this is safe to create even off the Pi (e.g.
// UI layout iteration on a machine with no adapters or libgpib).
public sealed class GpibTransport : IDisposable
{
    public const int MaxBusId = 20;

    private readonly object _gate = new();
    private volatile IReadOnlyDictionary<int, GpibBus> _buses = new Dictionary<int, GpibBus>();

    public GpibTransport(IEnumerable<GpibBusOptions> buses)
    {
        foreach (var options in buses)
            AddBus(options);
        UpdateNames();
    }

    public GpibTransport() : this(GpibBusOptions.Default)
    {
    }

    // Which serial ports the buses (and searches for adapters) have open.
    public SerialPortClaims SerialPorts { get; } = new();

    private IGpibAdapter CreateAdapter(GpibBusOptions options) => options.Kind.Trim().ToLowerInvariant() switch
    {
        GpibBusKinds.LinuxGpib => new LinuxGpibAdapter(options.Board),
        GpibBusKinds.Ar488 => string.IsNullOrWhiteSpace(options.Port) && string.IsNullOrWhiteSpace(options.IdName)
            ? throw new InvalidOperationException($"GPIB bus {options.Id} ({options.Name}): an AR488 needs a Port or an IdName.")
            : new Ar488Adapter(options.Port, options.IdName, options.Baud, SerialPorts, $"GPIB bus {options.Id}"),
        GpibBusKinds.Prologix => string.IsNullOrWhiteSpace(options.Host)
            ? throw new InvalidOperationException($"GPIB bus {options.Id} ({options.Name}): a Prologix needs a Host.")
            : new PrologixEthernetAdapter(options.Host, options.TcpPort),
        _ => throw new InvalidOperationException(
            $"GPIB bus {options.Id} ({options.Name}): unknown kind \"{options.Kind}\" (expected {GpibBusKinds.LinuxGpib}, {GpibBusKinds.Ar488} or {GpibBusKinds.Prologix})."),
    };

    public IReadOnlyList<GpibBus> Buses => _buses.Values.OrderBy(b => b.Id).ToList();

    public GpibBus? FindBus(int id) => _buses.GetValueOrDefault(id);

    public GpibBus BusFor(int address) =>
        _buses.TryGetValue(GpibAddress.BusOf(address), out var bus)
            ? bus
            : throw new GpibBusUnavailableException($"There's no GPIB bus {GpibAddress.BusOf(address)} configured (address {address}).");

    // Adds a bus while the app runs. It has its own lock and dispatcher, so the buses already
    // in use aren't affected. Its adapter connects on first use.
    public GpibBus AddBus(GpibBusOptions options)
    {
        if (options.Id is < 0 or > MaxBusId)
            throw new InvalidOperationException($"GPIB bus id {options.Id} is out of range (0-{MaxBusId}).");
        if (string.IsNullOrWhiteSpace(options.Name))
            options.Name = options.Id == 0 ? "82357B" : $"Bus {options.Id}";
        GpibBus bus;
        lock (_gate)
        {
            if (_buses.ContainsKey(options.Id))
                throw new InvalidOperationException($"GPIB bus id {options.Id} is configured more than once.");
            bus = new GpibBus(options, CreateAdapter(options));
            bus.StatusChanged += () =>
            {
                UpdateNames();
                BusStatusChanged?.Invoke();
            };
            _buses = new Dictionary<int, GpibBus>(_buses) { [options.Id] = bus };
            UpdateNames();
        }
        BusesChanged?.Invoke();
        return bus;
    }

    // Takes a bus out of use and closes its adapter (letting go of its serial port). Refused
    // while anything is streaming readings from it.
    public void RemoveBus(int id)
    {
        GpibBus bus;
        lock (_gate)
        {
            if (!_buses.TryGetValue(id, out bus!))
                return;
            if (bus.IsStreaming)
                throw new InvalidOperationException($"{bus.Name} has instruments sending live readings; stop them first.");
            var rest = new Dictionary<int, GpibBus>(_buses);
            rest.Remove(id);
            _buses = rest;
            UpdateNames();
        }
        bus.Dispose();
        BusesChanged?.Invoke();
        BusStatusChanged?.Invoke();
    }

    // Labels (GpibAddress): bus names and adapter models. Again on status changes, since a
    // linux-gpib adapter's model is only known while it's plugged in.
    private void UpdateNames() =>
        GpibAddress.SetBuses(_buses.Values.ToDictionary(b => b.Id, b => (b.Name, b.Adapter.Model)));

    // A new name for a bus, and (an AR488 found by name) the name its adapter now has. The bus
    // number, and so its instruments' addresses, stay the same.
    public void RenameBus(int id, string name, string? idName)
    {
        lock (_gate)
        {
            var bus = FindBus(id) ?? throw new InvalidOperationException($"There's no bus {id}.");
            bus.Options.Name = name;
            if (idName is not null)
                bus.Options.IdName = idName;
            UpdateNames();
        }
        BusesChanged?.Invoke();
    }

    // A bus was added or removed.
    public event Action? BusesChanged;

    // A bus's adapter was lost for good, or went offline or came back.
    public event Action? BusStatusChanged;

    // Every bus's adapter-lost message (they need the Pi rebooted).
    public IReadOnlyList<string> AdaptersLost =>
        Buses.Select(b => b.AdapterLost).OfType<string>().ToList();

    public string DispatcherCounters() => string.Join("; ", Buses.Select(b => b.DispatcherCounters()));

    public async Task<bool> CheckListenerAsync(int address)
    {
        var pad = GpibAddress.PadOf(address);
        return (await BusFor(address).FindListenersAsync([pad]).ConfigureAwait(false)).Contains(pad);
    }

    // Runs a multi-step exchange with exclusive use of the bus for its whole duration - see
    // GpibSession. The single-operation methods below are shorthands for one-step sessions.
    // If the instrument is streaming readings, its handler is told before and after.
    public Task<T> ExecuteAsync<T>(int address, Func<GpibSession, T> exchange, int timeoutCode = GpibTimeout.T3s) =>
        BusFor(address).ExecuteAsync(address, exchange, timeoutCode, notifyHandler: true);

    // For a streaming instrument's own exchanges (starting, stopping, triggering): the same as
    // ExecuteAsync but without telling its handler, which is the one asking.
    internal Task<T> ExecuteForHandlerAsync<T>(int address, Func<GpibSession, T> exchange, int timeoutCode = GpibTimeout.T3s) =>
        BusFor(address).ExecuteAsync(address, exchange, timeoutCode, notifyHandler: false);

    public Task WriteAsync(int address, string data, int timeoutCode = GpibTimeout.T3s) =>
        ExecuteAsync(address, s => { s.Write(data); return true; }, timeoutCode);

    public Task<string> ReadAsync(int address, int timeoutCode = GpibTimeout.T3s, int bufferSize = 512) =>
        ExecuteAsync(address, s => s.Read(bufferSize), timeoutCode);

    // Selected Device Clear (SDC) - a bus-level protocol reset of the device's parser state
    // machine, independent of whatever ASCII command sequence it thinks it's mid-way through.
    // Useful as a recovery action if a device ever stops responding to commands.
    public Task DeviceClearAsync(int address) =>
        ExecuteAsync(address, s => { s.Clear(); return true; });

    public Task<string> QueryAsync(int address, string command, int timeoutCode = GpibTimeout.T3s, int bufferSize = 512) =>
        ExecuteAsync(address, s => s.Query(command, bufferSize), timeoutCode);

    internal void RegisterHandler(int address, IServiceRequestHandler handler) =>
        BusFor(address).RegisterHandler(address, handler);

    internal void UnregisterHandler(int address, IServiceRequestHandler handler)
    {
        if (_buses.TryGetValue(GpibAddress.BusOf(address), out var bus))
            bus.UnregisterHandler(address, handler);
    }

    public void Dispose()
    {
        foreach (var bus in _buses.Values)
            bus.Dispose();
    }
}
