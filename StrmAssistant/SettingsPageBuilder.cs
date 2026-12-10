using System.Collections.Generic;
using System.Linq;
using System;

using Emby.Media.Common.Extensions;
using Emby.Web.GenericEdit.Common;
using Emby.Web.GenericEdit.Elements.List;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit;

using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

using StrmAssistant.Common;
using StrmAssistant.Mod;
using StrmAssistant.Options;
using StrmAssistant.Properties;

using static StrmAssistant.Options.GeneralOptions;
using static StrmAssistant.Options.IntroSkipOptions;
using static StrmAssistant.Options.MediaInfoExtractOptions;
using static StrmAssistant.Options.MetadataEnhanceOptions;
using static StrmAssistant.Options.Utility;

namespace StrmAssistant
{
    /// <summary>
    /// Fills the choices and the status rows of the settings page every time it is shown: the
    /// library, user and enum pickers have to follow the server's current state, and the two
    /// warning rows describe why a patch or an exclusive feature is unavailable right now.
    /// </summary>
    internal sealed class SettingsPageBuilder
    {
        private readonly Plugin _plugin;
        private readonly PluginOptions _options;
        private readonly ILibraryManager _libraryManager;

        public SettingsPageBuilder(Plugin plugin, PluginOptions options, ILibraryManager libraryManager)
        {
            _plugin = plugin;
            _options = options;
            _libraryManager = libraryManager;
        }

        public void Build()
        {
            FillHeaderRows();
            FillExclusiveFeatureStatus();

            ApplyLibraryLists(CollectLibraries());
            ApplyExclusiveControlList();
            ApplyCatchupTaskList();
            ApplyExtractRadioLists();
            ApplyMetadataLists();
            ApplyIntroSkipLists();
            ApplyAboutRows();

            var users = CollectUsers();
            _options.IntroSkipOptions.UserList = users;

            FillSearchStatus();
        }

        // ---------------------------------------------------------------- header and status

        private void FillHeaderRows()
        {
            var disclaimer = _options.Disclaimer;
            disclaimer.Clear();
            var disclaimerRow = new GenericListItem
            {
                PrimaryText = Resources.DisclaimerButtonText,
                IconMode = ItemListIconMode.SmallRegular,
                HyperLink = "https://github.com/Shiyi9720/StrmAssistant-Enhanced#%E5%A3%B0%E6%98%8E"
            };

            disclaimerRow.Icon = IconNames.privacy_tip;
            disclaimer.Add(disclaimerRow);

            if (_options.ShowConflictPluginLoadedStatus)
            {
                SetStatus(_options.ConflictPluginLoadedStatus, ItemStatus.Warning,
                    Resources.PluginOptions_IncompatibleMessage_Please_uninstall_the_conflict_plugin_Strm_Extract,
                    string.Empty);
            }
            else
            {
                SetStatus(_options.ConflictPluginLoadedStatus, ItemStatus.None, string.Empty, string.Empty);
            }

            FillModStatus();
        }

        /// <summary>
        /// J-10: show which patch group failed instead of a permanent "everything is fine".
        /// </summary>
        private void FillModStatus()
        {
            if (PatchManager.IsModSuccess())
            {
                SetStatus(_options.ModStatus, ItemStatus.None, string.Empty, string.Empty);
                return;
            }

            var failureSummary = PatchManager.GetPatchFailureSummary();
            var caption = Resources.PluginOptions_IsHarmonyModFailed_Harmony_Mod_Failed;

            if (!string.IsNullOrEmpty(failureSummary))
            {
                caption = caption + " " + failureSummary;
            }

            SetStatus(_options.ModStatus, ItemStatus.Warning, caption, string.Empty);
        }

        /// <summary>
        /// Distinguishes "engine unavailable" (everything is down) from "only the
        /// ExclusiveExtract patch group is unavailable" (other features keep working).
        /// </summary>
        private void FillExclusiveFeatureStatus()
        {
            var extract = _options.MediaInfoExtractOptions;
            var row = extract.ExclusiveExtractUnavailableStatus;

            if (_plugin.IsExclusiveExtractSupported)
            {
                SetStatus(row, ItemStatus.None, string.Empty, string.Empty);
                return;
            }

            // The toggle itself is disabled by EnabledCondition; turning it off here makes
            // the state unambiguous and the status item says why it is not available.
            extract.ExclusiveExtract = false;

            var reason = ModAvailability.ResolveUnavailableReason(_plugin.IsModSupported,
                PatchManager.ModFailureReason, PatchManager.ExclusiveExtract?.PatchTracker.FailureReason);

            var caption = string.Format(
                Resources
                    .ModOptions_ExclusiveExtractUnavailable_Exclusive_Extract_is_unavailable__0___The_option_is_disabled_and_Emby_s_native_extraction_is_used_instead_,
                reason);

            SetStatus(row, ItemStatus.Warning, caption, string.Empty);
        }

        private static void SetStatus(StatusItem row, ItemStatus status, string caption, string statusText)
        {
            row.Caption = caption;
            row.StatusText = statusText;
            row.Status = status;
        }

        // ---------------------------------------------------------------- libraries and users

        private LibraryChoiceSet CollectLibraries()
        {
            var all = new List<EditorSelectOption>
            {
                FavoritesChoice()
            };

            var markerEnabled = new List<EditorSelectOption>
            {
                FavoritesChoice()
            };

            var tvOnly = new List<EditorSelectOption>();

            foreach (var item in _libraryManager.GetVirtualFolders())
            {
                if (Plugin.ExcludedCollectionTypes.Contains(item.CollectionType))
                {
                    continue;
                }

                var choice = new EditorSelectOption
                {
                    Value = item.ItemId,
                    Name = item.Name,
                    IsEnabled = true,
                };

                all.Add(choice);

                if (item.CollectionType != "tvshows" && item.CollectionType != null)
                {
                    continue;
                }

                tvOnly.Add(choice);

                if (item.LibraryOptions.EnableMarkerDetection)
                {
                    markerEnabled.Add(choice);
                }
            }

            return new LibraryChoiceSet(all, tvOnly, markerEnabled);
        }

        private static EditorSelectOption FavoritesChoice()
        {
            return new EditorSelectOption
            {
                Value = "-1",
                Name = Resources.Favorites,
                IsEnabled = true
            };
        }

        private void ApplyLibraryLists(LibraryChoiceSet libraries)
        {
            var extract = _options.MediaInfoExtractOptions;
            extract.LibraryList = libraries.All;

            if (_options.ExperienceEnhanceOptions.PinyinSortOptions != null)
            {
                _options.ExperienceEnhanceOptions.PinyinSortOptions.LibraryList =
                    libraries.All.Where(option => option.Value != "-1").ToList();
            }

            _options.MetadataEnhanceOptions.LibraryList = libraries.TvOnly;
            _options.ExperienceEnhanceOptions.BeautifyMissingMetadataLibraryList = libraries.TvOnly;
            _options.IntroSkipOptions.LibraryList = libraries.TvOnly;
            _options.IntroSkipOptions.MarkerEnabledLibraryList = libraries.MarkerEnabled;
            // per-library fingerprint overrides are hidden from the UI (see IntroSkipOptions)
        }

        private List<EditorSelectOption> CollectUsers()
        {
            var users = new List<EditorSelectOption>();

            foreach (var user in LibraryApi.AllUsers)
            {
                var userId = user.Key.InternalId.ToString();
                var name = AvatarFor(user.Value) + user.Key.Name;

                users.Add(new EditorSelectOption
                {
                    Value = userId,
                    Name = name,
                    IsEnabled = true,
                });
            }

            return users;
        }

        /// <summary>
        /// Crown for the server administrator, single person glyph for everyone else.
        /// </summary>
        private static string AvatarFor(bool isAdministrator)
        {
            return isAdministrator ? "\ud83d\udc51" : "\ud83d\udc64";
        }

        // ---------------------------------------------------------------- enum pickers

        private void ApplyExclusiveControlList()
        {
            var list = _options.MediaInfoExtractOptions.ExclusiveControlList;
            list.Clear();

            foreach (Enum control in Enum.GetValues(typeof(ExclusiveControl)))
            {
                list.Add(EnumChoice(control, Emby.Media.Common.Extensions.EnumExtensions.GetDescription(control)));
            }
        }

        private void ApplyCatchupTaskList()
        {
            var list = new List<EditorSelectOption>();

            foreach (Enum task in Enum.GetValues(typeof(CatchupTask)))
            {
                list.Add(EnumChoice(task, EnumExtensions.GetDescription(task)));
            }

            _options.GeneralOptions.CatchupTaskList = list;
        }

        private void ApplyExtractRadioLists()
        {
            var extract = _options.MediaInfoExtractOptions;

            var rows = new List<EditorRadioOption>(3);

            rows.Add(new EditorRadioOption
            {
                Value = PersistMediaInfoOption.Default,
                PrimaryText = Resources.MediaInfoExtractOptions_PersistMediaInfo_Persist_MediaInfo,
                SecondaryText =
                    Resources.MediaInfoExtractOptions_PersistMediaInfo_Persist_media_info_in_JSON_file__Default_is_OFF_
            });

            rows.Add(new EditorRadioOption
            {
                Value = PersistMediaInfoOption.Restore,
                PrimaryText = Resources.MediaInfoExtractOptions_MediaInfoRestoreMode_MediaInfo_Restore_Mode,
                SecondaryText =
                    Resources.MediaInfoExtractOptions_MediaInfoRestoreMode_Only_restore_media_info__chapters__and_video_thumbnails_from_JSON_or_BIF__skipping_extraction__Default_is_OFF_
            });

            rows.Add(new EditorRadioOption
            {
                Value = PersistMediaInfoOption.None,
                PrimaryText = Resources.PersistMediaInfoOption_None_None
            });

            extract.PersistMediaInfoOptionList = rows;
        }

        private void ApplyMetadataLists()
        {
            var metadata = _options.MetadataEnhanceOptions;

            var episodeRefresh = new List<EditorSelectOption>();

            foreach (Enum option in Enum.GetValues(typeof(EpisodeRefreshOption)))
            {
                episodeRefresh.Add(EnumChoice(option, EnumExtensions.GetDescription(option)));
            }

            metadata.EpisodeRefreshOptionList = episodeRefresh;

            metadata.RefreshPersonMode = metadata.GetEffectiveRefreshPersonMode().ToString();

            var personModes = new List<EditorRadioOption>();

            foreach (Enum mode in Enum.GetValues(typeof(RefreshPersonModeOption)))
            {
                personModes.Add(new EditorRadioOption
                {
                    Value = mode.ToString(),
                    PrimaryText = EnumExtensions.GetDescription(mode)
                });
            }

            metadata.RefreshPersonModeList = personModes;
        }

        private void ApplyIntroSkipLists()
        {
            var preferences = new List<EditorSelectOption>();

            foreach (Enum preference in Enum.GetValues(typeof(IntroSkipPreference)))
            {
                preferences.Add(EnumChoice(preference, EnumExtensions.GetDescription(preference)));
            }

            _options.IntroSkipOptions.IntroSkipPreferenceList = preferences;
        }

        private static EditorSelectOption EnumChoice(Enum value, string description)
        {
            return new EditorSelectOption
            {
                Value = value.ToString(),
                Name = description,
                IsEnabled = true,
            };
        }

        // ---------------------------------------------------------------- about and search

        private void ApplyAboutRows()
        {
            var about = _options.AboutOptions;
            about.VersionInfoList.Clear();

            var versionRow = new GenericListItem
            {
                PrimaryText = Plugin.VersionText(),
                IconMode = ItemListIconMode.SmallRegular
            };

            versionRow.Icon = IconNames.info;
            about.VersionInfoList.Add(versionRow);

            about.VersionInfoList.Add(LinkRow(Resources.Repo_Link, IconNames.code,
                "https://github.com/Shiyi9720/StrmAssistant-Enhanced"));

            about.VersionInfoList.Add(LinkRow(Resources.Wiki_Link, IconNames.menu_book,
                "https://github.com/Shiyi9720/StrmAssistant-Enhanced#%E8%83%BD%E5%8A%9B%E6%B8%85%E5%8D%95"));

            var acknowledgementRow = new GenericListItem
            {
                PrimaryText = Resources.Acknowledgement,
                IconMode = ItemListIconMode.SmallRegular,
            };

            acknowledgementRow.Icon = IconNames.handshake;
            about.VersionInfoList.Add(acknowledgementRow);
        }

        private static GenericListItem LinkRow(string text, IconNames icon, string url)
        {
            var row = new GenericListItem
            {
                PrimaryText = text,
                IconMode = ItemListIconMode.SmallRegular,
                HyperLink = url,
            };

            row.Icon = icon;
            return row;
        }

        private void FillSearchStatus()
        {
            var search = _options.SearchOptions;
            var status = Plugin.SearchIndexService.GetStatus();
            var row = search.IndexStatus;

            if (!status.Enabled)
            {
                SetStatus(row, ItemStatus.None, Resources.SearchOptions_IndexStatus_Disabled, string.Empty);
                return;
            }

            if (status.IsBuilding)
            {
                SetStatus(row, ItemStatus.InProgress,
                    string.Format(Resources.SearchOptions_IndexStatus_Building, Math.Round(status.Progress)),
                    string.Empty);
                return;
            }

            if (status.Ready)
            {
                SetStatus(row, ItemStatus.Succeeded,
                    string.Format(Resources.SearchOptions_IndexStatus_Ready, status.ItemCount,
                        status.BuiltAtUtc?.ToLocalTime().ToString("g") ?? "-"),
                    string.Empty);
                return;
            }

            SetStatus(row, ItemStatus.None, Resources.SearchOptions_IndexStatus_NotReady, string.Empty);
        }

        private sealed class LibraryChoiceSet
        {
            public LibraryChoiceSet(List<EditorSelectOption> all, List<EditorSelectOption> tvOnly,
                List<EditorSelectOption> markerEnabled)
            {
                All = all;
                TvOnly = tvOnly;
                MarkerEnabled = markerEnabled;
            }

            public List<EditorSelectOption> All { get; }

            public List<EditorSelectOption> TvOnly { get; }

            public List<EditorSelectOption> MarkerEnabled { get; }
        }
    }
}