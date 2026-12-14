using System.Text.Json;

namespace NetGpib.Core.Gpib;

// The GPIB buses, kept in gpib.json beside the app (written by the Adapters page; it can also
// be edited by hand with the app stopped). Format: {"Gpib": {"Buses": [...], "AdapterIds": {...}}}.
//
// AdapterIds remembers which bus number each adapter had - "ar488:UTAH", "linux-gpib:0" - even
// after its bus is removed, so an adapter that's added again gets its old number back, and with
// it the saved assignments, layouts and programmes for its instruments.
//
// Without the file there's one bus: the 82357B as bus 0 (how the app worked before buses were
// configurable).
public sealed class GpibConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _filePath;
    private readonly object _gate = new();
    private FileShape _data;

    public GpibConfigStore(string filePath)
    {
        _filePath = filePath;
        _data = Load(filePath);
    }

    public IReadOnlyList<GpibBusOptions> Buses
    {
        get { lock (_gate) return _data.Gpib.Buses.ToList(); }
    }

    public int? KnownId(string adapterKey)
    {
        lock (_gate)
            return _data.Gpib.AdapterIds.TryGetValue(adapterKey, out var id) ? id : null;
    }

    public void AddBus(GpibBusOptions options, string adapterKey)
    {
        lock (_gate)
        {
            _data.Gpib.Buses.RemoveAll(b => b.Id == options.Id);
            _data.Gpib.Buses.Add(options);
            _data.Gpib.Buses.Sort((a, b) => a.Id.CompareTo(b.Id));
            _data.Gpib.AdapterIds[adapterKey] = options.Id;
            Save();
        }
    }

    // A bus renamed, and its adapter's remembered bus number moved to the adapter's new key
    // (an AR488 renamed: "ar488:OLD" becomes "ar488:NEW").
    public void UpdateBus(GpibBusOptions options, string oldKey)
    {
        lock (_gate)
        {
            _data.Gpib.Buses.RemoveAll(b => b.Id == options.Id);
            _data.Gpib.Buses.Add(options);
            _data.Gpib.Buses.Sort((a, b) => a.Id.CompareTo(b.Id));
            var key = KeyFor(options);
            if (key != oldKey)
                _data.Gpib.AdapterIds.Remove(oldKey);
            _data.Gpib.AdapterIds[key] = options.Id;
            Save();
        }
    }

    public void RemoveBus(int id)
    {
        lock (_gate)
        {
            _data.Gpib.Buses.RemoveAll(b => b.Id == id);
            Save();
        }
    }

    // The key for remembering an adapter's bus number.
    public static string KeyFor(GpibBusOptions options) => options.Kind.Trim().ToLowerInvariant() switch
    {
        GpibBusKinds.LinuxGpib => $"linux-gpib:{options.Board}",
        GpibBusKinds.Prologix => $"prologix:{options.Host?.Trim().ToLowerInvariant()}:{options.TcpPort}",
        _ when !string.IsNullOrWhiteSpace(options.IdName) => $"ar488:{options.IdName}",
        _ => $"ar488-port:{options.Port}",
    };

    private void Save()
    {
        var temp = _filePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_data, JsonOptions));
        File.Move(temp, _filePath, overwrite: true);
    }

    private static FileShape Load(string path)
    {
        if (!File.Exists(path))
        {
            var fresh = new FileShape();
            fresh.Gpib.Buses.AddRange(GpibBusOptions.Default);
            foreach (var bus in fresh.Gpib.Buses)
                fresh.Gpib.AdapterIds[KeyFor(bus)] = bus.Id;
            return fresh;
        }
        var data = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path)) ?? new FileShape();
        foreach (var bus in data.Gpib.Buses)
            data.Gpib.AdapterIds.TryAdd(KeyFor(bus), bus.Id);
        return data;
    }

    private sealed class FileShape
    {
        public Section Gpib { get; set; } = new();
    }

    private sealed class Section
    {
        public List<GpibBusOptions> Buses { get; set; } = new();
        public Dictionary<string, int> AdapterIds { get; set; } = new();
    }
}
