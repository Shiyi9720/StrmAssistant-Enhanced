using MediaBrowser.Controller.Configuration;
using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;


namespace StrmAssistant.Web.Helper
{
    /// <summary>
    /// Serves the web-client module the plugin has to patch, read straight from the Emby
    /// installation. Nothing of the original file is kept in the repository, so the module we
    /// hand to the browser always matches the client version running on the server.
    /// </summary>
    internal static class EmbyWebAssetProvider
    {
        private static readonly object Gate = new object();

        private static IServerConfigurationManager _configurationManager;
        private static string _modulePath;
        private static string _moduleContent;
        private static DateTime _moduleStampUtc;
        private static bool _missingFileReported;

        /// <summary>
        /// Remembers the server configuration and drops any cached module, so the next read
        /// resolves the web client again.
        /// </summary>
        public static void Initialize(IServerConfigurationManager configurationManager)
        {
            lock (Gate)
            {
                _configurationManager = configurationManager;
                _modulePath = null;
                _moduleContent = null;
                _moduleStampUtc = default;
                _missingFileReported = false;
            }
        }

        /// <summary>
        /// Returns the current content of Emby's shortcuts module, or an empty string when the
        /// module cannot be located. The result is cached and refreshed whenever the file on
        /// disk changes (an Emby update replaces the whole web client).
        /// </summary>
        public static string GetShortcutsModule()
        {
            lock (Gate)
            {
                var cached = ReadCachedModule();

                return cached ?? string.Empty;
            }
        }

        /// <summary>Path of the module currently in use, for diagnostics.</summary>
        public static string CurrentModulePath
        {
            get
            {
                lock (Gate)
                {
                    return _modulePath;
                }
            }
        }

        private static string ReadCachedModule()
        {
            if (!string.IsNullOrEmpty(_modulePath))
            {
                if (TryReadIfChanged(_modulePath, out var refreshed)) return refreshed;

                // The file vanished (web client replaced by an update): keep the last good copy
                // for this request and look for the new location afterwards.
                ReportMissingModule();

                if (!string.IsNullOrEmpty(_moduleContent)) return _moduleContent;

                _modulePath = null;
            }

            var path = EmbyWebAssetLocator.ResolveShortcutsModule(BuildSearchRoots());

            if (string.IsNullOrEmpty(path))
            {
                ReportMissingModule();
                return null;
            }

            if (!EmbyWebAssetLocator.TryReadTextFile(path, out var content) || string.IsNullOrEmpty(content))
            {
                ReportMissingModule();
                return null;
            }

            _modulePath = path;
            _moduleContent = content;
            _moduleStampUtc = SafeWriteTime(path);
            _missingFileReported = false;

            return content;
        }

        private static bool TryReadIfChanged(string path, out string content)
        {
            content = null;

            try
            {
                if (!File.Exists(path)) return false;

                var stamp = SafeWriteTime(path);

                if (stamp == _moduleStampUtc && !string.IsNullOrEmpty(_moduleContent))
                {
                    content = _moduleContent;
                    return true;
                }

                if (!EmbyWebAssetLocator.TryReadTextFile(path, out var fresh) || string.IsNullOrEmpty(fresh))
                {
                    content = _moduleContent;
                    return !string.IsNullOrEmpty(content);
                }

                _moduleContent = fresh;
                _moduleStampUtc = stamp;

                content = fresh;
                return true;
            }
            catch (IOException)
            {
                content = _moduleContent;
                return !string.IsNullOrEmpty(content);
            }
            catch (UnauthorizedAccessException)
            {
                content = _moduleContent;
                return !string.IsNullOrEmpty(content);
            }
        }

        private static void ReportMissingModule()
        {
            if (_missingFileReported) return;

            _missingFileReported = true;

            Plugin.Instance?.Logger?.Error(
                $"{nameof(EmbyWebAssetProvider)} - Emby's '{EmbyWebAssetLocator.ShortcutsModuleRelativePath}' " +
                "could not be located in the server installation; the shortcut menu will not work");
        }

        private static DateTime SafeWriteTime(string path)
        {
            try
            {
                return File.GetLastWriteTimeUtc(path);
            }
            catch (IOException)
            {
                return DateTime.MinValue;
            }
            catch (UnauthorizedAccessException)
            {
                return DateTime.MinValue;
            }
        }

        /// <summary>
        /// Collects every place that may hold the web client: the resources folder Emby reports,
        /// the server's working directory and the folder of the server assembly itself.
        /// </summary>
        private static IEnumerable<string> BuildSearchRoots()
        {
            var serverPaths = _configurationManager?.ApplicationPaths;

            var candidates = new List<string>();

            if (serverPaths != null)
            {
                candidates.Add(serverPaths.ApplicationResourcesPath);
                candidates.Add(serverPaths.RootFolderPath);
            }

            candidates.Add(AppDomain.CurrentDomain.BaseDirectory);
            candidates.Add(AppContext.BaseDirectory);

            var serverAssemblyDirectory = GetServerAssemblyDirectory();

            if (!string.IsNullOrEmpty(serverAssemblyDirectory)) candidates.Add(serverAssemblyDirectory);

            var roots = EmbyWebAssetLocator.DistinctRoots(candidates).ToList();

            // The resources folder sometimes is the web client folder's parent, sometimes the
            // folder itself - probe the parent as well.
            var expanded = new List<string>(roots);

            foreach (var root in roots)
            {
                var parent = Path.GetDirectoryName(root);

                if (!string.IsNullOrEmpty(parent)) expanded.Add(parent);
            }

            return EmbyWebAssetLocator.DistinctRoots(expanded);
        }

        private static string GetServerAssemblyDirectory()
        {
            try
            {
                var assembly = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, "Emby.Server.Implementations",
                        StringComparison.OrdinalIgnoreCase));

                if (assembly is null) return null;

                var location = assembly.Location;

                if (string.IsNullOrEmpty(location)) return null;

                return Path.GetDirectoryName(location);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
