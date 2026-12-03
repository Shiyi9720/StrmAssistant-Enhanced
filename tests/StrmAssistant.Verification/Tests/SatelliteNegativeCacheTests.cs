using System;
using System.Collections;
using System.IO;
using System.Reflection;
using StrmAssistant.Properties;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// P2-28: a satellite assembly that fails to load must not be memoized as null, otherwise a
    /// transient failure (file briefly locked, partial copy) would stick until the process restarts.
    /// This drives the real private loader with a deliberately invalid assembly.
    /// </summary>
    internal static class SatelliteNegativeCacheTests
    {
        public static void Run(TestRunner runner)
        {
            runner.Section("SatelliteResourceManager negative cache (P2-28)");

            var type = typeof(SatelliteResourceManager);
            var tryLoad = type.GetMethod("TryLoadSatellite",
                BindingFlags.NonPublic | BindingFlags.Static);
            var cacheField = type.GetField("SatelliteCache",
                BindingFlags.NonPublic | BindingFlags.Static);

            if (tryLoad is null || cacheField is null)
            {
                runner.Skip("satellite negative cache", "private members not found");
                return;
            }

            var cache = (IDictionary)cacheField.GetValue(null);
            var cultureDir = "p228bad" + Guid.NewGuid().ToString("N").Substring(0, 8);

            var tempRoot = Path.Combine(Path.GetTempPath(), "strm-sat-p228-" + Guid.NewGuid().ToString("N"));
            var culturePath = Path.Combine(tempRoot, cultureDir);
            Directory.CreateDirectory(culturePath);

            var oldRoot = Environment.GetEnvironmentVariable("SAT_ROOT");

            try
            {
                // A file that exists but is not a valid assembly: Assembly.Load throws internally.
                File.WriteAllBytes(Path.Combine(culturePath, "StrmAssistantLite.resources.dll"),
                    new byte[] { 0x00, 0x01, 0x02, 0x03 });

                Environment.SetEnvironmentVariable("SAT_ROOT", tempRoot);

                var first = tryLoad.Invoke(null, new object[] { cultureDir });
                runner.Check("invalid satellite load returns null", first is null,
                    "actual=" + (first?.ToString() ?? "<null>"));

                runner.Check("failed load is not negatively cached", !cache.Contains(cultureDir),
                    "cache contains key=" + cache.Contains(cultureDir));

                var second = tryLoad.Invoke(null, new object[] { cultureDir });
                runner.Check("second attempt retries instead of returning a cached null", second is null,
                    "actual=" + (second?.ToString() ?? "<null>"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("SAT_ROOT", oldRoot);

                try { if (cache.Contains(cultureDir)) cache.Remove(cultureDir); } catch { }
                try { Directory.Delete(tempRoot, true); } catch { }
            }
        }
    }
}
