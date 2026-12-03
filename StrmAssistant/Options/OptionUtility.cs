using Emby.Media.Common.Extensions;
using MediaBrowser.Controller.Entities;
using StrmAssistant.Common;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using static StrmAssistant.Options.GeneralOptions;
using static StrmAssistant.Options.IntroSkipOptions;
using static StrmAssistant.Options.MediaInfoExtractOptions;

namespace StrmAssistant.Options
{
    /// <summary>
    /// Caches the option values that are read on hot paths - the exclusive control features,
    /// the catch up task scope and the intro skip preferences - so the configuration does not
    /// have to be parsed again for every item the plugin touches.
    /// </summary>
    public static class Utility
    {
        private static HashSet<string> _selectedExclusiveFeatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static HashSet<string> _selectedCatchupTasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static HashSet<string> _selectedIntroSkipPreferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static void InitializeOptionCache()
        {
            UpdateExclusiveControlFeatures();
            UpdateCatchupScope();
            UpdateIntroSkipPreferences();
        }

        public static void UpdateExclusiveControlFeatures(MediaInfoExtractOptions options = null)
        {
            options ??= Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;

            var featureSet = BuildSelectionSet(options.ExclusiveControlFeatures);

            ApplyModeImpliedFeatures(featureSet, options.PersistMediaInfoMode);

            _selectedExclusiveFeatures = featureSet;
        }

        /// <summary>The exclusive features a persist mode turns on in addition to the selection.</summary>
        private static void ApplyModeImpliedFeatures(HashSet<string> featureSet, string persistMediaInfoMode)
        {
            if (persistMediaInfoMode == PersistMediaInfoOption.Restore.ToString())
            {
                featureSet.UnionWith(new[]
                {
                    ExclusiveControl.IgnoreFileChange.ToString(),
                    ExclusiveControl.CatchAllBlock.ToString()
                });

                return;
            }

            if (persistMediaInfoMode == PersistMediaInfoOption.None.ToString())
            {
                featureSet.Add(ExclusiveControl.NoPersistIntegration.ToString());
            }
        }

        public static bool IsExclusiveFeatureSelected(long? itemId = null,
            params ExclusiveControl[] featuresToCheck)
        {
            if (itemId.HasValue)
            {
                var overrides = ItemFeatureOverrides.Get(itemId.Value);
                if (overrides != null)
                {
                    return AnySelected(overrides, featuresToCheck);
                }
            }

            return AnySelected(_selectedExclusiveFeatures, featuresToCheck);
        }

        public static bool IsExclusiveFeatureSelected(params ExclusiveControl[] featuresToCheck)
        {
            return IsExclusiveFeatureSelected(null, featuresToCheck);
        }

        public static void EnableItemExclusiveFeatures(long itemId, params ExclusiveControl[] features)
        {
            ItemFeatureOverrides.Enable(itemId, features);
        }

        public static void DisableItemExclusiveFeatures(long itemId, params ExclusiveControl[] features)
        {
            ItemFeatureOverrides.Disable(itemId, features);
        }

        public static void ClearItemExclusiveFeatures(long itemId)
        {
            ItemFeatureOverrides.Clear(itemId);
        }

        public static string GetSelectedExclusiveFeatureDescription()
        {
            return DescribeSelection<ExclusiveControl>(_selectedExclusiveFeatures);
        }

        public static void UpdateCatchupScope()
        {
            var catchupTaskScope = Plugin.Instance.GetPluginOptions().GeneralOptions.CatchupTaskScope;

            _selectedCatchupTasks = BuildSelectionSet(catchupTaskScope);
        }

        public static bool IsCatchupTaskSelected(params CatchupTask[] tasksToCheck)
        {
            return AnySelected(_selectedCatchupTasks, tasksToCheck);
        }

        public static string GetSelectedCatchupTaskDescription()
        {
            return DescribeSelection<CatchupTask>(_selectedCatchupTasks);
        }

        public static void UpdateIntroSkipPreferences()
        {
            var currentPreferences = Plugin.Instance.GetPluginOptions().IntroSkipOptions.IntroSkipPreferences;

            _selectedIntroSkipPreferences = BuildSelectionSet(currentPreferences);
        }

        public static bool IsIntroSkipPreferenceSelected(params IntroSkipPreference[] preferencesToCheck)
        {
            return AnySelected(_selectedIntroSkipPreferences, preferencesToCheck);
        }

        public static string GetSelectedIntroSkipPreferenceDescription()
        {
            return DescribeSelection<IntroSkipPreference>(_selectedIntroSkipPreferences);
        }

        public static string[] GetValidLibraryIds(string scope)
        {
            return GetValidLibraryIds(scope, out _);
        }

        /// <summary>
        /// Resolves a library-scope option value to the ids that still exist.
        /// <paramref name="malformed"/> is true when the value is non-empty but every segment
        /// failed to parse; callers must fail safe (select nothing) instead of treating the
        /// resulting empty array as the documented "all libraries" value.
        /// </summary>
        public static string[] GetValidLibraryIds(string scope, out bool malformed)
        {
            malformed = false;

            var kind = LibraryScopeParser.Classify(scope, out var parsedIds);

            if (kind == LibraryScopeKind.Malformed)
            {
                malformed = true;
                Plugin.Instance?.Logger?.Warn(
                    "LibraryScope - Ignoring malformed scope value (expected comma separated library ids): \"" +
                    scope + "\"");
                return Array.Empty<string>();
            }

            if (kind == LibraryScopeKind.Empty) return Array.Empty<string>();

            var internalIds = BaseItem.LibraryManager.GetInternalItemIds(new InternalItemsQuery { ItemIds = parsedIds });
            var validIds = new string[internalIds.Length];

            for (var i = 0; i < internalIds.Length; i++)
            {
                validIds[i] = internalIds[i].ToString();
            }

            return validIds;
        }

        /// <summary>Splits a comma separated option value into its non empty parts.</summary>
        private static string[] SplitOptionValue(string rawValue)
        {
            if (rawValue == null) return Array.Empty<string>();

            return rawValue.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>Turns a comma separated option value into a case insensitive selection set.</summary>
        private static HashSet<string> BuildSelectionSet(string rawValue)
        {
            return new HashSet<string>(SplitOptionValue(rawValue), StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>True when at least one of the given values is part of the selection.</summary>
        private static bool AnySelected<TEnum>(IEnumerable<string> selection, IEnumerable<TEnum> values)
            where TEnum : struct, Enum
        {
            return values.Any(value => selection.Contains(value.ToString()));
        }

        /// <summary>
        /// Renders the part of a selection that maps onto a known enum value, sorted by that
        /// value and using its localized description.
        /// </summary>
        private static string DescribeSelection<TEnum>(IEnumerable<string> selection) where TEnum : struct, Enum
        {
            var knownValues = new List<TEnum>();

            foreach (var name in selection)
            {
                if (Enum.TryParse(name.Trim(), true, out TEnum value)) knownValues.Add(value);
            }

            knownValues.Sort();

            var descriptions = new List<string>(knownValues.Count);

            foreach (var value in knownValues)
            {
                descriptions.Add(value.GetDescription());
            }

            return string.Join(", ", descriptions);
        }

        /// <summary>
        /// Exclusive control features that were switched on or off for a single item, on top of
        /// the ones the options page defines.
        /// </summary>
        private static class ItemFeatureOverrides
        {
            private static readonly ConcurrentDictionary<long, ConcurrentDictionary<string, byte>> Overrides =
                new ConcurrentDictionary<long, ConcurrentDictionary<string, byte>>();

            /// <summary>The features of one item, or null when the item has no overrides.</summary>
            public static IEnumerable<string> Get(long itemId)
            {
                return Overrides.TryGetValue(itemId, out var features) ? features.Keys : null;
            }

            public static void Enable(long itemId, IEnumerable<ExclusiveControl> features)
            {
                var set = Overrides.GetOrAdd(itemId, _ => new ConcurrentDictionary<string, byte>());

                foreach (var feature in features)
                {
                    set.TryAdd(feature.ToString(), 0);
                }
            }

            public static void Disable(long itemId, IEnumerable<ExclusiveControl> features)
            {
                if (!Overrides.TryGetValue(itemId, out var set)) return;

                foreach (var feature in features)
                {
                    set.TryRemove(feature.ToString(), out _);
                }

                if (set.IsEmpty)
                {
                    Overrides.TryRemove(itemId, out _);
                }
            }

            public static void Clear(long itemId)
            {
                Overrides.TryRemove(itemId, out _);
            }
        }
    }
}
