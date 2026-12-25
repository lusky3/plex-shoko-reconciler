using System.Collections.Concurrent;

namespace Shoko.Plugin.PlexReconciler.Shoko;

/// <summary>
/// The saves an adapter has in flight, so that the event a save raises can be told from someone else's. Counted,
/// because two saves of one key can overlap.
/// </summary>
internal sealed class OwnWrites<TKey>
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, int> _writing = new();

    /// <summary>Marks the key until the returned value is disposed, which the caller does exactly once.</summary>
    public IDisposable Mark(TKey key)
    {
        _writing.AddOrUpdate(key, 1, (_, n) => n + 1);
        return new Write(this, key);
    }

    public bool Contains(TKey key) => _writing.ContainsKey(key);

    private sealed class Write(OwnWrites<TKey> writes, TKey key) : IDisposable
    {
        public void Dispose()
        {
            if (writes._writing.AddOrUpdate(key, 0, (_, n) => n - 1) <= 0)
                writes._writing.TryRemove(new KeyValuePair<TKey, int>(key, 0));
        }
    }
}
