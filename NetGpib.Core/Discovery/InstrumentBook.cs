using System.Text.Json;
using NetGpib.Core.Gpib;
using NetGpib.Core.Instruments;

namespace NetGpib.Core.Discovery;

// Where an instrument was confirmed to be: bus and GPIB primary address.
public sealed record InstrumentPlace(int Bus, int Pad, DateTimeOffset At)
{
    [System.Text.Json.Serialization.JsonIgnore] public int Address => GpibAddress.Of(Bus, Pad);
}

// One physical instrument, known by the nickname the user gave it (and labelled with on the
// bench). Instruments that report a serial number in *IDN? are recognised by model + serial
// wherever they are. The rest (a 34401A reports "0"; a 3478A or 199 has no *IDN? at all) are
// recognised by model + the GPIB address they're expected at (Pad), on any adapter, and only
// as a likely match until the user confirms it (Confirmed: where that was).
public sealed record InstrumentRecord
{
    public Guid Id { get; init; }
    public string Nickname { get; init; } = "";
    public string DefinitionKey { get; init; } = "";
    public string? Serial { get; init; }
    public int Pad { get; init; }
    public InstrumentPlace? Confirmed { get; init; }

    [System.Text.Json.Serialization.JsonIgnore] public InstrumentDefinition? Definition => InstrumentRegistry.FindByKey(DefinitionKey);
    [System.Text.Json.Serialization.JsonIgnore] public string Model => Definition?.Model ?? DefinitionKey;
}

// The instruments NetGpib knows, kept in instruments.json beside the app. Replaces
// instrument-assignments.json (address -> model), which it's created from the first time.
public sealed class InstrumentBook
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _filePath;
    private readonly object _gate = new();
    private List<InstrumentRecord> _records;

    public InstrumentBook(string filePath, string? legacyAssignmentsPath = null)
    {
        _filePath = filePath;
        if (File.Exists(filePath))
        {
            _records = JsonSerializer.Deserialize<List<InstrumentRecord>>(File.ReadAllText(filePath)) ?? [];
        }
        else
        {
            _records = FromAssignments(legacyAssignmentsPath);
            if (_records.Count > 0)
                Save();
        }
        Current = this;
    }

    // The app's instruments, for labels made where there's nothing to pass it in (like GpibAddress's
    // bus names): an InstrumentRef's name.
    public static InstrumentBook? Current { get; private set; }

    // Something was added, renamed, re-pointed, confirmed or removed.
    public event Action? Changed;

    public IReadOnlyList<InstrumentRecord> All
    {
        get { lock (_gate) return _records.OrderBy(r => r.Nickname, StringComparer.OrdinalIgnoreCase).ToList(); }
    }

    public InstrumentRecord? Find(Guid id)
    {
        lock (_gate) return _records.FirstOrDefault(r => r.Id == id);
    }

    // The instruments expected at this GPIB primary address (any adapter).
    public IReadOnlyList<InstrumentRecord> AtPad(int pad)
    {
        lock (_gate) return _records.Where(r => r.Pad == pad).ToList();
    }

    // The name of the instrument known for sure (confirmed, or by serial number) to be at this
    // address (bus x 100 + GPIB address), if any.
    public string? NameAt(int address)
    {
        lock (_gate) return _records.FirstOrDefault(r => r.Confirmed?.Address == address)?.Nickname;
    }

    public IReadOnlyList<InstrumentRecord> OfModel(string definitionKey)
    {
        lock (_gate) return _records.Where(r => r.DefinitionKey == definitionKey).OrderBy(r => r.Nickname, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public InstrumentRecord? BySerial(string definitionKey, string serial)
    {
        lock (_gate) return _records.FirstOrDefault(r => r.DefinitionKey == definitionKey && string.Equals(r.Serial, serial, StringComparison.OrdinalIgnoreCase));
    }

    // The named instrument something saved by address (bus x 100 + GPIB address) before
    // instruments had names meant: one of that model expected at that GPIB address. With create,
    // one is named for it if there isn't one ("34401A @23").
    public Guid? ForLegacyAddress(int address, string definitionKey, bool create)
    {
        var pad = GpibAddress.PadOf(address);
        lock (_gate)
        {
            var existing = _records.Where(r => r.Pad == pad && r.DefinitionKey == definitionKey)
                .OrderByDescending(r => r.Confirmed?.Address == address).FirstOrDefault();
            if (existing is not null || !create)
                return existing?.Id;
        }
        var model = InstrumentRegistry.FindByKey(definitionKey)?.Model ?? definitionKey;
        return Create(FreeNickname($"{model} @{pad}"), definitionKey, pad).Id;
    }

    public InstrumentRecord Create(string nickname, string definitionKey, int pad, string? serial = null, InstrumentPlace? confirmed = null)
    {
        lock (_gate)
        {
            nickname = CheckNickname(nickname, null);
            var record = new InstrumentRecord
            {
                Id = Guid.NewGuid(), Nickname = nickname, DefinitionKey = definitionKey, Pad = pad,
                Serial = serial, Confirmed = confirmed,
            };
            if (confirmed is not null)
                ClearPlace(confirmed.Bus, confirmed.Pad, record.Id);
            _records.Add(record);
            Save();
            Raise();
            return record;
        }
    }

    // A nickname that's free, made from a base ("34401A @23", then "34401A @23 (2)", ...).
    public string FreeNickname(string wanted)
    {
        lock (_gate)
        {
            var name = wanted;
            for (var i = 2; _records.Any(r => string.Equals(r.Nickname, name, StringComparison.OrdinalIgnoreCase)); i++)
                name = $"{wanted} ({i})";
            return name;
        }
    }

    public void Rename(Guid id, string nickname) =>
        Update(id, r => r with { Nickname = CheckNickname(nickname, id) });

    // The GPIB address NetGpib expects it at. Its confirmation stays only if it's still there.
    public void Repoint(Guid id, int pad)
    {
        if (pad is < GpibAddress.MinPad or > GpibAddress.MaxPad)
            throw new ArgumentException($"A GPIB address is {GpibAddress.MinPad}-{GpibAddress.MaxPad}.");
        Update(id, r => r with { Pad = pad, Confirmed = r.Confirmed?.Pad == pad ? r.Confirmed : null });
    }

    public void ChangeModel(Guid id, string definitionKey) =>
        Update(id, r => r with { DefinitionKey = definitionKey, Serial = null, Confirmed = null });

    // The user says (or its serial number shows) this instrument is the one at bus/pad. It's
    // then expected at that address; nothing else is confirmed there any more.
    public void Confirm(Guid id, int bus, int pad, string? serial = null)
    {
        lock (_gate)
        {
            ClearPlace(bus, pad, id);
            UpdateLocked(id, r => r with
            {
                Pad = pad,
                Serial = serial ?? r.Serial,
                Confirmed = new InstrumentPlace(bus, pad, DateTimeOffset.Now),
            });
        }
    }

    // Confirmations that no longer hold: instruments no longer found on a scanned bus, or on
    // a bus whose adapter went away.
    public void ClearConfirmationsOnBus(int bus, IReadOnlySet<int>? stillFoundPads = null)
    {
        lock (_gate)
        {
            var changed = false;
            for (var i = 0; i < _records.Count; i++)
            {
                if (_records[i].Confirmed is { } place && place.Bus == bus && (stillFoundPads is null || !stillFoundPads.Contains(place.Pad)))
                {
                    _records[i] = _records[i] with { Confirmed = null };
                    changed = true;
                }
            }
            if (changed)
            {
                Save();
                Raise();
            }
        }
    }

    // Something of another model answers at bus/pad: whatever was confirmed there isn't.
    public void ClearPlaceUnlessModel(int bus, int pad, string definitionKey)
    {
        lock (_gate)
        {
            var stale = _records.Where(r => r.Confirmed is { } p && p.Bus == bus && p.Pad == pad && r.DefinitionKey != definitionKey).Select(r => r.Id).ToList();
            if (stale.Count == 0)
                return;
            foreach (var id in stale)
                UpdateLocked(id, r => r with { Confirmed = null }, save: false);
            Save();
            Raise();
        }
    }

    public void Delete(Guid id)
    {
        lock (_gate)
        {
            if (_records.RemoveAll(r => r.Id == id) > 0)
            {
                Save();
                Raise();
            }
        }
    }

    private void ClearPlace(int bus, int pad, Guid except)
    {
        for (var i = 0; i < _records.Count; i++)
        {
            if (_records[i].Id != except && _records[i].Confirmed is { } p && p.Bus == bus && p.Pad == pad)
                _records[i] = _records[i] with { Confirmed = null };
        }
    }

    private string CheckNickname(string nickname, Guid? self)
    {
        nickname = nickname.Trim();
        if (nickname.Length == 0)
            throw new ArgumentException("Give it a name.");
        if (nickname.Length > 40)
            throw new ArgumentException("Keep the name to 40 characters.");
        if (_records.Any(r => r.Id != self && string.Equals(r.Nickname, nickname, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"Another instrument is already called \"{nickname}\".");
        return nickname;
    }

    private void Update(Guid id, Func<InstrumentRecord, InstrumentRecord> change)
    {
        lock (_gate)
            UpdateLocked(id, change);
    }

    private void UpdateLocked(Guid id, Func<InstrumentRecord, InstrumentRecord> change, bool save = true)
    {
        var index = _records.FindIndex(r => r.Id == id);
        if (index < 0)
            throw new InvalidOperationException("That instrument isn't known any more.");
        var updated = change(_records[index]);
        if (updated == _records[index])
            return;
        _records[index] = updated;
        if (save)
        {
            Save();
            Raise();
        }
    }

    private void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Console.Error.WriteLine($"Instrument book listener failed: {ex.Message}"); }
    }

    private void Save()
    {
        var temp = _filePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_records, JsonOptions));
        File.Move(temp, _filePath, overwrite: true);
    }

    // One instrument per model and GPIB address in the old address -> model file (the same
    // meter seen on several adapters shows up there several times: 23, 123, 223).
    private static List<InstrumentRecord> FromAssignments(string? path)
    {
        if (path is null || !File.Exists(path))
            return [];
        var assignments = JsonSerializer.Deserialize<Dictionary<int, string>>(File.ReadAllText(path)) ?? [];
        var records = new List<InstrumentRecord>();
        foreach (var group in assignments
                     .Select(a => (Pad: GpibAddress.PadOf(a.Key), Key: a.Value))
                     .Distinct()
                     .OrderBy(a => a.Pad))
        {
            var model = InstrumentRegistry.FindByKey(group.Key)?.Model ?? group.Key;
            var name = $"{model} @{group.Pad}";
            for (var i = 2; records.Any(r => string.Equals(r.Nickname, name, StringComparison.OrdinalIgnoreCase)); i++)
                name = $"{model} @{group.Pad} ({i})";
            records.Add(new InstrumentRecord { Id = Guid.NewGuid(), Nickname = name, DefinitionKey = group.Key, Pad = group.Pad });
        }
        return records;
    }

    // The serial number in an *IDN? reply ("maker,model,serial,firmware"), or null when the
    // instrument doesn't report one ("0", blank, or no such field).
    public static string? SerialFromIdn(string? idn)
    {
        var fields = idn?.Split(',');
        if (fields is not { Length: >= 4 })
            return null;
        var serial = fields[2].Trim();
        return serial.Length == 0 || serial.All(c => c == '0') ? null : serial;
    }
}
