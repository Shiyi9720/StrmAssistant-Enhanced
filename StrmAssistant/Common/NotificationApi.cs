using Emby.Notifications;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Notifications;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Session;
using StrmAssistant.Properties;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.Common
{
    public class NotificationApi
    {
        private const int SeriesNotificationDelayMs = 40000;
        private const string NotificationSettingsKey = "usernotifications";

        private readonly ILogger _logger;
        private readonly INotificationManager _notificationManager;
        private readonly IUserManager _userManager;
        private readonly ISessionManager _sessionManager;
        private readonly ILibraryManager _libraryManager;

        private readonly object _seriesNotificationLock = new object();
        private readonly Dictionary<string, PendingSeriesChange> _pendingSeriesChanges =
            new Dictionary<string, PendingSeriesChange>();
        private Timer _seriesNotificationTimer;

        /// <summary>
        /// Before-images for the metadata.update field diff. Only populated while the metadata
        /// notification switch is on; a bounded size keeps a long-running server safe.
        /// </summary>
        private const int SnapshotCapacity = 20000;
        private readonly ConcurrentDictionary<long, MetadataSnapshot> _snapshots =
            new ConcurrentDictionary<long, MetadataSnapshot>();

        private sealed class PendingSeriesChange
        {
            public long SeriesId { get; set; }
            public bool Added { get; set; }
            public string SeriesName { get; set; }
            public string Path { get; set; }
            public Dictionary<int, SortedSet<int>> Seasons { get; } = new Dictionary<int, SortedSet<int>>();
        }

        // NOTE: notification text is produced via the strongly-typed generated Resources class
        // (Resources.SomeKey), which reads the assembly-wide static Resources.Culture. That static
        // is shared by every thread, so assigning Resources.Culture per call let concurrent
        // notifications overwrite each other's language. It is intentionally left null: then each
        // ResourceManager.GetString uses CultureInfo.CurrentUICulture of the calling thread, which
        // is exactly the per-thread culture the removed assignments were after.
        public NotificationApi(INotificationManager notificationManager, IUserManager userManager,
            ISessionManager sessionManager, ILibraryManager libraryManager)
        {
            _logger = Plugin.Instance.Logger;
            _notificationManager = notificationManager;
            _userManager = userManager;
            _sessionManager = sessionManager;
            _libraryManager = libraryManager;
        }

        /// <summary>
        /// The one place a notification is handed to Emby. Event payloads that target a specific
        /// user or session pass it in; broadcasts leave those two null, which is what the
        /// NotificationManager expects for a server-wide event.
        /// </summary>
        private void SendNotification(string title, string eventId, string description, BaseItem item,
            User user = null, SessionInfo session = null)
        {
            var request = new NotificationRequest();
            request.Title = title;
            request.EventId = eventId;
            request.Item = item;
            request.User = user;
            request.Session = session;
            request.Description = description;

            _notificationManager.SendNotification(request);
        }

        /// <summary>
        /// Resolves the resource template and expands the platform-specific line breaks once,
        /// so the callers only deal with the format arguments.
        /// </summary>
        private static string LoadTemplate(string template)
        {
            return template.Replace("\\n", Environment.NewLine);
        }

        private Task SendMessageCommandAsync(SessionInfo session, MessageCommand message)
        {
            return _sessionManager.SendMessageCommand(session.Id, session.Id, message, CancellationToken.None);
        }

        private MessageCommand BuildMessage(string text)
        {
            var message = new MessageCommand();
            message.Header = Resources.PluginOptions_EditorTitle_Strm_Assistant;
            message.Text = text;
            message.TimeoutMs = 500;

            return message;
        }

        public void FavoritesUpdateSendNotification(BaseItem item)
        {
            var template = LoadTemplate(Resources.Notification_CatchupUpdate_EventDescription);

            foreach (var user in Plugin.LibraryApi.GetUsersByFavorites(item))
            {
                SendNotification(Resources.PluginOptions_EditorTitle_Strm_Assistant, "favorites.update",
                    string.Format(template, item.Path, user), item, user);
            }
        }

        /// <summary>
        /// Emby groups added/removed episodes by series but drops the episode details from the
        /// notification. Queue them for the same 40 second window and send an additional
        /// notification whose description starts with the season and episode information.
        /// </summary>
        public void SeriesItemChangedSendNotification(BaseItem item, bool added)
        {
            var options = Plugin.Instance?.GetPluginOptions().NotificationOptions;
            var experienceOptions = Plugin.Instance?.GetPluginOptions().ExperienceEnhanceOptions;

            if (options is null || experienceOptions?.EnhanceNotification != true) return;

            if (!(item is Episode episode)) return;

            var seriesId = episode.SeriesId;

            if (seriesId == 0) return;

            lock (_seriesNotificationLock)
            {
                var key = seriesId + (added ? "|added" : "|removed");

                if (!_pendingSeriesChanges.TryGetValue(key, out var pending))
                {
                    pending = new PendingSeriesChange { SeriesId = seriesId, Added = added };
                    _pendingSeriesChanges[key] = pending;
                }

                var seasonNumber = episode.ParentIndexNumber ?? 0;

                if (!pending.Seasons.TryGetValue(seasonNumber, out var episodes))
                {
                    episodes = new SortedSet<int>();
                    pending.Seasons[seasonNumber] = episodes;
                }

                if (episode.IndexNumber.HasValue) episodes.Add(episode.IndexNumber.Value);

                pending.SeriesName = episode.FindSeriesName() ?? pending.SeriesName;
                pending.Path = episode.Path ?? pending.Path;

                if (_seriesNotificationTimer is null)
                {
                    _seriesNotificationTimer =
                        new Timer(FlushSeriesNotifications, null, SeriesNotificationDelayMs, Timeout.Infinite);
                }
                else
                {
                    _seriesNotificationTimer.Change(SeriesNotificationDelayMs, Timeout.Infinite);
                }
            }
        }

        private void FlushSeriesNotifications(object state)
        {
            List<PendingSeriesChange> pendingChanges;

            lock (_seriesNotificationLock)
            {
                pendingChanges = _pendingSeriesChanges.Values.ToList();
                _pendingSeriesChanges.Clear();
            }

            foreach (var pending in pendingChanges)
            {
                try
                {
                    SendSeriesItemNotification(pending);
                }
                catch (Exception e)
                {
                    _logger?.ErrorException("SeriesNotification - Failed: " + pending.SeriesName, e);
                }
            }
        }

        private void SendSeriesItemNotification(PendingSeriesChange pending)
        {
            var seasons = pending.Seasons.OrderBy(kv => kv.Key).Select(kv =>
            {
                if (kv.Value.Count > 0)
                {
                    return string.Format(Resources.Notification_SeasonEpisode_Format, kv.Key,
                        string.Join(",", kv.Value));
                }

                return kv.Key > 0 ? string.Format(Resources.Notification_Season_Format, kv.Key) : string.Empty;
            }).Where(s => !string.IsNullOrEmpty(s)).ToList();

            var seasonInfo = seasons.Count > 0 ? string.Join(" / ", seasons) : pending.SeriesName;

            var template = LoadTemplate(pending.Added
                ? Resources.Notification_SeriesItemAdded_Description
                : Resources.Notification_SeriesItemRemoved_Description);
            var description = string.Format(template, seasonInfo, pending.SeriesName, pending.Path);

            var title = Resources.PluginOptions_EditorTitle_Strm_Assistant + " - " +
                        (pending.Added
                            ? Resources.Notification_SeriesItemAdded_EventName
                            : Resources.Notification_SeriesItemRemoved_EventName);
            var eventId = pending.Added ? "library.new" : "library.deleted";

            SendNotification(title, eventId, description, _libraryManager.GetItemById(pending.SeriesId));
        }

        /// <summary>
        /// Emby copies the typed user settings of the source user when a user is duplicated,
        /// including the configured notification targets. Clear them for the newly created user.
        /// </summary>
        public void ClearUserNotificationSettings(User user)
        {
            try
            {
                var userManager = _userManager;
                var options = userManager.GetTypedUserSetting(user.InternalId, NotificationSettingsKey);

                if (options is null) return;

                var notificationsProperty = options.GetType().GetProperty("Notifications");

                if (notificationsProperty?.CanWrite != true) return;

                if (!(notificationsProperty.GetValue(options) is Array notifications) ||
                    notifications.Length == 0)
                {
                    return;
                }

                var elementType = notificationsProperty.PropertyType.GetElementType();
                notificationsProperty.SetValue(options, Array.CreateInstance(elementType, 0));
                userManager.SetTypedUserSetting(user.InternalId, NotificationSettingsKey, options);

                _logger?.Info("UserNotification - Cleared notification settings: " + user.Name);
            }
            catch (Exception e)
            {
                _logger?.ErrorException("UserNotification - Failed to clear notification settings: " + user.Name, e);
            }
        }

        public void DeepDeleteSendNotification(BaseItem item, HashSet<string> mountPaths)
        {
            var mountPathList = string.Join(Environment.NewLine, mountPaths);
            var template = LoadTemplate(Resources.Notification_DeepDelete_EventDescription);
            var title = Resources.PluginOptions_EditorTitle_Strm_Assistant + " - " +
                        Resources.Notification_DeepDelete_EventName;

            // A deep delete removes a shared source file, so it is not a per-user event: the
            // original plugin notified every user.
            foreach (var user in LibraryApi.AllUsers.Keys.ToList())
            {
                var description = string.Format(template, item.Name, item.Path, mountPathList);
                SendNotification(title, "deep.delete", description, item, user);
            }
        }

        public void CollectionCreatedSendNotification(BoxSet collection)
        {
            SendCollectionNotification(collection,
                string.Format(LoadTemplate(Resources.Notification_CollectionCreated_Description),
                    collection.Name, collection.Path));
        }

        public void CollectionDeletedSendNotification(BoxSet collection)
        {
            SendCollectionNotification(collection,
                string.Format(LoadTemplate(Resources.Notification_CollectionDeleted_Description),
                    collection.Name, collection.Path));
        }

        public void CollectionUpdatedSendNotification(BoxSet collection)
        {
            SendCollectionNotification(collection,
                string.Format(LoadTemplate(Resources.Notification_CollectionUpdated_Description),
                    collection.Name, collection.Path));
        }

        public void CollectionItemUpdateSendNotification(BaseItem collection, BaseItem item, bool added)
        {
            // Pro splits item level collection changes into two event ids so a receiver can tell
            // an addition from a removal; the notification text itself is unchanged.
            var template = LoadTemplate(added
                ? Resources.Notification_CollectionItemAdded_Description
                : Resources.Notification_CollectionItemRemoved_Description);

            SendCollectionNotification(collection, string.Format(template, item.Name, collection.Name),
                added ? "collection.items.added" : "collection.items.removed");
        }

        private void SendCollectionNotification(BaseItem collection, string description,
            string eventId = "collection.update")
        {
            var title = Resources.PluginOptions_EditorTitle_Strm_Assistant + " - " +
                        Resources.Notification_CollectionUpdate_EventName;

            SendNotification(title, eventId, description, collection);
        }

        /// <summary>
        /// metadata.update with a field diff. The before-image comes from
        /// <see cref="RememberSnapshot"/> (captured on ItemAdded) and the first observation after
        /// startup has none, so <paramref name="changes"/> is empty for it and the notification
        /// reports "无可比较的字段变化" rather than inventing a diff.
        /// </summary>
        public void MetadataUpdateSendNotification(BaseItem item, List<string> changes)
        {
            var diff = changes is null || changes.Count == 0
                ? "（无可比较的字段变化）"
                : string.Join(Environment.NewLine, changes);

            var description = string.Format(LoadTemplate(Resources.Notification_MetadataUpdate_Description),
                                  Describe(item), item.Path) +
                              Environment.NewLine + diff;

            var title = Resources.PluginOptions_EditorTitle_Strm_Assistant + " - " +
                        Resources.Notification_MetadataUpdate_EventName;

            SendNotification(title, "metadata.update", description, item);

            // Refresh the before-image so a burst of edits reports each step, not the delta
            // against a stale snapshot.
            RememberSnapshot(item);
        }

        /// <summary>Captures a before-image of an item's metadata for the field diff.</summary>
        public void RememberSnapshot(BaseItem item)
        {
            if (item is null) return;

            _snapshots[item.InternalId] = MetadataSnapshot.FromItem(item);
            TrimSnapshots();
        }

        /// <summary>Reads (without replacing) the stored before-image of an item.</summary>
        public MetadataSnapshot TakeSnapshot(long internalId)
        {
            return _snapshots.TryGetValue(internalId, out var snapshot) ? snapshot : null;
        }

        public void ForgetSnapshot(long internalId)
        {
            _snapshots.TryRemove(internalId, out _);
        }

        private void TrimSnapshots()
        {
            if (_snapshots.Count <= SnapshotCapacity) return;

            // A clear is acceptable here: the only cost is one missed diff per item.
            _snapshots.Clear();
        }

        /// <summary>
        /// Season/episode context for a notification description, so a series-level notification
        /// no longer hides which episode changed (mirrors the rewrite project's Describe).
        /// </summary>
        public static string Describe(BaseItem item)
        {
            if (item is null) return string.Empty;

            if (item is Episode episode)
            {
                var series = episode.SeriesName ?? episode.Series?.Name ?? string.Empty;
                var season = episode.ParentIndexNumber;
                var number = episode.IndexNumber;
                var code = season.HasValue && number.HasValue && season.Value > 0
                    ? string.Format(CultureInfo.InvariantCulture, "S{0:00}E{1:00}", season.Value,
                        number.Value)
                    : string.Empty;

                return (series + " " + code + " " + episode.Name).Trim();
            }

            if (item is Season seasonItem)
            {
                var series = seasonItem.SeriesName ?? seasonItem.Series?.Name ?? string.Empty;

                return (series + " 第" + (seasonItem.IndexNumber ?? 0) + "季").Trim();
            }

            return item.Name ?? string.Empty;
        }

        public void ImageUpdateSendNotification(BaseItem item)
        {
            var description = string.Format(LoadTemplate(Resources.Notification_ImageUpdate_Description),
                item.Name, item.Path);
            var title = Resources.PluginOptions_EditorTitle_Strm_Assistant + " - " +
                        Resources.Notification_ImageUpdate_EventName;

            SendNotification(title, "image.update", description, item);
        }

        public async Task IntroUpdateSendNotification(Episode episode, SessionInfo session, string introStartTime,
            string introEndTime)
        {
            var seriesName = episode.FindSeriesName();
            var seasonName = episode.FindSeasonName();

            if (CanDisplayMessage(session))
            {
                var text = string.Format(Resources.Notification_IntroUpdate_Message, seriesName, seasonName);
                await SendMessageCommandAsync(session, BuildMessage(text));
            }

            var description = string.Format(LoadTemplate(Resources.Notification_IntroUpdate_Description),
                seriesName, seasonName, introStartTime, introEndTime, session.UserName);

            SendNotification(Resources.PluginOptions_EditorTitle_Strm_Assistant, "introskip.update", description,
                episode, _userManager.GetUserById(session.UserInternalId), session);
        }

        public async Task CreditsUpdateSendNotification(Episode episode, SessionInfo session, string creditsDuration)
        {
            var seriesName = episode.FindSeriesName();
            var seasonName = episode.FindSeasonName();

            if (CanDisplayMessage(session))
            {
                var text = string.Format(Resources.Notification_CreditsUpdate_Message, seriesName, seasonName);
                await SendMessageCommandAsync(session, BuildMessage(text));
            }

            var description = string.Format(LoadTemplate(Resources.Notification_CreditsUpdate_Description),
                seriesName, seasonName, creditsDuration, session.UserName);

            SendNotification(Resources.PluginOptions_EditorTitle_Strm_Assistant, "introskip.update", description,
                episode, _userManager.GetUserById(session.UserInternalId), session);
        }

        public async Task SendMessageToAdmins(string text, long? timeout)
        {
            var message = BuildMessage(text);
            message.TimeoutMs = timeout;

            var adminIds = new HashSet<long>();
            foreach (var account in LibraryApi.AllUsers)
            {
                if (account.Value) adminIds.Add(account.Key.InternalId);
            }

            var recipients = new List<SessionInfo>();
            foreach (var session in _sessionManager.Sessions)
            {
                if (!CanDisplayMessage(session)) continue;

                foreach (var adminId in adminIds)
                {
                    if (!session.ContainsUser(adminId)) continue;
                    recipients.Add(session);
                    break;
                }
            }

            foreach (var session in recipients)
            {
                await SendMessageCommandAsync(session, message);
            }
        }

        private bool CanDisplayMessage(SessionInfo session)
        {
            return session.SupportedCommands.Contains("DisplayMessage");
        }
    }
}
