using StrmAssistant.Common;
using StrmAssistant.Options;
using System;
using System.Collections.Generic;
using System.Linq;
using static StrmAssistant.Options.GeneralOptions;
using static StrmAssistant.Options.MediaInfoExtractOptions;

namespace StrmAssistant
{
    /// <summary>
    /// Drops selections from the options that no longer exist on the server (libraries and users
    /// that were removed, task names that are not enabled, mutually exclusive feature switches)
    /// before the options are written back to disk. A selection is always stored as the same
    /// comma separated id list the settings page posts.
    /// </summary>
    internal sealed class OptionSanitizer
    {
        private readonly PluginOptions _options;

        public OptionSanitizer(PluginOptions options)
        {
            _options = options;
        }

        public void Run()
        {
            SanitizeCatchupScope();
            SanitizeMergeSeriesPreference();
            SanitizeExtractLibraryScope();
            SanitizeExclusiveControls();
            SanitizeIntroSkipScopes();
            SanitizePinyinSortScope();
            SanitizeEpisodeGroupScope();
            SanitizeBeautifyScope();
            SanitizeMarkerScope();
        }

        private static string JoinedSelection(string value, IEnumerable<KeyValuePair<string, string>> allowed)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var allowedIds = new HashSet<string>(allowed.Select(entry => entry.Key));

            var kept = new List<string>();

            foreach (var id in value.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (allowedIds.Contains(id))
                {
                    kept.Add(id);
                }
            }

            return string.Join(",", kept);
        }

        private static IEnumerable<KeyValuePair<string, string>> FromList<T>(IEnumerable<T> items,
            Func<T, string> value, Func<T, string> name)
        {
            return items.Select(item => new KeyValuePair<string, string>(value(item), name(item)));
        }

        private void SanitizeCatchupScope()
        {
            var general = _options.GeneralOptions;

            if (string.IsNullOrEmpty(general.CatchupTaskScope))
            {
                general.CatchupTaskScope = CatchupTask.MediaInfo.ToString();
                return;
            }

            if (_options.IntroSkipOptions.UnlockIntroSkip)
            {
                return;
            }

            var fingerprint = CatchupTask.Fingerprint.ToString();
            var kept = new List<string>();

            foreach (var task in general.CatchupTaskScope.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (task != fingerprint)
                {
                    kept.Add(task);
                }
            }

            general.CatchupTaskScope = string.Join(",", kept);
        }

        private void SanitizeMergeSeriesPreference()
        {
            var experience = _options.ExperienceEnhanceOptions;
            var preference = experience.MergeSeriesPreference;

            if (Enum.IsDefined(typeof(ExperienceEnhanceOptions.MergeSeriesScopeOption), preference))
            {
                return;
            }

            experience.MergeSeriesPreference = ExperienceEnhanceOptions.MergeSeriesScopeOption.LibraryScope;
        }

        private void SanitizeExtractLibraryScope()
        {
            var extract = _options.MediaInfoExtractOptions;
            extract.LibraryScope = JoinedSelection(extract.LibraryScope,
                FromList(extract.LibraryList, option => option.Value, option => option.Name));
        }

        private void SanitizeExclusiveControls()
        {
            var extract = _options.MediaInfoExtractOptions;
            var raw = extract.ExclusiveControlFeatures;

            if (string.IsNullOrEmpty(raw))
            {
                return;
            }

            var selected = raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToList();

            var catchAllBlock = ExclusiveControl.CatchAllBlock.ToString();
            var catchAllAllow = ExclusiveControl.CatchAllAllow.ToString();
            var extractOnChange = ExclusiveControl.ExtractOnFileChange.ToString();
            var ignoreChange = ExclusiveControl.IgnoreFileChange.ToString();

            if (selected.Contains(catchAllBlock))
            {
                selected.RemoveAll(f => f == catchAllAllow || f == extractOnChange);
            }

            if (selected.Contains(ignoreChange))
            {
                selected.RemoveAll(f => f == extractOnChange);
            }

            extract.ExclusiveControlFeatures = string.Join(",", selected);
        }

        private void SanitizeIntroSkipScopes()
        {
            var introSkip = _options.IntroSkipOptions;

            introSkip.LibraryScope = JoinedSelection(introSkip.LibraryScope,
                FromList(introSkip.LibraryList, option => option.Value, option => option.Name));

            introSkip.UserScope = JoinedSelection(introSkip.UserScope,
                FromList(introSkip.UserList, option => option.Value, option => option.Name));
        }

        private void SanitizePinyinSortScope()
        {
            var pinyin = _options.ExperienceEnhanceOptions.PinyinSortOptions;

            if (pinyin?.LibraryList == null)
            {
                return;
            }

            pinyin.LibraryScope = JoinedSelection(pinyin.LibraryScope,
                FromList(pinyin.LibraryList, option => option.Value, option => option.Name));
        }

        private void SanitizeEpisodeGroupScope()
        {
            var metadata = _options.MetadataEnhanceOptions;

            if (metadata?.LibraryList == null)
            {
                return;
            }

            var allowed = FromList(metadata.LibraryList, option => option.Value, option => option.Name);
            metadata.EpisodeGroupLibraryScope = JoinedSelection(metadata.EpisodeGroupLibraryScope, allowed);
        }

        private void SanitizeBeautifyScope()
        {
            var experience = _options.ExperienceEnhanceOptions;
            var list = experience.BeautifyMissingMetadataLibraryList;

            if (list == null)
            {
                return;
            }

            experience.BeautifyMissingMetadataLibraryScope = JoinedSelection(
                experience.BeautifyMissingMetadataLibraryScope,
                FromList(list, option => option.Value, option => option.Name));
        }

        private void SanitizeMarkerScope()
        {
            var introSkip = _options.IntroSkipOptions;
            var raw = introSkip.MarkerEnabledLibraryScope;

            if (raw == null)
            {
                return;
            }

            var parts = raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Contains("-1"))
            {
                introSkip.MarkerEnabledLibraryScope = "-1";
                return;
            }

            introSkip.MarkerEnabledLibraryScope = JoinedSelection(raw,
                FromList(introSkip.MarkerEnabledLibraryList, option => option.Value, option => option.Name));
        }
    }
}