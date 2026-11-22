using System.Text.Json;

namespace NetGpib.Core.Discovery;

// Persists the Bench page's card order + collapsed state, same JSON-file-backed pattern as
// InstrumentAssignmentStore. One reserved entry (CurrentKey) is auto-saved on every
// reorder/collapse-toggle so a page refresh doesn't lose the arrangement; named layouts are
// explicit snapshots the user saves/loads on demand.
public sealed class BenchLayoutStore
{
    private const string CurrentKey = "__current__";

    private readonly string _filePath;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private Dictionary<string, BenchLayout> _layouts = new();

    public BenchLayoutStore(string filePath)
    {
        _filePath = filePath;
        Load();
    }

    private void Load()
    {
        if (!File.Exists(_filePath))
            return;

        var json = File.ReadAllText(_filePath);
        _layouts = JsonSerializer.Deserialize<Dictionary<string, BenchLayout>>(json) ?? new();
    }

    public BenchLayout GetCurrent() =>
        _layouts.TryGetValue(CurrentKey, out var layout) ? layout : new BenchLayout();

    public Task SaveCurrentAsync(BenchLayout layout) => SaveAsync(CurrentKey, layout);

    public Task SaveNamedAsync(string name, BenchLayout layout) => SaveAsync(name, layout);

    public BenchLayout? GetNamed(string name) =>
        _layouts.TryGetValue(name, out var layout) ? layout : null;

    public IReadOnlyList<string> ListNamedLayouts() =>
        _layouts.Keys.Where(k => k != CurrentKey).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    private async Task SaveAsync(string key, BenchLayout layout)
    {
        await _fileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _layouts[key] = layout;
            var json = JsonSerializer.Serialize(_layouts, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_filePath, json).ConfigureAwait(false);
        }
        finally
        {
            _fileLock.Release();
        }
    }
}
