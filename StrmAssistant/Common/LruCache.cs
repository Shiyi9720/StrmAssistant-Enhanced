using System;
using System.Collections.Generic;

namespace StrmAssistant.Common
{
    /// <summary>
    /// A fixed-size least-recently-used cache shared by the metadata, TMDB and Douban clients.
    /// A read counts as a use, so the entries that keep being requested are the ones that
    /// survive eviction.
    ///
    /// Every operation runs under a single monitor: the lookup map and the recency list are
    /// always mutated together, and callers reach the cache from background refresh tasks,
    /// scheduled tasks and request handlers at the same time.
    /// </summary>
    public class LruCache
    {
        private sealed class Entry
        {
            public Entry(string key, object value)
            {
                Key = key;
                Value = value;
            }

            public string Key { get; }
            public object Value { get; }
        }

        private readonly int _capacity;
        private readonly object _sync = new object();
        private readonly Dictionary<string, LinkedListNode<Entry>> _entries;
        private readonly LinkedList<Entry> _recency = new LinkedList<Entry>();

        public LruCache(int capacity = 20)
        {
            // With a zero capacity there is no node to evict, so the first insert would fail;
            // one entry is the smallest cache that still behaves like one.
            _capacity = Math.Max(1, capacity);
            _entries = new Dictionary<string, LinkedListNode<Entry>>(_capacity, StringComparer.OrdinalIgnoreCase);
        }

        public void AddOrUpdateCache<T>(string key, T value)
        {
            if (key is null) return;

            lock (_sync)
            {
                if (_entries.TryGetValue(key, out var existing))
                {
                    _recency.Remove(existing);
                    _entries.Remove(key);
                }
                else if (_entries.Count >= _capacity)
                {
                    EvictLeastRecentlyUsed();
                }

                _entries[key] = _recency.AddFirst(new Entry(key, value));
            }
        }

        public bool TryGetFromCache<T>(string key, out T value) where T : class
        {
            value = null;

            if (key is null) return false;

            lock (_sync)
            {
                if (!_entries.TryGetValue(key, out var node)) return false;

                // A caller asking for a type other than the one that was stored must see a miss;
                // reporting a hit with a null value would hide the mismatch from the caller.
                if (!(node.Value.Value is T typed)) return false;

                _recency.Remove(node);
                _recency.AddFirst(node);

                value = typed;
                return true;
            }
        }

        private void EvictLeastRecentlyUsed()
        {
            var oldest = _recency.Last;

            if (oldest is null) return;

            _recency.RemoveLast();
            _entries.Remove(oldest.Value.Key);
        }
    }
}
