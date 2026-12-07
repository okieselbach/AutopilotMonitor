using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace AutopilotMonitor.Functions.Tests;

/// <summary>A memory cache that keeps every entry it creates, so a test can read the lifetime the service chose.</summary>
internal sealed class RecordingMemoryCache : IMemoryCache
{
    private readonly MemoryCache _inner = new(new MemoryCacheOptions());
    private readonly ConcurrentQueue<ICacheEntry> _entries = new();

    /// <summary>Every entry created, in creation order.</summary>
    public IReadOnlyCollection<ICacheEntry> Entries => _entries;

    public ICacheEntry CreateEntry(object key)
    {
        var entry = _inner.CreateEntry(key);
        _entries.Enqueue(entry);
        return entry;
    }

    public bool TryGetValue(object key, out object? value) => _inner.TryGetValue(key, out value);

    public void Remove(object key) => _inner.Remove(key);

    public void Dispose() => _inner.Dispose();
}
