using StrmAssistant.Web.Helper;
using System;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// Regression coverage for the client half of issue #3. The Emby web client searches from
    /// several code paths: the search page's top results call getSearchResults(), while the
    /// navigation-drawer search box on the home screen and the per-type sections call getItems().
    /// The injected script used to patch getSearchResults() OR getItems(), so on the versions
    /// where both exist the getItems() patch never ran and pinyin/initials were dead in the box
    /// most people use. These tests pin that both are patched, and pin the guards that keep
    /// non-search and non-indexable requests on Emby's native path.
    /// </summary>
    internal static class ChineseSearchScriptTests
    {
        public static void Run(TestRunner runner)
        {
            Disabled(runner);
            PatchesBothPaths(runner);
            Guards(runner);
            Fallback(runner);
            StringSafety(runner);
        }

        private static void Disabled(TestRunner runner)
        {
            runner.Section("C1. script is empty when the option is off");

            runner.EqualString("C1 disabled", string.Empty, ChineseSearchScript.Build(false));
            runner.Check("C1 enabled is not empty", ChineseSearchScript.Build(true).Length > 0);
        }

        /// <summary>
        /// The root cause: getItems() must be patched independently of whether
        /// getSearchResults() exists, never in an else branch of it.
        /// </summary>
        private static void PatchesBothPaths(TestRunner runner)
        {
            runner.Section("C2. getItems and getSearchResults are both patched");

            var script = ChineseSearchScript.Build(true);

            runner.Check("C2 getItems patched",
                script.Contains("proto.getItems = function"));
            runner.Check("C2 getSearchResults patched",
                script.Contains("proto.getSearchResults = function"));
            runner.Check("C2 getSearchResults is optional, not exclusive",
                script.Contains("var originalSearch = typeof proto.getSearchResults === 'function'"));
            runner.Check("C2 no else-if gating of getItems",
                !script.Contains("else if (typeof proto.getItems"));
            runner.Check("C2 native methods captured as originals",
                script.Contains("var originalItems = proto.getItems;"));
            runner.Check("C2 patch is idempotent",
                script.Contains("__strmAssistantChineseSearchPatched"));
        }

        private static void Guards(TestRunner runner)
        {
            runner.Section("C3. only indexable searches reach the plugin endpoint");

            var script = ChineseSearchScript.Build(true);

            runner.Check("C3 requires a SearchTerm",
                script.Contains("if (!options || !options.SearchTerm) return false;"));
            runner.Check("C3 folder-scoped searches stay native",
                script.Contains("if (options.ParentId) return false;"));
            runner.Check("C3 non-recursive searches stay native",
                script.Contains("if (options.Recursive === false) return false;"));
            runner.Check("C3 IsNewOrPremiere searches stay native",
                script.Contains("if (options.IsNewOrPremiere != null) return false;"));
            runner.Check("C3 type-restricted searches are filtered",
                script.Contains("indexedTypes.indexOf(type.trim())"));
            runner.Check("C3 getSearchResults uses the same filter",
                script.Contains(
                    "if (!isIndexableSearch(query)) return originalSearch.apply(self, args);"));
            runner.Check("C3 Person is not an indexed type",
                !script.Contains("'Person'"));

            foreach (var type in new[]
                     {
                         "Movie", "Series", "Episode", "BoxSet", "Season", "MusicAlbum",
                         "MusicVideo", "Video", "Audio", "Playlist", "Trailer"
                     })
            {
                runner.Check("C3 indexed type " + type, script.Contains("'" + type + "'"));
            }
        }

        private static void Fallback(TestRunner runner)
        {
            runner.Section("C4. index-off and error responses fall back to Emby");

            var script = ChineseSearchScript.Build(true);
            var compactScript = script
                .Replace(" ", string.Empty)
                .Replace("\n", string.Empty)
                .Replace("\r", string.Empty);

            runner.Check("C4 endpoint",
                script.Contains("self.getUrl('StrmAssistant/Search', buildParams(query))"));
            runner.Check("C4 Available false falls back",
                script.Contains("result.Available !== false ? result : null"));
            runner.Check("C4 rejected requests fall back",
                compactScript.Contains("function(){returnnull;}"));
            runner.Check("C4 synchronous failures fall back",
                compactScript.Contains("catch(e){returnnull;}"));
            runner.Check("C4 getItems falls back to original",
                script.Contains("return result || originalItems.apply(self, args);"));
            runner.Check("C4 no recursion through native search",
                script.Contains("nativeDepth > 0"));
            runner.Check("C4 result type counts for getSearchResults",
                script.Contains("self.getItemTypes(self.getCurrentUserId(), query, signal)"));
            runner.Check("C4 query parameters passed through",
                script.Contains("Q: query.SearchTerm") &&
                script.Contains("IncludeItemTypes: toCsv(query.IncludeItemTypes)"));
        }

        private static void StringSafety(TestRunner runner)
        {
            runner.Section("C5. generated script is safe inside the verbatim C# string");

            var script = ChineseSearchScript.Build(true);

            runner.Check("C5 no double quotes", script.IndexOf('"') < 0);
            runner.Check("C5 braces balanced",
                script.Split('{').Length == script.Split('}').Length);
            runner.Check("C5 parentheses balanced",
                script.Split('(').Length == script.Split(')').Length);
            runner.Check("C5 runs after the module loader is ready",
                script.Contains("require(['connectionManager'])"));
        }
    }
}
