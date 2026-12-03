using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using StrmAssistant.Web.Api;
using System;

namespace StrmAssistant.Web.Service
{
    public class ItemService : BaseApiService
    {
        private readonly ILibraryManager _libraryManager;

        public ItemService(ILibraryManager libraryManager)
        {
            _libraryManager = libraryManager;
        }

        public void Post(LockItem request)
        {
            var itemById = ItemIdResolver.TryGet(_libraryManager, request?.ItemId, "LockItem");

            if (itemById is null) return;

            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                PresentationUniqueKey = itemById.PresentationUniqueKey
            });

            foreach (var item in items)
            {
                if (item.IsLocked != request.LockData)
                {
                    item.IsLocked = request.LockData;
                    item.UpdateToRepository(ItemUpdateType.MetadataEdit);
                }

                if (item is Folder folder)
                {
                    foreach (var child in folder.GetItemList(new InternalItemsQuery { Recursive = true }))
                    {
                        if (child.IsLocked != request.LockData)
                        {
                            child.IsLocked = request.LockData;
                            child.UpdateToRepository(ItemUpdateType.MetadataEdit);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Unlocks the whole-item lock and every individual field lock, for the item and every
        /// child under it. All versions sharing the presentation key are covered, so the
        /// separate version rows an item can have stay consistent.
        /// </summary>
        public void Post(UnlockAllFields request)
        {
            var itemById = ItemIdResolver.TryGet(_libraryManager, request?.Id, "UnlockAllFields");

            if (itemById is null) return;

            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                PresentationUniqueKey = itemById.PresentationUniqueKey
            });

            foreach (var item in items)
            {
                Unlock(item);

                if (item is Folder folder)
                {
                    foreach (var child in folder.GetItemList(new InternalItemsQuery { Recursive = true }))
                    {
                        Unlock(child);
                    }
                }
            }
        }

        private static void Unlock(BaseItem item)
        {
            if (item is null) return;

            var changed = false;

            if (item.IsLocked)
            {
                item.IsLocked = false;
                changed = true;
            }

            if (item.LockedFields != null && item.LockedFields.Length > 0)
            {
                item.LockedFields = Array.Empty<MetadataFields>();
                changed = true;
            }

            if (changed)
            {
                item.UpdateToRepository(ItemUpdateType.MetadataEdit);
            }
        }
    }
}
