namespace StrmAssistant.Web.Helper
{
    /// <summary>
    /// Builds the client-side script that routes the Emby web client's search requests to the
    /// plugin endpoint. Kept free of Emby types so the generated script can be asserted in the
    /// verification project.
    /// </summary>
    internal static class ChineseSearchScript
    {
        public static string Build(bool enabled)
        {
            if (!enabled) return string.Empty;

            return @"
(function () {
    'use strict';

    function toCsv(value) {
        if (!value) return null;
        if (Array.isArray(value)) return value.join(',');
        return value;
    }

    function buildParams(query) {
        return {
            Q: query.SearchTerm,
            ParentId: query.ParentId,
            Limit: query.Limit,
            StartIndex: query.StartIndex,
            IncludeItemTypes: toCsv(query.IncludeItemTypes),
            ExcludeItemTypes: toCsv(query.ExcludeItemTypes),
            Fields: toCsv(query.Fields),
            ImageTypeLimit: query.ImageTypeLimit,
            EnableImages: query.EnableImages,
            EnableUserData: query.EnableUserData
        };
    }

    // Item types the Chinese index actually contains. A getItems() search restricted to
    // anything else - the person picker in the metadata editor asks for Person, for example -
    // must keep Emby's native behaviour, otherwise it would return movies for a person query.
    var indexedTypes = ['Movie', 'Series', 'Episode', 'BoxSet', 'Season', 'MusicAlbum',
        'MusicVideo', 'Video', 'Audio', 'Playlist', 'Trailer'];

    // The Emby web client searches from several places and only the search page's top results
    // use getSearchResults(). The navigation drawer search box on the home screen (the box most
    // people actually type into) and the per-type sections of the search page call getItems()
    // with a SearchTerm. Patching getSearchResults() alone left pinyin and initials dead in
    // exactly those boxes: Chinese characters kept working through Emby's own search, which is
    // why the report said pinyin does nothing while a Chinese title still showed up (issue #3).
    function isIndexableSearch(options) {
        if (!options || !options.SearchTerm) return false;
        // A folder-scoped search keeps Emby's native semantics: the index is library-wide and
        // the plugin search endpoint does not narrow by ParentId.
        if (options.ParentId) return false;
        // A non-recursive query only looks at one level and IsNewOrPremiere is a native filter
        // the plugin endpoint does not implement; both must keep Emby's own semantics.
        if (options.Recursive === false) return false;
        if (options.IsNewOrPremiere != null) return false;
        var types = toCsv(options.IncludeItemTypes);
        if (!types) return true;
        return types.split(',').some(function (type) {
            return indexedTypes.indexOf(type.trim()) !== -1;
        });
    }

    function patch(apiClient) {
        var proto = Object.getPrototypeOf(apiClient);
        if (!proto) return false;
        if (proto.__strmAssistantChineseSearchPatched) return true;
        if (typeof proto.getItems !== 'function') return false;

        var originalItems = proto.getItems;
        var originalSearch = typeof proto.getSearchResults === 'function'
            ? proto.getSearchResults
            : null;
        var nativeDepth = 0;

        // Resolves with the plugin result, or null when the plugin endpoint is unavailable or
        // was never reachable; the caller then falls back to Emby's own search. A synchronous
        // throw (broken client, bad URL) must fall back as well instead of breaking search.
        function callIndex(self, query, signal) {
            try {
                var url = self.getUrl('StrmAssistant/Search', buildParams(query));
                return self.getJSON(url, signal).then(function (result) {
                    return result && result.Available !== false ? result : null;
                }, function () {
                    return null;
                });
            } catch (e) {
                return null;
            }
        }

        proto.getItems = function (userId, options, signal) {
            var self = this;
            var args = arguments;
            // Emby's own getSearchResults() calls getItems() internally; while we are running
            // it as a fallback, do not route back into the plugin.
            if (nativeDepth > 0 || !isIndexableSearch(options)) {
                return originalItems.apply(self, args);
            }
            var pending = callIndex(self, options, signal);
            if (!pending) return originalItems.apply(self, args);
            return pending.then(function (result) {
                return result || originalItems.apply(self, args);
            });
        };

        if (originalSearch) {
            proto.getSearchResults = function (query, signal) {
                var self = this;
                var args = arguments;
                // The search page can be opened scoped to a library (ParentId) and its query
                // carries the same restrictions getItems() does; use the same filter.
                if (!isIndexableSearch(query)) return originalSearch.apply(self, args);

                var pending = callIndex(self, query, signal);
                if (!pending) return originalSearch.apply(self, args);
                return pending.then(function (result) {
                    if (!result) {
                        nativeDepth++;
                        try {
                            return originalSearch.apply(self, args);
                        } finally {
                            nativeDepth--;
                        }
                    }

                    var needsTypes = !(query.StartIndex || query.IncludeItemTypes ||
                        query.IncludeSearchTypes === false);
                    if (!needsTypes || typeof self.getItemTypes !== 'function') return result;

                    return self.getItemTypes(self.getCurrentUserId(), query, signal).then(function (types) {
                        if (types && types.Items) result.ItemTypes = types.Items;
                        return result;
                    }, function () {
                        return result;
                    });
                });
            };
        }

        proto.__strmAssistantChineseSearchPatched = true;
        return true;
    }

    var attempts = 0;
    var timer = setInterval(function () {
        attempts++;
        try {
            require(['connectionManager']).then(function (modules) {
                var connectionManager = modules && modules[0];
                var apiClient = connectionManager && connectionManager.currentApiClient &&
                    connectionManager.currentApiClient();
                try {
                    if (apiClient && patch(apiClient)) clearInterval(timer);
                } catch (e) { }
            }, function () { });
        } catch (e) { }
        if (attempts > 60) clearInterval(timer);
    }, 2000);
})();
";
        }
    }
}
