using System;
using System.Globalization;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Normalizes an item id supplied by a client before it reaches Emby's lookup.
    ///
    /// Emby's <c>GetItemById</c> accepts either the internal numeric id (what the API returns
    /// for most items) or a GUID, and throws <see cref="FormatException"/> for anything else.
    /// Both forms are accepted here; a hyphenated GUID is converted to the 32-character form
    /// Emby uses internally so scripts and old bookmarks keep working.
    /// </summary>
    internal static class ItemIdNormalizer
    {
        internal static bool TryNormalize(string itemId, out string normalized)
        {
            normalized = null;

            if (string.IsNullOrWhiteSpace(itemId)) return false;

            if (long.TryParse(itemId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                normalized = itemId;
                return true;
            }

            if (Guid.TryParse(itemId, out var guid))
            {
                normalized = guid.ToString("N");
                return true;
            }

            return false;
        }
    }
}
