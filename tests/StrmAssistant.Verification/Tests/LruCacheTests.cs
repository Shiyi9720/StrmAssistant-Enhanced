using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using StrmAssistant.Common;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// The shared metadata/TMDB/Douban cache is touched from refresh tasks and request handlers
    /// at the same time. These assertions pin the eviction order, the miss semantics and the
    /// boundary cases that used to throw.
    /// </summary>
    internal static class LruCacheTests
    {
        public static void Run(TestRunner runner)
        {
            runner.Section("LruCache - round trip and key comparison");

            var cache = new LruCache(4);
            cache.AddOrUpdateCache("Alpha", "one");

            runner.Check("stored entry is returned",
                cache.TryGetFromCache<string>("Alpha", out var alpha) && alpha == "one");
            runner.Check("keys are case-insensitive",
                cache.TryGetFromCache<string>("ALPHA", out var upper) && upper == "one");
            runner.Check("missing key is a miss",
                !cache.TryGetFromCache<string>("missing", out _));

            runner.Section("LruCache - recency and eviction");

            cache = new LruCache(2);
            cache.AddOrUpdateCache("a", "A");
            cache.AddOrUpdateCache("b", "B");

            // Reading "a" makes "b" the least recently used entry.
            cache.TryGetFromCache<string>("a", out _);
            cache.AddOrUpdateCache("c", "C");

            runner.Check("read entry survives eviction",
                cache.TryGetFromCache<string>("a", out var kept) && kept == "A");
            runner.Check("least recently used entry is evicted",
                !cache.TryGetFromCache<string>("b", out _));
            runner.Check("new entry is stored", cache.TryGetFromCache<string>("c", out var added) && added == "C");

            cache = new LruCache(2);
            cache.AddOrUpdateCache("a", "old");
            cache.AddOrUpdateCache("b", "B");
            cache.AddOrUpdateCache("a", "new");

            runner.Check("updating an existing key replaces its value",
                cache.TryGetFromCache<string>("a", out var updated) && updated == "new");
            runner.Check("updating an existing key does not evict another entry",
                cache.TryGetFromCache<string>("b", out _));

            runner.Section("LruCache - miss semantics");

            cache = new LruCache(2);
            cache.AddOrUpdateCache("text", "value");

            runner.Check("value stored under another type is a miss",
                !cache.TryGetFromCache<List<string>>("text", out var wrongType) && wrongType is null);

            cache.AddOrUpdateCache<string>("null-value", null);
            runner.Check("null values are not reported as hits",
                !cache.TryGetFromCache<string>("null-value", out _));

            runner.Check("null key is a miss", !cache.TryGetFromCache<string>(null, out _));
            cache.AddOrUpdateCache<string>(null, "ignored");
            runner.Check("null key add is ignored", !cache.TryGetFromCache<string>("", out _));

            runner.Section("LruCache - capacity boundaries");

            Exception capacityFailure = null;
            var tiny = new LruCache(0);
            try
            {
                tiny.AddOrUpdateCache("first", "1");
                tiny.AddOrUpdateCache("second", "2");
            }
            catch (Exception ex)
            {
                capacityFailure = ex;
            }

            runner.Check("zero capacity is clamped instead of throwing", capacityFailure is null,
                capacityFailure?.GetType().Name);
            runner.Check("zero-capacity cache keeps only the newest entry",
                !tiny.TryGetFromCache<string>("first", out _) &&
                tiny.TryGetFromCache<string>("second", out var newest) && newest == "2");

            runner.Section("LruCache - concurrent callers");

            Exception concurrentFailure = null;
            var shared = new LruCache(16);
            try
            {
                Parallel.For(0, 8, worker =>
                {
                    for (var i = 0; i < 5000; i++)
                    {
                        var key = "key-" + ((worker * 31 + i) % 64);
                        shared.AddOrUpdateCache(key, key);
                        shared.TryGetFromCache<string>(key, out var value);

                        if (value != null && value != key)
                        {
                            throw new InvalidOperationException("value belongs to another key: " + value);
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                concurrentFailure = ex;
            }

            runner.Check("parallel add/read does not corrupt the cache", concurrentFailure is null,
                concurrentFailure?.GetType().Name + ": " + concurrentFailure?.Message);
        }
    }
}
