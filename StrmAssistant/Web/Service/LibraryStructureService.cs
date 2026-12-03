using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;
using StrmAssistant.Common;
using StrmAssistant.Web.Api;
using System;

namespace StrmAssistant.Web.Service
{
    /// <summary>
    /// Backs the "copy virtual folder" shortcut. The copy keeps every option of the source
    /// library but starts with no media paths, so the user can point it at a different share
    /// without re-entering the settings by hand.
    /// </summary>
    public class LibraryStructureService : IService, IRequiresRequest
    {
        private readonly ILibraryManager _libraryManager;

        public LibraryStructureService(ILibraryManager libraryManager)
        {
            _libraryManager = libraryManager;
        }

        private static ILogger Logger => Plugin.Instance?.Logger;

        public IRequest Request { get; set; }

        public void Post(CopyVirtualFolder request)
        {
            var sourceLibrary = ItemIdResolver.TryGet(_libraryManager, request?.Id, "CopyVirtualFolder");

            // The id comes from the client; a stale id or a non-library item must be a no-op
            // rather than a null dereference behind a 500.
            if (sourceLibrary is null)
            {
                Logger?.Warn("CopyVirtualFolder - source library not found: " + request?.Id);
                return;
            }

            var sourceOptions = _libraryManager.GetLibraryOptions(sourceLibrary);

            if (sourceOptions is null)
            {
                Logger?.Warn("CopyVirtualFolder - source library has no options: " + sourceLibrary.Name);
                return;
            }

            // A fresh Random per request can pick the same seed inside one tick, and the instance
            // is not thread safe; ConcurrentRandom keeps the suffix unique across callers.
            var suffix = ConcurrentRandom.Next(100, 999);
            var targetName = BuildCopyName(sourceLibrary.Name, suffix);

            var targetOptions = LibraryApi.CopyLibraryOptions(sourceOptions);
            targetOptions.PathInfos = Array.Empty<MediaPathInfo>();

            _libraryManager.AddVirtualFolder(targetName, targetOptions, false);
            Logger?.Info("CopyVirtualFolder - copied '" + sourceLibrary.Name + "' to '" + targetName + "'");
        }

        private static string BuildCopyName(string sourceName, int suffix)
        {
            return (sourceName ?? string.Empty) + " #" + suffix;
        }
    }
}
