using System.Text.Json;

namespace NetGpib.Core.Discovery;

// Persists GPIB-address -> InstrumentDefinition.Key mappings for instruments that can't
// self-identify (no *IDN? support). A simple JSON file is plenty for this - it's a handful
// of address assignments, not run data.
public sealed class InstrumentAssignmentStore
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private Dictionary<int, string> _assignments = new();

    public InstrumentAssignmentStore(string filePath)
    {
        _filePath = filePath;
        Load();
    }

    private void Load()
    {
        if (!File.Exists(_filePath))
            return;

        var json = File.ReadAllText(_filePath);
        _assignments = JsonSerializer.Deserialize<Dictionary<int, string>>(json) ?? new();
    }

    public string? GetAssignment(int address) =>
        _assignments.TryGetValue(address, out var key) ? key : null;

    public async Task SetAssignmentAsync(int address, string definitionKey)
    {
        await _fileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _assignments[address] = definitionKey;
            var json = JsonSerializer.Serialize(_assignments, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_filePath, json).ConfigureAwait(false);
        }
        finally
        {
            _fileLock.Release();
        }
    }
}
