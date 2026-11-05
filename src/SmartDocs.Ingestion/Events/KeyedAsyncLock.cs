namespace SmartDocs.Ingestion.Events;

/// <summary>
/// An in-process async mutex per key. Callers holding different keys never wait on each
/// other; callers holding the same key run one at a time (mutual exclusion only —
/// <see cref="SemaphoreSlim"/> does not guarantee FIFO order between waiters). Entries are
/// reference-counted and removed when the last holder releases, so the map does not
/// grow with the number of distinct keys ever seen.
/// </summary>
/// <remarks>
/// Process-local only: two replicas of a consumer do not see each other's locks. Cross-
/// process serialization needs a partitioned feed (one consumer per document key) or a
/// conditional write in a durable store.
/// </remarks>
internal sealed class KeyedAsyncLock
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();

    /// <summary>Wait for exclusive ownership of <paramref name="key"/>.</summary>
    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _entries[key] = entry;
            }
            entry.References++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Release(key, entry, wasHeld: false);
            throw;
        }

        return new Releaser(this, key, entry);
    }

    private void Release(string key, Entry entry, bool wasHeld)
    {
        if (wasHeld)
        {
            entry.Semaphore.Release();
        }

        lock (_sync)
        {
            if (--entry.References == 0)
            {
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References { get; set; }
    }

    private sealed class Releaser(KeyedAsyncLock owner, string key, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(key, entry, wasHeld: true);
            }
        }
    }
}
