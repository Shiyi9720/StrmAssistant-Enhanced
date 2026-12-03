using System.Collections.Generic;

using Emby.Notifications;
using MediaBrowser.Controller;
using StrmAssistant.Properties;

namespace StrmAssistant.Notification
{
    /// <summary>
    /// Declares the notification types this plugin fires, so Emby can list them on the
    /// notification settings page. There is one category, "strm.assistant", shared by every type.
    /// </summary>
    public class CustomNotifications : INotificationTypeFactory
    {
        private const string CategoryId = "strm.assistant";

        public CustomNotifications(IServerApplicationHost appHost)
        {
            // Kept for the plugin's DI contract; the type list itself is static.
            ServerApplicationHost = appHost;
        }

        private IServerApplicationHost ServerApplicationHost { get; set; }

        public List<NotificationTypeInfo> GetNotificationTypes(string language)
        {
            var category = Resources.PluginOptions_EditorTitle_Strm_Assistant;

            // Event id -> display name resource. The order is the order shown in the UI.
            var catalogue = new[]
            {
                (Id: "favorites.update", Name: Resources.Notification_CatchupUpdate_EventName),
                (Id: "introskip.update", Name: Resources.Notification_IntroSkipUpdate_EventName),
                (Id: "collection.update", Name: Resources.Notification_CollectionUpdate_EventName),
                (Id: "collection.items.added", Name: Resources.Notification_CollectionItemsAdded_EventName),
                (Id: "collection.items.removed", Name: Resources.Notification_CollectionItemsRemoved_EventName),
                (Id: "metadata.update", Name: Resources.Notification_MetadataUpdate_EventName),
                (Id: "image.update", Name: Resources.Notification_ImageUpdate_EventName),
                (Id: "deep.delete", Name: Resources.Notification_DeepDelete_EventName)
            };

            var types = new List<NotificationTypeInfo>(catalogue.Length);

            foreach (var entry in catalogue)
            {
                types.Add(Describe(entry.Id, entry.Name, category));
            }

            return types;
        }

        private static NotificationTypeInfo Describe(string id, string name, string categoryName)
        {
            return new NotificationTypeInfo
            {
                Id = id,
                Name = name,
                CategoryId = CategoryId,
                CategoryName = categoryName
            };
        }
    }
}