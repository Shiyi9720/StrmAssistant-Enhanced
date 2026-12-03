using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using StrmAssistant.Common;
using System;

namespace StrmAssistant.Web.Service
{
    /// <summary>
    /// Resolves a client-supplied item id without letting a malformed value escape as a 500.
    /// The shortcut endpoints are driven by scripts and old bookmarks, so a bad id should end
    /// as a warning and a no-op rather than a server error.
    /// </summary>
    internal static class ItemIdResolver
    {
        internal static BaseItem TryGet(ILibraryManager libraryManager, string itemId, string context)
        {
            if (libraryManager is null) return null;

            if (!ItemIdNormalizer.TryNormalize(itemId, out var normalized))
            {
                if (!string.IsNullOrWhiteSpace(itemId))
                {
                    Plugin.Instance?.Logger?.Warn(context + " - invalid item id: " + itemId);
                }

                return null;
            }

            try
            {
                return libraryManager.GetItemById(normalized);
            }
            catch (Exception e)
            {
                // The lookup can still fail for values that parse but are not ids; the endpoint
                // must not turn that into a 500 either.
                Plugin.Instance?.Logger?.Warn(context + " - item lookup failed for " + itemId + ": " + e.Message);
                return null;
            }
        }
    }
}
