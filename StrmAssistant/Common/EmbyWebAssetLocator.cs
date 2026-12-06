using System;
using System.Collections.Generic;
using System.IO;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Finds the web-client files that ship with the running Emby server.
    /// <para>
    /// The plugin deliberately keeps no copy of them in the repository: the shortcut module is
    /// read from the server installation at runtime and patched on the fly, so the module the
    /// browser receives always belongs to the Emby build the user actually runs.
    /// </para>
    /// <para>
    /// This type is free of Emby references on purpose - the path probing is pure file-system
    /// work and can be exercised by the verification project without a running server.
    /// </para>
    /// </summary>
    internal static class EmbyWebAssetLocator
    {
        /// <summary>Location of the shortcuts module inside a web client folder.</summary>
        public const string ShortcutsModuleRelativePath = "modules/shortcuts.js";

        /// <summary>
        /// Folder names Emby has used for its web client over the 4.x line. The first entry is
        /// the current one (4.8+); the others keep older layouts working.
        /// </summary>
        private static readonly string[] WebClientFolderNames =
        {
            "dashboard-ui",
            "web",
            "webclient",
            "emby-web"
        };

        /// <summary>Upper bound for the shallow directory scan, so a stray root cannot stall us.</summary>
        private const int MaxScannedFolders = 64;

        /// <summary>How many directory levels the fallback scan walks down.</summary>
        private const int ScanDepth = 2;

        /// <summary>
        /// Returns the absolute path of the shortcuts module, or <c>null</c> when none of the
        /// supplied roots carries a web client.
        /// </summary>
        public static string ResolveShortcutsModule(IEnumerable<string> searchRoots)
        {
            if (searchRoots is null) return null;

            foreach (var root in searchRoots)
            {
                var hit = ProbeRoot(root);

                if (!string.IsNullOrEmpty(hit)) return hit;
            }

            return null;
        }

        /// <summary>
        /// Reads a text file completely. Returns <c>false</c> instead of throwing when the file
        /// is missing or unreadable - the caller decides how to degrade.
        /// </summary>
        public static bool TryReadTextFile(string path, out string content)
        {
            content = null;

            if (string.IsNullOrWhiteSpace(path)) return false;

            try
            {
                if (!File.Exists(path)) return false;

                content = File.ReadAllText(path);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Builds the list of roots that may host the web client.</summary>
        public static IEnumerable<string> DistinctRoots(IEnumerable<string> roots)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);

            if (roots is null) yield break;

            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;

                var normalized = Normalize(root);

                if (normalized is null) continue;

                if (seen.Add(normalized)) yield return normalized;
            }
        }

        private static string ProbeRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return null;

            var normalized = Normalize(root);

            if (normalized is null) return null;

            // The root may be the web client folder itself, one of its parents, or the folder
            // that holds it - probe all three shapes before falling back to a directory scan.
            foreach (var folder in WebClientFolderNames)
            {
                var hit = FirstExisting(
                    Path.Combine(normalized, folder, ShortcutsModuleRelativePath),
                    Path.Combine(normalized, "..", folder, ShortcutsModuleRelativePath));

                if (!string.IsNullOrEmpty(hit)) return hit;
            }

            var direct = FirstExisting(Path.Combine(normalized, ShortcutsModuleRelativePath));

            if (!string.IsNullOrEmpty(direct)) return direct;

            return ScanForWebClient(normalized, 1);
        }

        /// <summary>
        /// Looks a couple of levels down for a folder that carries the module. Some Emby packages
        /// nest the web client below the resources folder, and the folder name is not stable
        /// across releases.
        /// </summary>
        private static string ScanForWebClient(string root, int depth)
        {
            if (depth > ScanDepth) return null;

            string[] folders;

            try
            {
                folders = Directory.GetDirectories(root);
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }

            var scanned = 0;

            foreach (var folder in folders)
            {
                if (scanned++ >= MaxScannedFolders) break;

                var hit = FirstExisting(Path.Combine(folder, ShortcutsModuleRelativePath));

                if (!string.IsNullOrEmpty(hit)) return hit;
            }

            foreach (var folder in folders)
            {
                if (scanned++ >= MaxScannedFolders) break;

                var hit = ScanForWebClient(folder, depth + 1);

                if (!string.IsNullOrEmpty(hit)) return hit;
            }

            return null;
        }

        private static string FirstExisting(params string[] candidates)
        {
            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;

                try
                {
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
                catch (IOException)
                {
                    // A path we cannot even stat is simply not a hit.
                }
                catch (ArgumentException)
                {
                    // Malformed path, skip it.
                }
            }

            return null;
        }

        private static string Normalize(string path)
        {
            string full;

            try
            {
                full = Path.GetFullPath(path);
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (NotSupportedException)
            {
                return null;
            }
            catch (PathTooLongException)
            {
                return null;
            }

            // Path.GetFullPath keeps a trailing separator, so "/x" and "/x/" would be two
            // different roots for the same folder.
            var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            return trimmed.Length == 0 ? Path.DirectorySeparatorChar.ToString() : trimmed;
        }
    }
}
