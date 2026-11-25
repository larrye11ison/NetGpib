using System.Text.Json;

namespace NetGpib.Core.Programmes;

// Saved programmes, in one JSON file like the other stores. Callers always get and give copies,
// so an editor's unsaved changes never leak into the stored version.
public sealed class ProgrammeStore
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly object _gate = new();
    private List<ProgrammeDefinition> _programmes = new();

    public ProgrammeStore(string filePath)
    {
        _filePath = filePath;
        if (File.Exists(_filePath))
            _programmes = JsonSerializer.Deserialize<List<ProgrammeDefinition>>(File.ReadAllText(_filePath), ProgrammeJson.Options) ?? new();
    }

    public event Action? Changed;

    public IReadOnlyList<ProgrammeDefinition> List()
    {
        lock (_gate)
            return _programmes.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(p => p.Clone()).ToList();
    }

    public ProgrammeDefinition? Get(Guid id)
    {
        lock (_gate)
            return _programmes.FirstOrDefault(p => p.Id == id)?.Clone();
    }

    public Task SaveAsync(ProgrammeDefinition programme)
    {
        var copy = programme.Clone();
        copy.Modified = DateTimeOffset.Now;
        programme.Modified = copy.Modified;
        return MutateAsync(list =>
        {
            var index = list.FindIndex(p => p.Id == copy.Id);
            if (index >= 0)
                list[index] = copy;
            else
                list.Add(copy);
        });
    }

    public Task DeleteAsync(Guid id) => MutateAsync(list => list.RemoveAll(p => p.Id == id));

    private async Task MutateAsync(Action<List<ProgrammeDefinition>> change)
    {
        await _fileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            string json;
            lock (_gate)
            {
                change(_programmes);
                json = JsonSerializer.Serialize(_programmes, ProgrammeJson.Options);
            }
            await File.WriteAllTextAsync(_filePath, json).ConfigureAwait(false);
        }
        finally
        {
            _fileLock.Release();
        }
        Changed?.Invoke();
    }
}
