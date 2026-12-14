using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// The plugin no longer ships a copy of Emby's web client: the shortcuts module is read
    /// from the server installation at runtime. These cases pin the path probing so a layout
    /// change on the server cannot silently break the shortcut menu.
    /// </summary>
    internal static class EmbyWebAssetTests
    {
        private const string ModuleBody = "define([], function () { return {}; });";

        public static void Run(TestRunner runner)
        {
            FindsCurrentLayout(runner);
            FindsLegacyLayouts(runner);
            FindsNestedLayout(runner);
            ReportsMissingModule(runner);
            RootHandling(runner);
            FileReading(runner);
        }

        private static void FindsCurrentLayout(TestRunner runner)
        {
            runner.Section("W1. Emby 4.8+ layout (resources folder + dashboard-ui)");

            using (var root = new TempFolder())
            {
                var expected = WriteModule(root.Path, "dashboard-ui");
                var found = EmbyWebAssetLocator.ResolveShortcutsModule(new[] { root.Path });

                runner.EqualString("module below dashboard-ui is found", expected, found);
            }
        }

        private static void FindsLegacyLayouts(TestRunner runner)
        {
            runner.Section("W2. Older web client folder names");

            foreach (var folder in new[] { "web", "webclient", "emby-web" })
            {
                using (var root = new TempFolder())
                {
                    var expected = WriteModule(root.Path, folder);
                    var found = EmbyWebAssetLocator.ResolveShortcutsModule(new[] { root.Path });

                    runner.EqualString("module below '" + folder + "' is found", expected, found);
                }
            }

            using (var root = new TempFolder())
            {
                var expected = WriteModule(root.Path, null);
                var found = EmbyWebAssetLocator.ResolveShortcutsModule(new[] { root.Path });

                runner.EqualString("module directly below the root is found", expected, found);
            }
        }

        private static void FindsNestedLayout(TestRunner runner)
        {
            runner.Section("W3. Web client nested one level below the root");

            using (var root = new TempFolder())
            {
                var expected = WriteModule(root.Path, Path.Combine("custom", "client"));
                var found = EmbyWebAssetLocator.ResolveShortcutsModule(new[] { root.Path });

                runner.EqualString("module in an unknown folder name is found", expected, found);
            }
        }

        private static void ReportsMissingModule(TestRunner runner)
        {
            runner.Section("W4. No web client installed");

            using (var root = new TempFolder())
            {
                var found = EmbyWebAssetLocator.ResolveShortcutsModule(new[] { root.Path });

                runner.Check("nothing is reported for an empty root", string.IsNullOrEmpty(found));

                var foundNull = EmbyWebAssetLocator.ResolveShortcutsModule(null);

                runner.Check("nothing is reported for a null root list", string.IsNullOrEmpty(foundNull));
            }
        }

        private static void RootHandling(TestRunner runner)
        {
            runner.Section("W5. Root list handling");

            using (var root = new TempFolder())
            {
                var expected = WriteModule(root.Path, "dashboard-ui");
                var roots = EmbyWebAssetLocator.DistinctRoots(
                    new[] { root.Path, root.Path, "  ", null, root.Path + Path.DirectorySeparatorChar });

                var list = roots.ToList();

                runner.EqualLong("duplicate and empty roots are dropped", 1, list.Count);
                runner.EqualString("the surviving root is the first one", root.Path, list[0]);
                runner.EqualString("the module is found through the de-duplicated roots",
                    expected, EmbyWebAssetLocator.ResolveShortcutsModule(list));
            }
        }

        private static void FileReading(TestRunner runner)
        {
            runner.Section("W6. Reading the located module");

            using (var root = new TempFolder())
            {
                var expected = WriteModule(root.Path, "dashboard-ui");
                var ok = EmbyWebAssetLocator.TryReadTextFile(expected, out var content);

                runner.Check("the located module can be read", ok);
                runner.EqualString("the module content is complete", ModuleBody, content);

                var missing = EmbyWebAssetLocator.TryReadTextFile(
                    Path.Combine(root.Path, "nope.js"), out var missingContent);

                runner.Check("a missing file is reported instead of throwing", !missing);
                runner.Check("a missing file yields no content", string.IsNullOrEmpty(missingContent));

                var emptyPath = EmbyWebAssetLocator.TryReadTextFile(null, out _);

                runner.Check("a null path is reported instead of throwing", !emptyPath);
            }
        }

        private static string WriteModule(string root, string folder)
        {
            var moduleFolder = folder is null
                ? Path.Combine(root, "modules")
                : Path.Combine(root, folder, "modules");

            Directory.CreateDirectory(moduleFolder);

            var path = Path.Combine(moduleFolder, "shortcuts.js");
            File.WriteAllText(path, ModuleBody);

            return path;
        }

        /// <summary>A throw-away directory that is removed again when the case is done.</summary>
        private sealed class TempFolder : IDisposable
        {
            public string Path { get; }

            public TempFolder()
            {
                Path = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(),
                    "strmassistant-webasset-" + Guid.NewGuid().ToString("N"));

                Directory.CreateDirectory(Path);
            }

            public void Dispose()
            {
                try
                {
                    if (Directory.Exists(Path)) Directory.Delete(Path, true);
                }
                catch (IOException)
                {
                    // A leftover temp folder must not fail the case.
                }
                catch (UnauthorizedAccessException)
                {
                    // Same here.
                }
            }
        }
    }
}
