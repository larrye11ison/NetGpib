using NetGpib.Core.Gpib;

namespace NetGpib.Core.Discovery;

// An adapter found by AdapterDiscovery.FindAsync that isn't a bus yet (or is one that's
// configured already: InBusId).
public sealed record AdapterCandidate(
    string Kind,
    // What it is, e.g. "AR488 \"UTAH\"" or "linux-gpib board gpib0 (agilent_82357a)".
    string Label,
    // AR488: the device (/dev/ttyUSB1) and its by-path name; linux-gpib: the board.
    string? Port,
    string? StablePort,
    int? Board,
    string? Version,
    string? StoredName,
    // AR488: the speed it answered at.
    int Baud,
    // linux-gpib: whether an Agilent/Keysight USB adapter is plugged in at all.
    bool Present,
    // This is the adapter of a bus that's already configured.
    int? InBusId,
    string? Note)
{
    public bool CanAdd => InBusId is null;
}

// Finds GPIB adapters that aren't in use yet and adds them as buses, without disturbing the
// buses already in use:
// - AR488s: only serial ports that no bus has open (SerialPortClaims) and that no bus is
//   configured to use, and only on USB serial chips Arduino boards use (SerialPortFinder).
//   Each is opened (which resets the board), asked ++ver and ++id name, and closed.
// - linux-gpib: the boards in /etc/gpib.conf that no bus uses; nothing is opened.
// A new bus gets its own lock and dispatcher (GpibTransport.AddBus), so adding one doesn't
// touch the others either.
public sealed class AdapterDiscovery(GpibTransport transport, GpibConfigStore store)
{
    // The speeds an AR488 is tried at: the firmware default first, then a faster build.
    private static readonly IReadOnlyList<int> Ar488Bauds = Ar488Adapter.KnownBauds;

    public async Task<IReadOnlyList<AdapterCandidate>> FindAsync()
    {
        var buses = transport.Buses;
        var result = new List<AdapterCandidate>();

        // Ports configured for a bus (whether or not it has them open right now).
        var configuredPorts = buses
            .Where(b => IsAr488(b.Options) && !string.IsNullOrWhiteSpace(b.Options.Port))
            .Select(b => SerialPortFinder.RealPath(b.Options.Port!))
            .ToHashSet();
        var free = SerialPortFinder.Candidates()
            .Where(c => !transport.SerialPorts.IsClaimed(c.Path) && !configuredPorts.Contains(c.Path))
            .ToList();
        var probes = await Task.WhenAll(free.Select(c => Task.Run(() => (c, probe: Probe(c.Path)))));
        foreach (var (port, probe) in probes)
        {
            if (probe is not { } p)
                continue;
            var found = p.Id;
            var owner = found.Name is null ? null
                : buses.FirstOrDefault(b => IsAr488(b.Options) && string.Equals(b.Options.IdName, found.Name, StringComparison.OrdinalIgnoreCase));
            result.Add(new AdapterCandidate(
                GpibBusKinds.Ar488,
                found.Name is null ? "AR488 (no name stored)" : $"AR488 \"{found.Name}\"",
                port.Path, port.StablePath, null, found.Version, found.Name, p.Baud, true,
                owner?.Id,
                owner is not null ? $"The adapter of bus {owner.Id} ({owner.Name}); it reconnects by itself when used."
                    : found.Name is null ? "Give it a name to have it found on whichever USB socket it's plugged into (firmware 0.53 or later)." : null));
        }

        // Ports in use by buses: shown so the list is complete, but never opened.
        foreach (var bus in buses.Where(b => b.Adapter is Ar488Adapter { PortName: not null }))
        {
            var adapter = (Ar488Adapter)bus.Adapter;
            result.Add(new AdapterCandidate(GpibBusKinds.Ar488,
                adapter.StoredName is null ? "AR488" : $"AR488 \"{adapter.StoredName}\"",
                adapter.PortName, adapter.PortName, null, null, adapter.StoredName, bus.Options.Baud, true, bus.Id,
                $"In use by bus {bus.Id} ({bus.Name})."));
        }

        var agilentPlugged = LinuxGpibBoards.AgilentUsbProducts().Count;
        foreach (var (board, _) in LinuxGpibBoards.FromConfig())
        {
            var owner = buses.FirstOrDefault(b => b.Options.Kind.Trim().ToLowerInvariant() == GpibBusKinds.LinuxGpib && b.Options.Board == board);
            result.Add(new AdapterCandidate(GpibBusKinds.LinuxGpib,
                $"{LinuxGpibBoards.Model(board)} (linux-gpib board gpib{board})",
                null, null, board, null, null, 0, agilentPlugged > 0, owner?.Id,
                owner is not null ? $"Bus {owner.Id} ({owner.Name})."
                    : agilentPlugged > 0 ? "An Agilent/Keysight USB GPIB adapter is plugged in."
                    : "No Agilent/Keysight USB GPIB adapter is plugged in right now."));
        }
        return result;
    }

    // Adds the adapter as a bus. For an AR488 without a stored name, storeName (if given) is
    // written into it first, so it's found by name from then on; otherwise it's tied to the USB
    // socket it's in.
    public GpibBus Add(AdapterCandidate candidate, string busName, string? storeName)
    {
        if (!candidate.CanAdd)
            throw new InvalidOperationException($"That adapter is already bus {candidate.InBusId}.");
        if (string.IsNullOrWhiteSpace(busName))
            throw new ArgumentException("Give the bus a name.");

        GpibBusOptions options;
        if (candidate.Kind == GpibBusKinds.Ar488)
        {
            var idName = candidate.StoredName;
            if (idName is null && !string.IsNullOrWhiteSpace(storeName))
            {
                storeName = storeName.Trim();
                if (transport.Buses.Any(b => string.Equals(b.Options.IdName, storeName, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException($"Another bus already uses an AR488 named \"{storeName}\".");
                Ar488Adapter.StoreName(candidate.Port!, candidate.Baud, transport.SerialPorts, storeName);
                idName = storeName;
            }
            options = idName is not null
                ? new GpibBusOptions { Kind = GpibBusKinds.Ar488, IdName = idName, Baud = candidate.Baud, Name = busName.Trim() }
                : new GpibBusOptions { Kind = GpibBusKinds.Ar488, Port = candidate.StablePort ?? candidate.Port, Baud = candidate.Baud, Name = busName.Trim() };
        }
        else
        {
            options = new GpibBusOptions { Kind = GpibBusKinds.LinuxGpib, Board = candidate.Board ?? 0, Name = busName.Trim() };
        }

        return AddBus(options);
    }

    // Adds a Prologix GPIB-ETHERNET as a bus, after checking a Prologix answers at that host
    // (it serves one connection at a time, so this one is closed again before the bus opens its own).
    public GpibBus AddPrologix(string host, int port, string busName)
    {
        host = host.Trim();
        if (host.Length == 0)
            throw new ArgumentException("Give the Prologix's host name or IP address.");
        if (string.IsNullOrWhiteSpace(busName))
            throw new ArgumentException("Give the bus a name.");
        port = port <= 0 ? PrologixEthernetAdapter.DefaultPort : port;
        if (transport.Buses.FirstOrDefault(b => IsPrologix(b.Options) && string.Equals(b.Options.Host, host, StringComparison.OrdinalIgnoreCase) && b.Options.TcpPort == port) is { } owner)
            throw new ArgumentException($"That Prologix is already bus {owner.Id} ({owner.Name}).");
        if (PrologixEthernetAdapter.Identify(host, port, out var error) is null)
            throw new InvalidOperationException(error ?? $"No Prologix answered at {host}.");
        return AddBus(new GpibBusOptions { Kind = GpibBusKinds.Prologix, Host = host, TcpPort = port, Name = busName.Trim() });
    }

    private GpibBus AddBus(GpibBusOptions options)
    {
        var key = GpibConfigStore.KeyFor(options);
        var used = transport.Buses.Select(b => b.Id).ToHashSet();
        // Its old number if it had one (its instruments keep their addresses); board 0 is bus 0
        // (the 82357B from before there were several buses); otherwise the first free one.
        options.Id = store.KnownId(key) is { } known && !used.Contains(known) ? known
            : options.Kind == GpibBusKinds.LinuxGpib && options.Board == 0 && !used.Contains(0) ? 0
            : Enumerable.Range(1, GpibTransport.MaxBusId).FirstOrDefault(i => !used.Contains(i), -1);
        if (options.Id < 0)
            throw new InvalidOperationException("There are no free bus numbers left.");

        var bus = transport.AddBus(options);
        store.AddBus(options, key);
        return bus;
    }

    // Renames a bus. With storeInAdapter (AR488s only), the name is also stored in the adapter,
    // which has to be connected; a bus that finds its adapter by name then looks for the new
    // one. The bus number stays, so its instruments keep their addresses and saved settings.
    public async Task RenameAsync(int busId, string name, bool storeInAdapter)
    {
        var bus = transport.FindBus(busId) ?? throw new InvalidOperationException($"There's no bus {busId}.");
        name = name.Trim();
        if (name.Length == 0)
            throw new ArgumentException("Give the bus a name.");
        if (transport.Buses.Any(b => b.Id != busId && string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"Another bus is already called \"{name}\".");

        var oldKey = GpibConfigStore.KeyFor(bus.Options);
        string? idName = null;
        if (storeInAdapter)
        {
            if (bus.Adapter is not Ar488Adapter)
                throw new ArgumentException("Only an AR488 can store a name.");
            if (!Ar488Adapter.IsValidName(name))
                throw new ArgumentException("To store it in the adapter, the name can only have 1-15 letters, digits, '-' or '_'.");
            if (transport.Buses.Any(b => b.Id != busId && string.Equals(b.Options.IdName, name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"Another bus already uses an AR488 named \"{name}\".");
            await bus.WithAdapterAsync("storing a new name", a => { ((Ar488Adapter)a).Rename(name); return true; });
            // A bus found by name follows the new one; one on a fixed port stays on its port.
            idName = bus.Options.IdName is not null ? name : null;
        }
        transport.RenameBus(busId, name, idName);
        store.UpdateBus(bus.Options, oldKey);
    }

    public void Remove(int busId)
    {
        transport.RemoveBus(busId);
        store.RemoveBus(busId);
    }

    // An AR488 on this port, at whichever speed it answers (each try opens the port, which
    // resets the board, so a port that answers neither takes a few seconds per speed).
    private ((string Version, string? Name) Id, int Baud)? Probe(string port)
    {
        var bauds = transport.SerialPorts.Seen(port) is { } seen
            ? [seen.Baud, .. Ar488Bauds.Where(b => b != seen.Baud)]
            : Ar488Bauds;
        foreach (var baud in bauds)
        {
            if (Ar488Adapter.Identify(port, baud, transport.SerialPorts) is { } id)
                return (id, baud);
        }
        return null;
    }

    private static bool IsAr488(GpibBusOptions options) =>
        options.Kind.Trim().ToLowerInvariant() == GpibBusKinds.Ar488;

    private static bool IsPrologix(GpibBusOptions options) =>
        options.Kind.Trim().ToLowerInvariant() == GpibBusKinds.Prologix;
}
