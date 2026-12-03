using Emby.Media.Common.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using StrmAssistant.Mod;
using StrmAssistant.Options;
using StrmAssistant.Properties;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static StrmAssistant.Common.LanguageUtility;
using static StrmAssistant.Options.GeneralOptions;
using static StrmAssistant.Options.MediaInfoExtractOptions;
using static StrmAssistant.Options.MetadataEnhanceOptions;
using static StrmAssistant.Options.Utility;

namespace StrmAssistant.Common
{
    public class LibraryApi
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IProviderManager _providerManager;
        private readonly IFileSystem _fileSystem;
        private readonly IMediaMountManager _mediaMountManager;
        private readonly IUserManager _userManager;

        public static ExtraType[] IncludeExtraTypes =
        {
            ExtraType.AdditionalPart, ExtraType.BehindTheScenes, ExtraType.Clip, ExtraType.DeletedScene,
            ExtraType.Interview, ExtraType.Sample, ExtraType.Scene, ExtraType.ThemeSong, ExtraType.ThemeVideo,
            ExtraType.Trailer
        };

        private sealed class MediaExclusionSnapshot
        {
            public string Key;
            public HashSet<MediaContainers> Containers;
            public HashSet<string> Extensions;
        }

        private static readonly object MediaExclusionCacheSync = new object();
        private static volatile MediaExclusionSnapshot _mediaExclusionSnapshot;

        private static MediaExclusionSnapshot GetMediaExclusionSnapshot()
        {
            var key = Plugin.Instance.GetPluginOptions()
                          .MediaInfoExtractOptions.ImageCaptureExcludeMediaContainers ?? string.Empty;

            var snapshot = _mediaExclusionSnapshot;

            if (snapshot != null && string.Equals(snapshot.Key, key, StringComparison.Ordinal))
            {
                return snapshot;
            }

            lock (MediaExclusionCacheSync)
            {
                snapshot = _mediaExclusionSnapshot;

                if (snapshot != null && string.Equals(snapshot.Key, key, StringComparison.Ordinal))
                {
                    return snapshot;
                }

                var containers = new HashSet<MediaContainers>
                {
                    MediaContainers.Iso
                };

                foreach (var token in key.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (Enum.TryParse<MediaContainers>(token.Trim(), true, out var container))
                    {
                        containers.Add(container);
                    }
                }

                var extensions = new HashSet<string>(StringComparer.Ordinal);

                foreach (var container in containers)
                {
                    foreach (var alias in container.GetAliases() ?? Array.Empty<string>())
                    {
                        if (!string.IsNullOrWhiteSpace(alias)) extensions.Add(alias);
                    }
                }

                snapshot = new MediaExclusionSnapshot
                {
                    Key = key,
                    Containers = containers,
                    Extensions = extensions
                };

                _mediaExclusionSnapshot = snapshot;

                return snapshot;
            }
        }

        /// <summary>
        /// Parsed once per distinct option value instead of for every item. A changed option
        /// value is picked up automatically; the explicit reset keeps the old snapshot from
        /// lingering after a save.
        /// </summary>
        public static HashSet<MediaContainers> ExcludeMediaContainers =>
            GetMediaExclusionSnapshot().Containers;

        public static HashSet<string> ExcludeMediaExtensions =>
            GetMediaExclusionSnapshot().Extensions;

        public static void InvalidateMediaExclusionCache()
        {
            // Reset under the same lock that guards publication so an invalidation cannot race a
            // concurrent GetMediaExclusionSnapshot publish.
            lock (MediaExclusionCacheSync)
            {
                _mediaExclusionSnapshot = null;
            }
        }

        /// <summary>
        /// Collection types that are never part of the media info scope: books, photos, games,
        /// live TV, playlists and box sets.
        /// </summary>
        public static readonly HashSet<string> ExcludedCollectionTypes = BuildExcludedCollectionTypes();

        private static HashSet<string> BuildExcludedCollectionTypes()
        {
            var excluded = new HashSet<string>(StringComparer.Ordinal);

            foreach (var collectionType in new[]
                     {
                         CollectionType.Books, CollectionType.Photos, CollectionType.Games,
                         CollectionType.LiveTv, CollectionType.Playlists, CollectionType.BoxSets
                     })
            {
                excluded.Add(collectionType.ToString());
            }

            return excluded;
        }

        // Replaced wholesale on refresh and read concurrently by queue threads; volatile so a
        // reader sees the latest scope (an older reference is still a valid immutable snapshot).
        public static volatile List<string> LibraryPathsInScope;

        // Written whenever the user list is refreshed and enumerated concurrently by the queue
        // threads (favorites, notifications, options UI), so it must be safe to read while a
        // refresh is running.
        public static ConcurrentDictionary<User, bool> AllUsers = BuildAllUsers();

        public static string[] AdminOrderedViews = Array.Empty<string>();

        private static ConcurrentDictionary<User, bool> BuildAllUsers()
        {
            return new ConcurrentDictionary<User, bool>();
        }

        private const int DefaultImageCaptureTimeoutMs = 120000;
        private const double FallbackImageCapturePositionSeconds = 120;
        private static readonly TimeSpan ImageCaptureFailureBackoff = TimeSpan.FromHours(24);
        private static readonly ConcurrentDictionary<long, DateTime> ImageCaptureFailures =
            new ConcurrentDictionary<long, DateTime>();

        public LibraryApi(ILibraryManager libraryManager, IProviderManager providerManager, IFileSystem fileSystem,
            IMediaMountManager mediaMountManager, IUserManager userManager)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _providerManager = providerManager;
            _fileSystem = fileSystem;
            _mediaMountManager = mediaMountManager;
            _userManager = userManager;

            UpdateLibraryPathsInScope();
            FetchUsers();
        }

        public void UpdateLibraryPathsInScope()
        {
            LibraryPathsInScope = LibraryScopeResolver.ResolveScopePaths(_libraryManager,
                Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.LibraryScope,
                f => !ExcludedCollectionTypes.Contains(f.CollectionType));
        }

        public bool IsLibraryInScope(BaseItem item)
        {
            return LibraryScopeResolver.IsPathInScope(item.Path, LibraryPathsInScope);
        }

        public void FetchUsers()
        {
            var userQuery = new UserQuery
            {
                IsDisabled = false,
            };
            var allUsers = _userManager.GetUserList(userQuery);

            foreach (var user in allUsers)
            {
                // The user may have been deleted between GetUserList and GetUserById; skip it
                // rather than throwing an NRE into Emby's event dispatch.
                var current = _userManager.GetUserById(user.InternalId);
                if (current != null)
                {
                    AllUsers[user] = current.Policy.IsAdministrator;
                }
            }

            // Users that were deleted (or disabled) used to stay in the dictionary forever, and the
            // queue threads kept iterating them. Drop everything that is not part of this refresh.
            var currentUsers = new HashSet<User>(allUsers);

            foreach (var user in AllUsers.Keys)
            {
                if (!currentUsers.Contains(user))
                {
                    AllUsers.TryRemove(user, out _);
                }
            }

            FetchAdminOrderedViews();
        }

        public void FetchAdminOrderedViews()
        {
            var firstAdmin = FindFirstAdmin();

            if (firstAdmin == null)
            {
                return;
            }

            var orderedViews = firstAdmin.Configuration?.OrderedViews;

            if (orderedViews != null)
            {
                AdminOrderedViews = orderedViews;
            }
        }

        /// <summary>The oldest administrator, or null when the library has none.</summary>
        private User FindFirstAdmin()
        {
            var admins = new List<User>();

            foreach (var entry in AllUsers)
            {
                if (entry.Value)
                {
                    admins.Add(entry.Key);
                }
            }

            admins.Sort((left, right) => left.DateCreated.CompareTo(right.DateCreated));

            return admins.Count > 0 ? admins[0] : null;
        }

        public bool HasMediaInfo(BaseItem item)
        {
            var hasDuration = item.RunTimeTicks.HasValue;
            var hasSize = item.Size != 0;

            if (!hasDuration || !hasSize)
            {
                return false;
            }

            foreach (var stream in item.GetMediaStreams())
            {
                if (stream.Type == MediaStreamType.Video || stream.Type == MediaStreamType.Audio)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Renders the configured library scope for the log: the library names of the selected
        /// libraries, prefixed with the favourites entry when favourites are part of the scope.
        /// An empty selection is reported as "NONE", no selection at all as "ALL".
        /// </summary>
        private static string DescribeLibraryScope(string[] libraryIds, List<VirtualFolderInfo> libraries)
        {
            if (!libraryIds.Any())
            {
                return "ALL";
            }

            IEnumerable<string> names = libraries.Select(l => l.Name);

            if (LibraryScopeResolver.IncludesFavorites(libraryIds))
            {
                names = new[] { Resources.Favorites }.Concat(names);
            }

            return string.Join(", ", names.DefaultIfEmpty("NONE"));
        }

        public bool ImageCaptureEnabled(BaseItem item, LibraryOptions libraryOptions)
        {
            if (item == null || libraryOptions == null) return false;

            var typeName = ResolveTypeOptionName(item);
            if (typeName == null) return false;

            return OffersImageCapture(libraryOptions.GetTypeOptions(typeName));
        }

        /// <summary>
        /// DisplayParent may be null for an item that still reports an ExtraType, hence the
        /// nullable result.
        /// </summary>
        private static string ResolveTypeOptionName(BaseItem item)
        {
            if (item.ExtraType != null) return item.DisplayParent?.GetType().Name;

            return item.GetType().Name;
        }

        private static bool OffersImageCapture(TypeOptions typeOptions)
        {
            var fetchers = typeOptions?.ImageFetchers;

            if (fetchers == null) return false;

            return fetchers.Contains("Image Capture") || fetchers.Contains("Embedded Images");
        }

        private List<VirtualFolderInfo> GetLibrariesWithImageCapture(List<VirtualFolderInfo> libraries)
        {
            var librariesWithImageCapture = new List<VirtualFolderInfo>();

            foreach (var library in libraries)
            {
                if (LibraryCapturesImages(library)) librariesWithImageCapture.Add(library);
            }

            return librariesWithImageCapture;
        }

        private static bool LibraryCapturesImages(VirtualFolderInfo library)
        {
            var collectionType = library.CollectionType;

            foreach (var typeOption in library.LibraryOptions.TypeOptions)
            {
                var fetchers = typeOption.ImageFetchers;

                if (fetchers.Contains("Image Capture") && CapturesByType(collectionType, typeOption.Type))
                {
                    return true;
                }

                if (fetchers.Contains("Embedded Images") && CapturesEmbeddedByType(collectionType, typeOption.Type))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool CapturesByType(string collectionType, string itemType)
        {
            if (collectionType == CollectionType.TvShows.ToString()) return itemType == nameof(Episode);
            if (collectionType == CollectionType.Movies.ToString()) return itemType == nameof(Movie);
            if (collectionType == CollectionType.HomeVideos.ToString()) return itemType == nameof(Video);

            if (collectionType == CollectionType.Music.ToString() ||
                collectionType == CollectionType.MusicVideos.ToString())
            {
                return itemType == nameof(MusicVideo);
            }

            if (collectionType is null) return itemType == nameof(Episode) || itemType == nameof(Movie);

            return false;
        }

        private static bool CapturesEmbeddedByType(string collectionType, string itemType)
        {
            if (collectionType == CollectionType.Music.ToString() ||
                collectionType == CollectionType.AudioBooks.ToString())
            {
                return itemType == nameof(Audio);
            }

            return false;
        }

        public List<BaseItem> FetchExtractQueueItems(List<BaseItem> items)
        {
            var libraryIds = LibraryScopeResolver.ParseScopeIds(
                Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.LibraryScope);

            // Media info also takes favorites for an empty scope, unlike the intro skip queues.
            var includeFavorites = !libraryIds.Any() || LibraryScopeResolver.IncludesFavorites(libraryIds);
            var includeExtra = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.IncludeExtra;
            var enableImageCapture = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableImageCapture;

            var resultItems = new List<BaseItem>();

            if (IsCatchupTaskSelected(CatchupTask.MediaInfo))
            {
                if (includeFavorites) resultItems = ExpandFavorites(items, true, true, enableImageCapture);

                var incomingItems = items.Where(item => item is Video || item is Audio).ToList();

                if (!libraryIds.Any())
                {
                    resultItems.AddRange(incomingItems);
                }

                if (LibraryScopeResolver.SelectsLibraries(libraryIds) && LibraryPathsInScope.Any())
                {
                    resultItems.AddRange(LibraryScopeResolver.FilterInScope(incomingItems,
                        i => i.ContainingFolderPath, LibraryPathsInScope));
                }
            }

            if (IsCatchupTaskSelected(CatchupTask.IntroSkip))
            {
                resultItems.AddRange(Plugin.ChapterApi.SeasonHasIntroCredits(items.OfType<Episode>().ToList()));
            }

            var withoutExtras = resultItems.Where(i => i.ExtraType is null);

            var blacklist = MediaInfoBlacklist.FromOptions();

            var candidates = new List<BaseItem>();

            foreach (var item in DedupeById(withoutExtras))
            {
                if (!blacklist.IsExcluded(item)) candidates.Add(item);
            }

            var withExtras = candidates;

            if (includeExtra)
            {
                withExtras = candidates
                    .Concat(candidates.SelectMany(f => f.GetExtras(IncludeExtraTypes)))
                    .ToList();
            }

            return OrderByDescending(FilterUnprocessed(withExtras));
        }

        private const int ItemBatchSize = 500;

        /// <summary>
        /// Returns only the ids for a query, so a full-library scan never materialises every
        /// item at once. Callers then fetch the ids they still need in bounded batches.
        /// </summary>
        private long[] GetItemIds(InternalItemsQuery query)
        {
            try
            {
                return _libraryManager.GetInternalItemIds(query) ?? Array.Empty<long>();
            }
            catch (Exception e)
            {
                _logger?.Debug("Item id query failed: " + e.Message);
                return Array.Empty<long>();
            }
        }

        private IEnumerable<BaseItem[]> GetItemBatches(IReadOnlyList<long> ids)
        {
            for (var offset = 0; offset < ids.Count; offset += ItemBatchSize)
            {
                var count = Math.Min(ItemBatchSize, ids.Count - offset);
                var batchIds = new long[count];

                for (var i = 0; i < count; i++)
                {
                    batchIds[i] = ids[offset + i];
                }

                var items = _libraryManager.GetItemList(new InternalItemsQuery { ItemIds = batchIds });

                yield return items ?? Array.Empty<BaseItem>();
            }
        }

        private List<VirtualFolderInfo> GetVirtualFoldersInScope(string[] libraryIds)
        {
            var virtualFolders = _libraryManager.GetVirtualFolders();
            var inScope = new List<VirtualFolderInfo>();

            foreach (var folder in virtualFolders)
            {
                if (!libraryIds.Any() || libraryIds.Contains(folder.Id)) inScope.Add(folder);
            }

            return inScope;
        }

        /// <summary>Every favourite of every known user, de-duplicated by internal id.</summary>
        private List<BaseItem> GetAllFavoriteItems()
        {
            var favorites = new List<BaseItem>();

            foreach (var user in AllUsers.Keys)
            {
                var userFavorites = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    User = user,
                    IsFavorite = true
                });

                favorites.AddRange(userFavorites);
            }

            return DedupeById(favorites);
        }

        /// <summary>
        /// Keeps the first occurrence of each internal id. This replaces a GroupBy/First pair
        /// that appeared at every merge point in this class.
        /// </summary>
        private static List<BaseItem> DedupeById(IEnumerable<BaseItem> items)
        {
            var seen = new HashSet<long>();
            var deduped = new List<BaseItem>();

            foreach (var item in items)
            {
                if (seen.Add(item.InternalId)) deduped.Add(item);
            }

            return deduped;
        }

        /// <summary>
        /// Materialises the items of the given ids in bounded batches and keeps the ones the
        /// predicate selects. Shared by the episode and movie refresh task item builders.
        /// </summary>
        private List<T> CollectNeeded<T>(long[] ids, Func<T, bool> needed) where T : BaseItem
        {
            var collected = new List<T>();

            foreach (var batch in GetItemBatches(ids))
            {
                foreach (var candidate in batch.OfType<T>())
                {
                    if (needed(candidate)) collected.Add(candidate);
                }
            }

            return collected;
        }

        /// <summary>Favourites expanded with all versions plus, when asked for, their extras.</summary>
        private BaseItem[] LoadFavoritesWithExtras(bool? preExtract, bool enableImageCapture)
        {
            var favorites = GetAllFavoriteItems();
            var expanded = ExpandFavorites(favorites, false, preExtract, enableImageCapture);
            var includeExtra = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.IncludeExtra;

            if (!includeExtra) return expanded.ToArray();

            var withExtras = expanded.Concat(expanded.SelectMany(f => f.GetExtras(IncludeExtraTypes)));

            return withExtras.ToArray();
        }

        public List<BaseItem> FetchPreExtractTaskItems()
        {
            var libraryIds = LibraryScopeResolver.ParseScopeIds(
                Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.LibraryScope);
            var libraries = GetVirtualFoldersInScope(libraryIds);
            var librariesWithImageCapture = GetLibrariesWithImageCapture(libraries);

            _logger?.Info("MediaInfoExtract - LibraryScope: " + DescribeLibraryScope(libraryIds, libraries));

            var includeExtra = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.IncludeExtra;
            _logger?.Info("Include Extra: " + includeExtra);
            var enableImageCapture = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableImageCapture;

            var favoritesWithExtra = Array.Empty<BaseItem>();
            if (LibraryScopeResolver.IncludesFavorites(libraryIds))
            {
                favoritesWithExtra = LoadFavoritesWithExtras(true, enableImageCapture);
            }

            var items = new List<BaseItem>();
            var extras = new List<BaseItem>();
            var musicItems = new List<BaseItem>();
            var includeMusic = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableMusicMediaInfo &&
                               Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.PersistMediaInfoMode !=
                               PersistMediaInfoOption.None.ToString();

            if (!LibraryScopeResolver.IsFavoritesOnly(libraryIds))
            {
                var pathScopes = LibraryScopeResolver.SelectsLibraries(libraryIds) && libraries.Any()
                    ? LibraryScopeResolver.ToScopePaths(libraries).ToArray()
                    : null;

                var imageScopes = enableImageCapture && librariesWithImageCapture.Any()
                    ? LibraryScopeResolver.ToScopePaths(librariesWithImageCapture).ToArray()
                    : null;

                var mediaInfoQuery = NewMediaInfoQuery();

                if (pathScopes != null)
                {
                    mediaInfoQuery.PathStartsWithAny = pathScopes;
                }

                var imageCaptureQuery = new InternalItemsQuery
                {
                    HasPath = true,
                    MediaTypes = new[] { MediaType.Video, MediaType.Audio }
                };

                if (imageScopes != null) imageCaptureQuery.PathStartsWithAny = imageScopes;

                // The id queries are cheap; the expensive item materialisation below happens
                // once for the union instead of once per query.
                var mediaInfoIds = GetItemIds(mediaInfoQuery);
                var imageCaptureIds = imageScopes != null ? GetItemIds(imageCaptureQuery) : Array.Empty<long>();

                var extrasMediaInfoIds = Array.Empty<long>();
                var extrasImageCaptureIds = Array.Empty<long>();

                if (includeExtra)
                {
                    var extrasMediaInfoQuery = new InternalItemsQuery
                    {
                        HasPath = true,
                        HasAudioStream = false,
                        MediaTypes = new[] { MediaType.Video, MediaType.Audio },
                        ExtraTypes = IncludeExtraTypes
                    };

                    if (pathScopes != null) extrasMediaInfoQuery.PathStartsWithAny = pathScopes;

                    extrasMediaInfoIds = GetItemIds(extrasMediaInfoQuery);

                    if (imageScopes != null)
                    {
                        var extrasImageCaptureQuery = new InternalItemsQuery
                        {
                            HasPath = true,
                            MediaTypes = new[] { MediaType.Video, MediaType.Audio },
                            ExtraTypes = IncludeExtraTypes,
                            PathStartsWithAny = imageScopes
                        };

                        extrasImageCaptureIds = GetItemIds(extrasImageCaptureQuery);
                    }
                }

                // Music items always carry an audio stream, so the video "missing media info"
                // filter can never select them. Non-forced runs use the sidecar as the
                // missing/present signal instead (the same rule as the new implementation).
                var musicIds = Array.Empty<long>();
                if (includeMusic)
                {
                    var musicQuery = new InternalItemsQuery
                    {
                        Recursive = true,
                        IsFolder = false,
                        IsVirtualItem = false,
                        HasPath = true,
                        MediaTypes = new[] { MediaType.Audio }
                    };

                    if (pathScopes != null) musicQuery.PathStartsWithAny = pathScopes;
                    musicIds = GetItemIds(musicQuery);
                }

                var mediaInfoSet = new HashSet<long>(mediaInfoIds);
                var imageCaptureSet = new HashSet<long>(imageCaptureIds);
                var extrasSet = new HashSet<long>(extrasMediaInfoIds);
                var musicSet = new HashSet<long>(musicIds);
                extrasSet.UnionWith(extrasImageCaptureIds);

                var allIds = new HashSet<long>(mediaInfoSet);
                allIds.UnionWith(imageCaptureSet);
                allIds.UnionWith(extrasSet);
                allIds.UnionWith(musicSet);
                var orderedIds = allIds.ToList();

                foreach (var batch in GetItemBatches(orderedIds))
                {
                    foreach (var item in batch)
                    {
                        var id = item.InternalId;

                        // Extras from the image-capture query were not filtered by image in the
                        // original code; only the main item path applied that filter.
                        if (extrasSet.Contains(id)) extras.Add(item);
                        if (musicSet.Contains(id)) musicItems.Add(item);

                        if (mediaInfoSet.Contains(id))
                        {
                            items.Add(item);
                        }
                        else if (imageCaptureSet.Contains(id) && !item.HasImage(ImageType.Primary))
                        {
                            items.Add(item);
                        }
                    }
                }
            }

            var combined = DedupeById(favoritesWithExtra.Concat(items).Concat(extras));
            var blacklist = MediaInfoBlacklist.FromOptions();
            var allowed = combined.Where(i => !blacklist.IsExcluded(i)).ToList();

            if (allowed.Count != combined.Count)
            {
                _logger.Info($"MediaInfoBlacklist - Number of items excluded: {combined.Count - allowed.Count}");
            }

            var filtered = FilterUnprocessed(allowed);

            if (includeMusic)
            {
                // A music item that already has its sidecar is done; one that does not is
                // selected even though Emby's own probe already produced an audio stream.
                var missingMusic = DedupeById(musicItems)
                    .Where(i => !blacklist.IsExcluded(i) && !HasMediaInfoSidecar(i))
                    .ToList();

                _logger?.Info("MediaInfoExtract - Music items missing sidecar: " + missingMusic.Count);

                filtered = DedupeById(filtered.Concat(missingMusic));
            }

            var results = OrderByDescending(filtered);

            return results;
        }

        private bool HasMediaInfoSidecar(BaseItem item)
        {
            try
            {
                if (item is null || string.IsNullOrEmpty(item.Path)) return false;

                var mediaInfoJsonPath = MediaInfoApi.GetMediaInfoJsonPath(item);
                return !string.IsNullOrEmpty(mediaInfoJsonPath) && _fileSystem.FileExists(mediaInfoJsonPath);
            }
            catch (Exception e)
            {
                _logger?.Debug("MediaInfoPersist - Sidecar check failed: " + item?.Name + " - " + e.Message);
                return false;
            }
        }

        public List<BaseItem> FetchPostExtractTaskItems(bool includeAudio)
        {
            var libraryIds = LibraryScopeResolver.ParseScopeIds(Plugin.Instance.GetPluginOptions()
                .MediaInfoExtractOptions.LibraryScope);
            var libraries = GetVirtualFoldersInScope(libraryIds);

            _logger?.Info("MediaInfoExtract - LibraryScope: " + DescribeLibraryScope(libraryIds, libraries));

            var includeExtra = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.IncludeExtra;
            _logger?.Info("Include Extra: " + includeExtra);

            var favoritesWithExtra = new List<BaseItem>();
            if (LibraryScopeResolver.IncludesFavorites(libraryIds))
            {
                favoritesWithExtra = LoadFavoritesWithExtras(false, false).Where(HasMediaInfo).ToList();
            }

            var itemsWithExtras = LibraryScopeResolver.IsFavoritesOnly(libraryIds)
                ? new List<BaseItem>()
                : LoadItemsWithExtras(includeAudio, includeExtra, libraryIds, libraries);

            var combined = DedupeById(favoritesWithExtra.Concat(itemsWithExtras));
            var blacklist = MediaInfoBlacklist.FromOptions();
            var allowed = combined.Where(i => !blacklist.IsExcluded(i)).ToList();

            if (allowed.Count != combined.Count)
            {
                _logger.Info($"MediaInfoBlacklist - Number of items excluded: {combined.Count - allowed.Count}");
            }

            var results = OrderByDescending(allowed);

            return results;
        }

        /// <summary>
        /// Loads the media items (plus, when asked for, their extras) of the selected libraries
        /// in bounded batches. Only the post-extract queue uses this path.
        /// </summary>
        private List<BaseItem> LoadItemsWithExtras(bool includeAudio, bool includeExtra, string[] libraryIds,
            List<VirtualFolderInfo> libraries)
        {
            var mediaTypes = NewMediaTypes(includeAudio);

            var pathScopes = LibraryScopeResolver.SelectsLibraries(libraryIds) && libraries.Any()
                ? LibraryScopeResolver.ToScopePaths(libraries).ToArray()
                : null;

            var itemsQuery = new InternalItemsQuery
            {
                HasPath = true,
                HasAudioStream = true,
                MediaTypes = mediaTypes
            };

            if (pathScopes != null) itemsQuery.PathStartsWithAny = pathScopes;

            var itemIds = GetItemIds(itemsQuery);
            var extrasIds = Array.Empty<long>();

            if (includeExtra)
            {
                var extrasQuery = new InternalItemsQuery
                {
                    HasPath = true,
                    HasAudioStream = true,
                    MediaTypes = mediaTypes,
                    ExtraTypes = IncludeExtraTypes
                };

                if (pathScopes != null) extrasQuery.PathStartsWithAny = pathScopes;

                extrasIds = GetItemIds(extrasQuery);
            }

            var itemIdSet = new HashSet<long>(itemIds);
            var extrasIdSet = new HashSet<long>(extrasIds);

            var allIds = new HashSet<long>(itemIdSet);
            allIds.UnionWith(extrasIdSet);

            var loaded = new List<BaseItem>();

            foreach (var batch in GetItemBatches(allIds.ToList()))
            {
                foreach (var item in batch)
                {
                    var id = item.InternalId;

                    // Extras came first in the original concat, so they win the de-duplication
                    // when an id appears in both sets.
                    if (extrasIdSet.Contains(id) || itemIdSet.Contains(id))
                    {
                        loaded.Add(item);
                    }
                }
            }

            return loaded;
        }

        private static string[] NewMediaTypes(bool includeAudio)
        {
            if (includeAudio) return new[] { MediaType.Video, MediaType.Audio };

            return new[] { MediaType.Video };
        }

        /// <summary>A query for the items that share the presentation key of the given item.</summary>
        private static InternalItemsQuery NewMultiVersionQuery(BaseItem item)
        {
            return new InternalItemsQuery
            {
                PresentationUniqueKey = item.PresentationUniqueKey
            };
        }

        /// <summary>A query for the media items of the given path scopes.</summary>
        private static InternalItemsQuery NewMediaInfoQuery()
        {
            return new InternalItemsQuery
            {
                HasPath = true,
                HasAudioStream = false,
                MediaTypes = new[] { MediaType.Video, MediaType.Audio }
            };
        }

        private static List<BaseItem> OrderByDescending(List<BaseItem> items)
        {
            var ordered = items.OrderBy(IsRegularItem);

            var byDate = ordered.ThenByDescending(GetOrderingDate);
            var byIndex = byDate.ThenByDescending(GetOrderingIndex);

            return byIndex.ToList();
        }

        private static int IsRegularItem(BaseItem item)
        {
            return item.ExtraType is null ? 0 : 1;
        }

        private static DateTimeOffset GetOrderingDate(BaseItem item)
        {
            if (item is Episode episode)
            {
                return GetPremiereDateOrDefault(episode);
            }

            if (item.ExtraType != null)
            {
                return item.DateCreated;
            }

            return item.PremiereDate ?? item.DateCreated;
        }

        private static int GetOrderingIndex(BaseItem item)
        {
            return item.IndexNumber ?? int.MinValue;
        }

        private static DateTimeOffset GetPremiereDateOrDefault(Episode item)
        {
            var premiereDate = item.PremiereDate;

            if (premiereDate.HasValue && premiereDate.Value != DateTimeOffset.MinValue)
            {
                return premiereDate.Value;
            }

            var series = item.Series;

            if (series != null)
            {
                var seriesPremiereDate = series.PremiereDate;

                if (seriesPremiereDate.HasValue && seriesPremiereDate.Value != DateTimeOffset.MinValue)
                {
                    return seriesPremiereDate.Value;
                }

                if (series.ProductionYear is int year && year > 1 && year <= 9999)
                {
                    return new DateTimeOffset(new DateTime(year, 1, 1), TimeSpan.Zero);
                }
            }

            return item.DateCreated;
        }

        public static bool IsPremiereDateInScope(Episode item, DateTimeOffset lookBackTime, bool includeNoPrem)
        {
            var premiereDate = item.PremiereDate;

            if (premiereDate.HasValue && premiereDate.Value != DateTimeOffset.MinValue)
            {
                return premiereDate.Value > lookBackTime;
            }

            var series = item.Series;

            if (series != null)
            {
                var seriesPremiereDate = series.PremiereDate;

                if (seriesPremiereDate.HasValue && seriesPremiereDate.Value != DateTimeOffset.MinValue)
                {
                    return seriesPremiereDate.Value > lookBackTime;
                }

                if (series.ProductionYear is int year && year > 1 && year <= 9999)
                {
                    return year == lookBackTime.Year;
                }
            }

            return includeNoPrem;
        }

        private List<BaseItem> FilterUnprocessed(List<BaseItem> items)
        {
            var enableImageCapture = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.EnableImageCapture;

            var results = new List<BaseItem>();

            foreach (var item in items)
            {
                CollectProcessableItem(results, item, enableImageCapture);
            }

            _logger?.Info("MediaInfoExtract - Number of items: " + results.Count);

            return results;
        }

        /// <summary>
        /// Keeps the item when it still needs a probe; a video without audio is dropped with a
        /// note, because the probe path would never produce media info for it.
        /// </summary>
        private void CollectProcessableItem(List<BaseItem> results, BaseItem item, bool enableImageCapture)
        {
            if (IsExtractNeeded(item, enableImageCapture))
            {
                results.Add(item);
                return;
            }

            if (item is Video)
            {
                _logger?.Debug("MediaInfoExtract - Item dropped: " + item.Name + " - " + item.Path);
            }
        }

        /// <summary>True when the item sits in a container whose extension is excluded.</summary>
        private static bool HasExcludedExtension(BaseItem item)
        {
            if (item.IsShortcut || !item.IsFileProtocol || string.IsNullOrEmpty(item.Path))
            {
                return false;
            }

            var fileExtension = Path.GetExtension(item.Path).TrimStart('.');

            return ExcludeMediaExtensions.Contains(fileExtension);
        }

        /// <summary>True when the media info is restored from disk instead of probed again.</summary>
        private static bool RestoresPersistedMediaInfo()
        {
            var mode = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.PersistMediaInfoMode;

            return mode == PersistMediaInfoOption.Restore.ToString();
        }

        public bool IsExtractNeeded(BaseItem item, bool enableImageCapture)
        {
            // ISO images and Blu-ray/DVD folders are handled by their own probe path.
            if (Plugin.DiscMediaInfoApi?.IsSupported(item) is true)
            {
                return !HasMediaInfo(item);
            }

            if (IsExcludedMediaContainer(item)) return false;

            if (IsExcludedFileExtension(item)) return false;

            if (!HasMediaInfo(item)) return true;

            if (!enableImageCapture) return false;

            if (RestoresPersistedMediaInfo()) return false;

            return NeedsImageCapture(item, _libraryManager.GetLibraryOptions(item));
        }

        /// <summary>
        /// Decides whether an item that already carries media info still misses its primary
        /// image. Only videos and audio can be captured, and an audio item additionally needs an
        /// embedded image stream to pick from.
        /// </summary>
        private bool NeedsImageCapture(BaseItem item, LibraryOptions libraryOptions)
        {
            if (item is Video)
            {
                return !item.HasImage(ImageType.Primary) && ImageCaptureEnabled(item, libraryOptions);
            }

            if (item is Audio)
            {
                return !item.HasImage(ImageType.Primary) && ImageCaptureEnabled(item, libraryOptions) &&
                       item.GetMediaStreams().Any(i => i.Type == MediaStreamType.EmbeddedImage);
            }

            return false;
        }

        private static bool IsExcludedMediaContainer(BaseItem item)
        {
            var mediaContainer = item.MediaContainer;

            return mediaContainer.HasValue && ExcludeMediaContainers.Contains(mediaContainer.Value);
        }

        private static bool IsExcludedFileExtension(BaseItem item)
        {
            if (item.IsShortcut || !item.IsFileProtocol || string.IsNullOrEmpty(item.Path))
            {
                return false;
            }

            var fileExtension = Path.GetExtension(item.Path).TrimStart('.');

            return ExcludeMediaExtensions.Contains(fileExtension);
        }

        public List<BaseItem> ExpandFavorites(List<BaseItem> items, bool filterNeeded, bool? preExtract,
            bool enableImageCapture)
        {
            var itemsMultiVersions = ExpandPresentationGroup(items);

            var videosAndAudios = new List<BaseItem>();

            foreach (var candidate in itemsMultiVersions)
            {
                if (candidate is Video || candidate is Audio) videosAndAudios.Add(candidate);
            }

            var seriesIds = CollectSeriesIds(itemsMultiVersions);
            var episodes = seriesIds.Length > 0
                ? LoadEpisodesOfSeries(seriesIds, preExtract, enableImageCapture)
                : new List<BaseItem>();

            var combined = DedupeById(videosAndAudios.Concat(episodes));

            return filterNeeded ? FilterByFavorites(combined) : combined;
        }

        /// <summary>All versions that share the presentation key of the given items.</summary>
        private List<BaseItem> ExpandPresentationGroup(List<BaseItem> items)
        {
            var expanded = new List<BaseItem>();

            foreach (var item in items)
            {
                expanded.AddRange(_libraryManager.GetItemList(NewMultiVersionQuery(item)));
            }

            return expanded;
        }

        /// <summary>Series ids in first-seen order, both direct series and episode parents.</summary>
        private static long[] CollectSeriesIds(List<BaseItem> items)
        {
            var seriesIds = new List<long>();
            var seen = new HashSet<long>();

            foreach (var series in items.OfType<Series>())
            {
                if (seen.Add(series.InternalId)) seriesIds.Add(series.InternalId);
            }

            foreach (var episode in items.OfType<Episode>())
            {
                if (seen.Add(episode.SeriesId)) seriesIds.Add(episode.SeriesId);
            }

            return seriesIds.ToArray();
        }

        private IEnumerable<BaseItem> LoadEpisodesOfSeries(long[] seriesIds, bool? preExtract,
            bool enableImageCapture)
        {
            var mediaInfoQuery = new InternalItemsQuery
            {
                HasPath = true,
                HasAudioStream = !preExtract,
                MediaTypes = new[] { MediaType.Video },
                Recursive = true,
                AncestorIds = seriesIds
            };
            var episodesMediaInfo = _libraryManager.GetItemList(mediaInfoQuery);

            if (!enableImageCapture) return episodesMediaInfo;

            var missingImageQuery = new InternalItemsQuery
            {
                HasPath = true,
                MediaTypes = new[] { MediaType.Video },
                Recursive = true,
                AncestorIds = seriesIds
            };
            var missingImage = _libraryManager.GetItemList(missingImageQuery)
                .Where(i => !i.HasImage(ImageType.Primary));

            return DedupeById(episodesMediaInfo.Concat(missingImage));
        }

        private List<BaseItem> FilterByFavorites(List<BaseItem> items)
        {
            var results = new List<BaseItem>();

            foreach (var user in AllUsers.Keys)
            {
                foreach (var item in items)
                {
                    if (item is Video || item is Audio)
                    {
                        if (item.IsFavoriteOrLiked(user))
                        {
                            results.Add(item);
                        }
                    }
                }
            }

            foreach (var user in AllUsers.Keys)
            {
                foreach (var group in items.OfType<Episode>().GroupBy(e => e.SeriesId))
                {
                    var episodeFavorite = false;

                    foreach (var episode in group)
                    {
                        if (episode.IsFavoriteOrLiked(user))
                        {
                            episodeFavorite = true;
                            break;
                        }
                    }

                    if (!episodeFavorite && !group.First().Series.IsFavoriteOrLiked(user))
                    {
                        continue;
                    }

                    results.AddRange(group);
                }
            }

            return DedupeById(results);
        }

        public List<User> GetUsersByFavorites(BaseItem item)
        {
            var itemsMultiVersion = _libraryManager.GetItemList(NewMultiVersionQuery(item));

            var users = new List<User>();


            foreach (var user in AllUsers.Keys)
            {
                if (IsFavoritedByUser(itemsMultiVersion, user))
                {
                    users.Add(user);
                }
            }

            return users;
        }

        /// <summary>
        /// A user counts as a fan of the item when the item itself, the series it belongs to, or
        /// one of its episodes is marked as favourite by that user.
        /// </summary>
        private static bool IsFavoritedByUser(IEnumerable<BaseItem> items, User user)
        {
            foreach (var candidate in items)
            {
                switch (candidate)
                {
                    case Movie _:
                    case Series _:
                        if (candidate.IsFavoriteOrLiked(user)) return true;
                        break;

                    case Episode episode:
                        if (episode.IsFavoriteOrLiked(user)) return true;

                        var series = episode.Series;

                        if (series != null && series.IsFavoriteOrLiked(user)) return true;
                        break;
                }
            }

            return false;
        }

        public bool HasFileChanged(BaseItem item, IDirectoryService directoryService)
        {
            if (!item.IsFileProtocol)
            {
                return false;
            }

            var file = directoryService.GetFile(item.Path);

            return file != null && item.HasDateModifiedChanged(file.LastWriteTimeUtc);
        }

        public void UpdateDateModifiedLastSaved(BaseItem item, IDirectoryService directoryService)
        {
            if (!item.IsFileProtocol)
            {
                return;
            }

            var file = directoryService.GetFile(item.Path);

            if (file == null || file.LastWriteTimeUtc.ToUnixTimeSeconds() <= 0L)
            {
                return;
            }

            item.DateModified = file.LastWriteTimeUtc;

            SaveItemDate(item, ItemUpdateType.None);
        }

        /// <summary>Writes the item back so the new timestamp survives a restart.</summary>
        private void SaveItemDate(BaseItem item, ItemUpdateType updateType)
        {
            _libraryManager.UpdateItems(new List<BaseItem> { item }, null,
                updateType, true, false, null, CancellationToken.None);
        }

        public async Task<bool?> OrchestrateMediaInfoProcessAsync(BaseItem taskItem, string source,
            CancellationToken cancellationToken, MediaInfoExtractionStats stats = null)
        {
            var result = await OrchestrateMediaInfoProcessCoreAsync(taskItem, source, cancellationToken, stats)
                .ConfigureAwait(false);

            // Image capture is a separate step: it runs after the media info refresh so the item
            // already carries its final RuntimeTicks, and it must never turn a successful refresh
            // into a failed one.
            if (result.HasValue)
            {
                await TryCapturePrimaryImageSafeAsync(taskItem, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        private async Task TryCapturePrimaryImageSafeAsync(BaseItem taskItem, CancellationToken cancellationToken)
        {
            if (!(taskItem is Video video)) return;

            try
            {
                await TryCapturePrimaryImageAsync(video, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                // Last resort: every expected failure is already handled inside the method, so
                // this only guards against unexpected errors in the checks or in Emby APIs.
                RecordImageCaptureFailure(taskItem.InternalId);
                _logger?.Warn("ImageCapture - Unexpected failure: " + taskItem.Name + " - " + taskItem.Path +
                              " - " + e.Message + Environment.NewLine + e.StackTrace);
            }
        }

        private async Task<bool?> OrchestrateMediaInfoProcessCoreAsync(BaseItem taskItem, string source,
            CancellationToken cancellationToken, MediaInfoExtractionStats stats)
        {
            if (MediaInfoBlacklist.FromOptions().IsExcluded(taskItem))
            {
                _logger.Info("MediaInfoBlacklist - Skipped: " + taskItem.Name + " - " + taskItem.Path);
                return null;
            }

            var persistMediaInfoMode = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.PersistMediaInfoMode;
            var persistMediaInfo = (taskItem is Video || taskItem is Audio) &&
                                   persistMediaInfoMode != PersistMediaInfoOption.None.ToString();
            var mediaInfoRestoreMode = persistMediaInfoMode == PersistMediaInfoOption.Restore.ToString();

            ExclusiveExtract.AllowExtractInstance(taskItem);

            var filePath = taskItem.Path;
            if (taskItem.IsShortcut)
            {
                filePath = await GetStrmMountPath(filePath, cancellationToken).ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(filePath)) return null;

            var fileExtension = Path.GetExtension(filePath).TrimStart('.');
            var isDisc = Plugin.DiscMediaInfoApi?.IsSupported(taskItem) is true;
            var extractSkip = !isDisc && (mediaInfoRestoreMode || ExcludeMediaExtensions.Contains(fileExtension));

            var refreshOptions = Plugin.MediaInfoApi.GetMediaInfoRefreshOptions();

            var directoryService = refreshOptions.DirectoryService;

            if (!isDisc && !IsExistingLocalFile(filePath, directoryService)) return null;

            var collectionFolders = (BaseItem[])_libraryManager.GetCollectionFolders(taskItem);
            var libraryOptions = _libraryManager.GetLibraryOptions(taskItem);

            var dummyLibraryOptions = BuildOfflineLibraryOptions(libraryOptions);

            if (persistMediaInfo)
            {
                var deserializeResult =
                    await Plugin.MediaInfoApi
                        .DeserializeMediaInfo(taskItem, directoryService, source, mediaInfoRestoreMode)
                        .ConfigureAwait(false);

                if (deserializeResult)
                {
                    await RefreshExternalSubtitlesIfChangedAsync(taskItem, directoryService, refreshOptions, true)
                        .ConfigureAwait(false);

                    return false;
                }
            }

            if (isDisc)
            {
                // Restore mode must never probe; a missing JSON stays missing.
                if (mediaInfoRestoreMode) return null;

                taskItem.DateLastRefreshed = new DateTimeOffset();

                var discExtracted = await Plugin.DiscMediaInfoApi
                    .ExtractAsync(taskItem, cancellationToken).ConfigureAwait(false);

                if (!discExtracted)
                {
                    // A remote disc that could not be probed must not leave the item without any
                    // data; continue with the regular refresh path below.
                    if (!Plugin.DiscMediaInfoApi.IsRemoteSource(taskItem)) return null;
                }
                else
                {
                    if (taskItem is Video &&
                        Plugin.SubtitleApi.HasExternalSubtitleChanged(taskItem, directoryService, true))
                    {
                        await Plugin.SubtitleApi.UpdateExternalSubtitles(taskItem, refreshOptions, false, false)
                            .ConfigureAwait(false);
                    }

                    await FinalizeExtractedMediaInfo(taskItem, directoryService, source, persistMediaInfo);

                    stats?.RecordLocal();

                    return true;
                }
            }

            if (extractSkip) return null;

            // Optional distributed extraction: worker nodes probe the resolved media path. Any
            // failure returns a reason silently and the local refresh below stays the fallback.
            var distributedAttempt = await Plugin.DistributedExtractApi
                .TryExtractWithResultAsync(taskItem, filePath, source, cancellationToken).ConfigureAwait(false);

            if (distributedAttempt.Success)
            {
                stats?.RecordWorker();

                await RefreshExternalSubtitlesIfChangedAsync(taskItem, directoryService, refreshOptions, false)
                    .ConfigureAwait(false);

                await FinalizeExtractedMediaInfo(taskItem, directoryService, source, persistMediaInfo);

                return true;
            }

            if (distributedAttempt.Attempted)
            {
                stats?.RecordFallback(distributedAttempt.FallbackReason);
            }

            stats?.RecordLocal();

            taskItem.DateLastRefreshed = new DateTimeOffset();

            await _providerManager
                .RefreshSingleItem(taskItem, refreshOptions, collectionFolders, dummyLibraryOptions, cancellationToken)
                .ConfigureAwait(false);

            // External audio tracks (including extensions Emby's resolver does not know, such as
            // .dtshd) are merged right after the refresh so the streams are part of the item and
            // of the JSON that is persisted below. The dedicated subtitle/audio path already
            // covers restore, disc and distributed extraction.
            if (taskItem is Video &&
                Plugin.SubtitleApi.HasExternalAudioChanged(taskItem, directoryService, true))
            {
                await Plugin.SubtitleApi
                    .UpdateExternalAudio(taskItem, refreshOptions, false, false)
                    .ConfigureAwait(false);
            }

            await FinalizeExtractedMediaInfo(taskItem, directoryService, source, persistMediaInfo);

            return true;
        }

        /// <summary>
        /// Drops the blacklisted subtitle streams and, when asked for, writes the probed media
        /// info back to the item.
        /// </summary>
        private async Task FinalizeExtractedMediaInfo(BaseItem taskItem, IDirectoryService directoryService,
            string source, bool persistMediaInfo)
        {
            Plugin.MediaInfoApi.RemoveBlacklistedSubtitleStreams(taskItem, source);

            if (!persistMediaInfo)
            {
                return;
            }

            await Plugin.MediaInfoApi.SerializeMediaInfo(taskItem.InternalId, directoryService, true, source)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// A path addressed by an absolute file uri must exist before probing; other paths
        /// (plugin protocols, network shares) are left to the probe itself.
        /// </summary>
        private static bool IsExistingLocalFile(string filePath, IDirectoryService directoryService)
        {
            if (!Uri.TryCreate(filePath, UriKind.Absolute, out var uri)) return true;
            if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeFile) return true;

            var file = directoryService.GetFile(filePath);

            return file?.Exists == true;
        }

        /// <summary>
        /// A copy of the library options with every metadata and image fetcher removed, so the
        /// refresh below only fills the fields the probe produced.
        /// </summary>
        private static LibraryOptions BuildOfflineLibraryOptions(LibraryOptions libraryOptions)
        {
            var dummyLibraryOptions = CopyLibraryOptions(libraryOptions);
            dummyLibraryOptions.DisabledLocalMetadataReaders = new[] { "Nfo" };
            dummyLibraryOptions.MetadataSavers = Array.Empty<string>();

            foreach (var typeOption in dummyLibraryOptions.TypeOptions)
            {
                typeOption.MetadataFetchers = Array.Empty<string>();
                typeOption.ImageFetchers = Array.Empty<string>();
            }

            return dummyLibraryOptions;
        }

        private async Task RefreshExternalSubtitlesIfChangedAsync(BaseItem taskItem,
            IDirectoryService directoryService, MetadataRefreshOptions refreshOptions, bool isRestore)
        {
            if (!(taskItem is Video)) return;
            if (!Plugin.SubtitleApi.HasExternalSubtitleChanged(taskItem, directoryService, true)) return;

            await Plugin.SubtitleApi.UpdateExternalSubtitles(taskItem, refreshOptions, false, isRestore)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Captures one frame from a video that still has no primary image and saves it as the
        /// item's <see cref="ImageType.Primary"/>. Every check is best effort: a failure is logged
        /// once and remembered for <see cref="ImageCaptureFailureBackoff"/> so a scheduled run
        /// that keeps picking up the same unreadable item cannot retry it in a loop.
        /// </summary>
        public async Task<bool> TryCapturePrimaryImageAsync(Video item, CancellationToken cancellationToken)
        {
            var options = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;

            if (!options.EnableImageCapture) return false;

            // Restore mode must not perform network extraction; the queue selection already
            // disables image capture in this mode.
            if (options.PersistMediaInfoMode == PersistMediaInfoOption.Restore.ToString()) return false;

            if (item is null) return false;

            // The refresh may have produced a primary image through another fetcher; in that case
            // there is nothing to do. Always re-read the item from the repository so decisions and
            // writes below never operate on the instance captured before the refresh.
            var target = _libraryManager.GetItemById(item.InternalId) as Video;

            if (target is null)
            {
                _logger?.Debug("ImageCapture - Item no longer exists: " + item.Name + " - " + item.Path);
                return false;
            }

            if (target.HasImage(ImageType.Primary)) return false;

            var libraryOptions = _libraryManager.GetLibraryOptions(target);

            if (!ImageCaptureEnabled(target, libraryOptions)) return false;

            if (MediaInfoBlacklist.FromOptions().IsExcluded(target))
            {
                _logger?.Debug("ImageCapture - Skipped by media info blacklist: " + target.Name + " - " +
                               target.Path);
                return false;
            }

            if (VideoThumbnailBlacklist.FromOptions().IsExcluded(target))
            {
                _logger?.Debug("ImageCapture - Skipped by video thumbnail blacklist: " + target.Name + " - " +
                               target.Path);
                return false;
            }

            if (IsImageCaptureExcluded(target))
            {
                _logger?.Debug("ImageCapture - Skipped by container or extension: " + target.Name + " - " +
                               target.Path);
                return false;
            }

            if (IsImageCaptureBackedOff(target.InternalId))
            {
                _logger?.Debug("ImageCapture - Skipped after an earlier failure: " + target.Name + " - " +
                               target.Path);
                return false;
            }

            var inputPath = target.Path;

            if (target.IsShortcut)
            {
                try
                {
                    inputPath = await GetStrmMountPath(inputPath, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    _logger?.Info("ImageCapture - Failed to resolve shortcut: " + target.Name + " - " +
                                  target.Path + " - " + e.Message);
                    RecordImageCaptureFailure(target.InternalId);
                    return false;
                }
            }

            inputPath = StrmUrlHelper.Normalize(inputPath);

            if (string.IsNullOrEmpty(inputPath))
            {
                _logger?.Info("ImageCapture - No playable path, skipped: " + target.Name + " - " + target.Path);
                RecordImageCaptureFailure(target.InternalId);
                return false;
            }

            var ffmpegManager = Plugin.Instance.FfmpegManager;
            var exePath = FfmpegApi.GetEncoderPath(ffmpegManager);

            if (string.IsNullOrEmpty(exePath))
            {
                _logger?.Warn("ImageCapture - ffmpeg is unavailable, skipped: " + target.Name + " - " +
                              target.Path);
                RecordImageCaptureFailure(target.InternalId);
                return false;
            }

            var positionSeconds = GetImageCapturePositionSeconds(target);
            var tempDirectory = Plugin.Instance.ApplicationPaths.TempDirectory;
            var tempPath = Path.Combine(tempDirectory,
                "strmassistant-image-capture-" + Guid.NewGuid().ToString("N") + ".jpg");

            try
            {
                Directory.CreateDirectory(tempDirectory);

                var arguments = BuildImageCaptureArguments(inputPath, tempPath, positionSeconds,
                    options.ScreenshotMaxWidth);
                var timeoutMs = ChapterApi.ApplyImageExtractionTimeoutMultiplier(DefaultImageCaptureTimeoutMs);

                var extracted = await FfmpegApi
                    .RunAsync(ffmpegManager, exePath, arguments, "ImageCapture", timeoutMs, cancellationToken)
                    .ConfigureAwait(false);

                var fileInfo = new FileInfo(tempPath);

                if (!extracted || !fileInfo.Exists || fileInfo.Length == 0)
                {
                    RecordImageCaptureFailure(target.InternalId);
                    _logger?.Warn("ImageCapture - Frame extraction failed: " + target.Name + " - " + target.Path +
                                  " - seek " + positionSeconds.ToString("0.###", CultureInfo.InvariantCulture) + "s");
                    return false;
                }

                var directoryService = new DirectoryService(_logger, _fileSystem);

                _logger?.Debug("ImageCapture - Capture start: " + target.Name + " - in-memory images: " +
                               DescribeImages(target.ImageInfos));

                var saveImageSucceeded = false;

                try
                {
                    await _providerManager.SaveImage(target, libraryOptions, tempPath, ImageType.Primary, null,
                            Array.Empty<long>(), directoryService, false, cancellationToken)
                        .ConfigureAwait(false);
                    saveImageSucceeded = true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    // A read-only metadata folder is handled by the media-folder fallback below.
                    _logger?.Warn("ImageCapture - SaveImage failed: " + target.Name + " - " + target.Path + " - " +
                                  e.Message + Environment.NewLine + e.StackTrace);
                }

                var inMemoryInfo = target.GetImageInfo(ImageType.Primary, 0);

                _logger?.Info("ImageCapture - Frame ready: " + target.Name + " - SaveImage=" +
                              (saveImageSucceeded ? "ok" : "failed") + " - in-memory primary=" +
                              (inMemoryInfo?.Path ?? "none"));

                // Emby 4.10's ImageSaver.SaveImage writes the file and calls item.SetImage, but it
                // never saves the item. The normal provider pipeline persists the item later via
                // MetadataService.SaveItem -> BaseItem.UpdateToRepository. Our capture runs after
                // the refresh has already returned, so nothing would persist this mutation unless
                // we do it here.
                if (inMemoryInfo != null)
                {
                    PersistImageInfo(target);
                }

                var persistedInfo = GetPersistedPrimaryImage(target.InternalId);

                _logger?.Info("ImageCapture - Persistence after SaveImage: " + target.Name + " - " +
                              (persistedInfo != null ? "persisted: " + persistedInfo.Path : "not persisted"));

                if (persistedInfo == null)
                {
                    // Fallback: write the frame next to the media file, which is also what the
                    // historical external scripts produced. Then persist that image record.
                    if (TrySaveFallbackPoster(target, tempPath, out var fallbackInfo))
                    {
                        target.SetImage(fallbackInfo, 0);
                        PersistImageInfo(target);
                        persistedInfo = GetPersistedPrimaryImage(target.InternalId);

                        _logger?.Info("ImageCapture - Fallback persistence: " + target.Name + " - " +
                                      (persistedInfo != null
                                          ? "persisted: " + persistedInfo.Path
                                          : "not persisted: " + fallbackInfo.Path));
                    }
                    else
                    {
                        _logger?.Warn("ImageCapture - Fallback poster not written: " + target.Name + " - " +
                                      target.Path);
                    }
                }

                if (persistedInfo == null)
                {
                    RecordImageCaptureFailure(target.InternalId);
                    _logger?.Warn("ImageCapture - Not persisted, giving up: " + target.Name + " - " + target.Path +
                                  " - seek " + positionSeconds.ToString("0.###", CultureInfo.InvariantCulture) + "s");
                    return false;
                }

                // Keep the caller's instance in sync. Later steps (for example the HDR Vivid tag
                // update) may save the instance they hold; without this they could overwrite the
                // Images column with a version that does not contain the captured poster.
                SyncPrimaryImageInfo(item, persistedInfo);

                ImageCaptureFailures.TryRemove(target.InternalId, out _);

                _logger?.Info("ImageCapture - Primary image saved: " + target.Name + " - " + target.Path +
                              " - seek " + positionSeconds.ToString("0.###", CultureInfo.InvariantCulture) +
                              "s - " + fileInfo.Length + " bytes - " + persistedInfo.Path);

                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                RecordImageCaptureFailure(target.InternalId);
                _logger?.Warn("ImageCapture - Failed: " + target.Name + " - " + target.Path + " - " + e.Message + Environment.NewLine + e.StackTrace);
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception e)
                {
                    _logger?.Debug("LibraryApi - Failed to delete temporary file: " + tempPath +
                                   Environment.NewLine + e);
                }
            }
        }

        internal static bool IsImageCaptureExcluded(BaseItem item)
        {
            if (item.MediaContainer.HasValue && ExcludeMediaContainers.Contains(item.MediaContainer.Value))
            {
                return true;
            }

            if (HasExcludedExtension(item)) return true;

            return false;
        }

        private double GetImageCapturePositionSeconds(Video item)
        {
            var positionPercent = Math.Max(10, Math.Min(90,
                Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.ImageCapturePosition));

            if (!item.RunTimeTicks.HasValue || item.RunTimeTicks.Value <= 0)
            {
                _logger?.Debug("ImageCapture - RuntimeTicks unavailable, using 120s fallback: " + item.Name + " - " +
                               item.Path);

                return FallbackImageCapturePositionSeconds;
            }

            return item.RunTimeTicks.Value / (double)TimeSpan.TicksPerSecond * positionPercent / 100.0;
        }

        /// <summary>
        /// Builds the single frame ffmpeg command. Kept separate so the argument order can be
        /// checked without running ffmpeg.
        /// </summary>
        internal static string BuildImageCaptureArguments(string inputPath, string targetPath,
            double positionSeconds, int maxWidth)
        {
            var seconds = Math.Max(0, positionSeconds).ToString("0.###", CultureInfo.InvariantCulture);

            var filter = maxWidth > 0
                ? " -vf \"scale=" + maxWidth.ToString(CultureInfo.InvariantCulture) + ":-1\""
                : string.Empty;

            return string.Format(CultureInfo.InvariantCulture,
                "-hide_banner -loglevel error -ss {0} -i \"{1}\" -frames:v 1{2} -q:v 3 -update 1 -y \"{3}\"",
                seconds, inputPath, filter, targetPath);
        }

        private static string DescribeImages(ItemImageInfo[] images)
        {
            if (images == null || images.Length == 0) return "none";

            return string.Join("; ", images.Select(i => i.Type + "=>" + (i.Path ?? "null")));
        }

        /// <summary>
        /// Saves the item's current in-memory image list to the database. Uses the same
        /// repository channel as Emby's normal metadata refresh (<c>LibraryManager.UpdateItems</c>
        /// -> <c>IItemRepository.SaveItems</c>, which serializes <c>BaseItem.ImageInfos</c> into
        /// <c>MediaItems.Images</c>). Metadata savers are disabled so this does not write NFO/XML.
        /// </summary>
        private void PersistImageInfo(BaseItem item)
        {
            try
            {
                SaveItemDate(item, ItemUpdateType.ImageUpdate);
            }
            catch (Exception e)
            {
                _logger?.Warn("ImageCapture - Failed to persist image info: " + item.Name + " - " + item.Path +
                              " - " + e.Message + Environment.NewLine + e.StackTrace);
            }
        }

        /// <summary>
        /// Re-reads the item from the database. <c>ILibraryManager.GetItemById(long)</c> goes to
        /// the item repository for videos/movies/episodes, so this is a real persistence check
        /// rather than a check of the mutated in-memory instance.
        /// </summary>
        private ItemImageInfo GetPersistedPrimaryImage(long internalId)
        {
            try
            {
                return _libraryManager.GetItemById(internalId)?.GetImageInfo(ImageType.Primary, 0);
            }
            catch (Exception e)
            {
                _logger?.Debug("ImageCapture - Failed to re-read item " + internalId + ": " + e.Message);
                return null;
            }
        }

        private static void SyncPrimaryImageInfo(BaseItem callerItem, ItemImageInfo primary)
        {
            if (callerItem == null || primary == null) return;

            if (callerItem.ImageInfos == null)
            {
                callerItem.ImageInfos = Array.Empty<ItemImageInfo>();
            }

            callerItem.SetImage(primary, 0);
        }

        /// <summary>
        /// Writes the captured frame to <c>&lt;media name&gt;-poster.jpg</c> in the item's own
        /// folder and returns the matching image record. Returns false on any permission or I/O
        /// problem so the caller can log a warning and give up on this item.
        /// </summary>
        private bool TrySaveFallbackPoster(Video item, string sourcePath, out ItemImageInfo imageInfo)
        {
            imageInfo = null;

            var mediaPath = item.Path;

            if (string.IsNullOrEmpty(mediaPath) || !_fileSystem.IsPathFullyQualified(mediaPath))
            {
                _logger?.Debug("ImageCapture - Cannot write media-folder poster for non-local path: " +
                               item.Name + " - " + mediaPath);
                return false;
            }

            var folder = Path.GetDirectoryName(mediaPath);

            if (string.IsNullOrEmpty(folder) || !_fileSystem.DirectoryExists(folder))
            {
                _logger?.Debug("ImageCapture - Media folder does not exist: " + item.Name + " - " + folder);
                return false;
            }

            var posterPath = Path.Combine(folder,
                Path.GetFileNameWithoutExtension(mediaPath) + "-poster.jpg");

            try
            {
                var bytes = File.ReadAllBytes(sourcePath);

                if (bytes.Length == 0) return false;

                _fileSystem.CreateDirectory(folder);

                try
                {
                    if (_fileSystem.FileExists(posterPath))
                    {
                        // Clear a possibly read-only attribute before overwriting.
                        _fileSystem.SetAttributes(posterPath, false, false);
                    }
                }
                catch (Exception e)
                {
                    _logger?.Debug("ImageCapture - Could not clear poster attributes: " + posterPath + " - " +
                                   e.Message);
                }

                _fileSystem.WriteAllBytes(posterPath, bytes);

                TryGetJpegDimensions(bytes, out var width, out var height);

                imageInfo = new ItemImageInfo
                {
                    Path = posterPath,
                    Type = ImageType.Primary,
                    DateModified = _fileSystem.GetLastWriteTimeUtc(posterPath),
                    Width = width,
                    Height = height
                };

                return true;
            }
            catch (UnauthorizedAccessException e)
            {
                _logger?.Warn("ImageCapture - No write permission for media folder poster: " + item.Name + " - " +
                              posterPath + " - " + e.Message);
            }
            catch (Exception e)
            {
                _logger?.Warn("ImageCapture - Failed to write media folder poster: " + item.Name + " - " +
                              posterPath + " - " + e.Message + Environment.NewLine + e.StackTrace);
            }

            return false;
        }

        /// <summary>
        /// Reads the SOF marker of a JPEG to recover the frame dimensions. Emby's own
        /// ImageSaver does not populate Width/Height, but the fallback image record can.
        /// </summary>
        private static bool TryGetJpegDimensions(byte[] bytes, out int width, out int height)
        {
            width = 0;
            height = 0;

            if (bytes == null || bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8) return false;

            var offset = 2;

            while (offset + 3 < bytes.Length)
            {
                if (bytes[offset] != 0xFF)
                {
                    offset++;
                    continue;
                }

                var marker = bytes[offset + 1];
                offset += 2;

                // Standalone markers: SOI, EOI, RSTn, TEM.
                if (marker == 0xD8 || marker == 0xD9 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0x01)
                {
                    continue;
                }

                if (offset + 2 > bytes.Length) return false;

                var segmentLength = (bytes[offset] << 8) | bytes[offset + 1];

                if (segmentLength < 2 || offset + segmentLength > bytes.Length) return false;

                // SOF0..SOF15, excluding DHT (C4), JPG (C8) and DAC (CC).
                if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
                {
                    if (segmentLength < 7) return false;

                    height = (bytes[offset + 3] << 8) | bytes[offset + 4];
                    width = (bytes[offset + 5] << 8) | bytes[offset + 6];

                    return width > 0 && height > 0;
                }

                offset += segmentLength;
            }

            return false;
        }

        private static bool IsImageCaptureBackedOff(long itemId)
        {
            return ImageCaptureFailures.TryGetValue(itemId, out var failedAt) &&
                   DateTime.UtcNow - failedAt < ImageCaptureFailureBackoff;
        }

        private static void RecordImageCaptureFailure(long itemId)
        {
            ImageCaptureFailures[itemId] = DateTime.UtcNow;
        }

        /// <summary>
        /// Clones a string array so the copy never shares the source's buffer.
        /// A missing array becomes an empty one, matching the option defaults.
        /// </summary>
        private static string[] CloneStringArray(string[] source)
        {
            return source?.Clone() as string[] ?? Array.Empty<string>();
        }

        /// <summary>
        /// Same as <see cref="CloneStringArray"/> but keeps "not configured" distinct from
        /// "configured with nothing": a null source stays null instead of becoming empty.
        /// </summary>
        private static string[] CloneStringArrayOrNull(string[] source)
        {
            return source?.Clone() as string[];
        }

        private static MediaPathInfo[] ClonePathInfos(MediaPathInfo[] source)
        {
            if (source == null) return Array.Empty<MediaPathInfo>();

            var cloned = new MediaPathInfo[source.Length];

            for (var i = 0; i < source.Length; i++)
            {
                var path = source[i];
                cloned[i] = new MediaPathInfo
                {
                    Path = path.Path,
                    NetworkPath = path.NetworkPath,
                    Username = path.Username,
                    Password = path.Password
                };
            }

            return cloned;
        }

        private static ImageOption[] CloneImageOptions(ImageOption[] source)
        {
            if (source == null) return Array.Empty<ImageOption>();

            var cloned = new ImageOption[source.Length];

            for (var i = 0; i < source.Length; i++)
            {
                var option = source[i];
                cloned[i] = new ImageOption { Type = option.Type, Limit = option.Limit, MinWidth = option.MinWidth };
            }

            return cloned;
        }

        private static TypeOptions CloneTypeOption(TypeOptions type)
        {
            return new TypeOptions
            {
                Type = type.Type,
                MetadataFetchers = CloneStringArray(type.MetadataFetchers),
                MetadataFetcherOrder = CloneStringArray(type.MetadataFetcherOrder),
                ImageFetchers = CloneStringArray(type.ImageFetchers),
                ImageFetcherOrder = CloneStringArray(type.ImageFetcherOrder),
                ImageOptions = CloneImageOptions(type.ImageOptions)
            };
        }

        public static LibraryOptions CopyLibraryOptions(LibraryOptions sourceOptions)
        {
            var targetOptions = new LibraryOptions();

            CopyScanOptions(sourceOptions, targetOptions);
            CopyStorageOptions(sourceOptions, targetOptions);
            CopyMetadataOptions(sourceOptions, targetOptions);
            CopyLyricsOptions(sourceOptions, targetOptions);
            CopySubtitleOptions(sourceOptions, targetOptions);
            CopyPlaybackOptions(sourceOptions, targetOptions);
            CopyTypeOptions(sourceOptions, targetOptions);

            return targetOptions;
        }

        private static void CopyScanOptions(LibraryOptions sourceOptions, LibraryOptions targetOptions)
        {
            targetOptions.EnableArchiveMediaFiles = sourceOptions.EnableArchiveMediaFiles;
            targetOptions.EnablePhotos = sourceOptions.EnablePhotos;
            targetOptions.EnableRealtimeMonitor = sourceOptions.EnableRealtimeMonitor;
            targetOptions.EnableMarkerDetection = sourceOptions.EnableMarkerDetection;
            targetOptions.EnableMarkerDetectionDuringLibraryScan = sourceOptions.EnableMarkerDetectionDuringLibraryScan;
            targetOptions.IntroDetectionFingerprintLength = sourceOptions.IntroDetectionFingerprintLength;
            targetOptions.EnableChapterImageExtraction = sourceOptions.EnableChapterImageExtraction;
            targetOptions.ExtractChapterImagesDuringLibraryScan = sourceOptions.ExtractChapterImagesDuringLibraryScan;
            targetOptions.DownloadImagesInAdvance = sourceOptions.DownloadImagesInAdvance;
            targetOptions.CacheImages = sourceOptions.CacheImages;
            targetOptions.IgnoreHiddenFiles = sourceOptions.IgnoreHiddenFiles;
        }

        private static void CopyStorageOptions(LibraryOptions sourceOptions, LibraryOptions targetOptions)
        {
            targetOptions.PathInfos = ClonePathInfos(sourceOptions.PathInfos);
            targetOptions.SaveLocalMetadata = sourceOptions.SaveLocalMetadata;
            targetOptions.SaveMetadataHidden = sourceOptions.SaveMetadataHidden;
            targetOptions.SaveLocalThumbnailSets = sourceOptions.SaveLocalThumbnailSets;
            targetOptions.IgnoreFileExtensions = CloneStringArray(sourceOptions.IgnoreFileExtensions);
            targetOptions.ImportPlaylists = sourceOptions.ImportPlaylists;
            targetOptions.EnableAutomaticSeriesGrouping = sourceOptions.EnableAutomaticSeriesGrouping;
            targetOptions.ShareEmbeddedMusicAlbumImages = sourceOptions.ShareEmbeddedMusicAlbumImages;
            targetOptions.EnableEmbeddedTitles = sourceOptions.EnableEmbeddedTitles;
            targetOptions.EnableAudioResume = sourceOptions.EnableAudioResume;
            targetOptions.AutoGenerateChapters = sourceOptions.AutoGenerateChapters;
        }

        private static void CopyMetadataOptions(LibraryOptions sourceOptions, LibraryOptions targetOptions)
        {
            targetOptions.AutomaticRefreshIntervalDays = sourceOptions.AutomaticRefreshIntervalDays;
            targetOptions.PlaceholderMetadataRefreshIntervalDays = sourceOptions.PlaceholderMetadataRefreshIntervalDays;
            targetOptions.PreferredMetadataLanguage = sourceOptions.PreferredMetadataLanguage;
            targetOptions.PreferredImageLanguage = sourceOptions.PreferredImageLanguage;
            targetOptions.ContentType = sourceOptions.ContentType;
            targetOptions.MetadataCountryCode = sourceOptions.MetadataCountryCode;
            targetOptions.MetadataSavers = CloneStringArray(sourceOptions.MetadataSavers);
            targetOptions.DisabledLocalMetadataReaders = CloneStringArray(sourceOptions.DisabledLocalMetadataReaders);
            targetOptions.LocalMetadataReaderOrder = CloneStringArrayOrNull(sourceOptions.LocalMetadataReaderOrder);
        }

        private static void CopyLyricsOptions(LibraryOptions sourceOptions, LibraryOptions targetOptions)
        {
            targetOptions.SaveLyricsWithMedia = sourceOptions.SaveLyricsWithMedia;
            targetOptions.LyricsDownloadMaxAgeDays = sourceOptions.LyricsDownloadMaxAgeDays;
            targetOptions.DisabledLyricsFetchers = CloneStringArray(sourceOptions.DisabledLyricsFetchers);
            targetOptions.LyricsFetcherOrder = CloneStringArray(sourceOptions.LyricsFetcherOrder);
            targetOptions.LyricsDownloadLanguages = CloneStringArray(sourceOptions.LyricsDownloadLanguages);
        }

        private static void CopySubtitleOptions(LibraryOptions sourceOptions, LibraryOptions targetOptions)
        {
            targetOptions.SkipSubtitlesIfEmbeddedSubtitlesPresent =
                sourceOptions.SkipSubtitlesIfEmbeddedSubtitlesPresent;
            targetOptions.SkipSubtitlesIfAudioTrackMatches = sourceOptions.SkipSubtitlesIfAudioTrackMatches;
            targetOptions.SubtitleDownloadMaxAgeDays = sourceOptions.SubtitleDownloadMaxAgeDays;
            targetOptions.RequirePerfectSubtitleMatch = sourceOptions.RequirePerfectSubtitleMatch;
            targetOptions.SaveSubtitlesWithMedia = sourceOptions.SaveSubtitlesWithMedia;
            targetOptions.ForcedSubtitlesOnly = sourceOptions.ForcedSubtitlesOnly;
            targetOptions.HearingImpairedSubtitlesOnly = sourceOptions.HearingImpairedSubtitlesOnly;
            targetOptions.CollapseSingleItemFolders = sourceOptions.CollapseSingleItemFolders;
            targetOptions.EnableAdultMetadata = sourceOptions.EnableAdultMetadata;
            targetOptions.ImportCollections = sourceOptions.ImportCollections;
            targetOptions.MinCollectionItems = sourceOptions.MinCollectionItems;
        }

        private static void CopyPlaybackOptions(LibraryOptions sourceOptions, LibraryOptions targetOptions)
        {
            targetOptions.MusicFolderStructure = sourceOptions.MusicFolderStructure;
            targetOptions.MinResumePct = sourceOptions.MinResumePct;
            targetOptions.MaxResumePct = sourceOptions.MaxResumePct;
            targetOptions.MinResumeDurationSeconds = sourceOptions.MinResumeDurationSeconds;
            targetOptions.ThumbnailImagesIntervalSeconds = sourceOptions.ThumbnailImagesIntervalSeconds;
            targetOptions.SampleIgnoreSize = sourceOptions.SampleIgnoreSize;
            targetOptions.DisabledSubtitleFetchers = CloneStringArray(sourceOptions.DisabledSubtitleFetchers);
            targetOptions.SubtitleFetcherOrder = CloneStringArray(sourceOptions.SubtitleFetcherOrder);
            targetOptions.SubtitleDownloadLanguages = CloneStringArray(sourceOptions.SubtitleDownloadLanguages);
        }

        private static void CopyTypeOptions(LibraryOptions sourceOptions, LibraryOptions targetOptions)
        {
            targetOptions.TypeOptions = sourceOptions.TypeOptions.Select(CloneTypeOption).ToArray();
        }

        public static bool IsFileShortcut(string path)
        {
            if (path == null)
            {
                return false;
            }

            var extension = Path.GetExtension(path);

            return string.Equals(extension, ".strm", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Resolves the local path of a .strm shortcut by asking Emby's mount manager. The token is
        /// the caller's own: it used to be hard coded to <see cref="CancellationToken.None"/>, so a
        /// cancelled extraction still waited for the mount (and for the network behind it).
        /// </summary>
        public async Task<string> GetStrmMountPath(string strmPath,
            CancellationToken cancellationToken = default)
        {
            using var mediaMount = await _mediaMountManager.Mount(strmPath, null, cancellationToken)
                .ConfigureAwait(false);

            return StrmUrlHelper.Normalize(mediaMount?.MountedPathInfo?.FullName);
        }

        /// <summary>How long a resolved .strm mount path may be reused by the ffprobe hot path.</summary>
        private static readonly TimeSpan StrmMountPathCacheTtl = TimeSpan.FromMinutes(5);

        /// <summary>Upper bound of the mount path cache; expired entries are dropped past it.</summary>
        private const int StrmMountPathCacheLimit = 256;

        private readonly ConcurrentDictionary<string, (string MountPath, DateTime CachedAt)> _strmMountPathCache =
            new ConcurrentDictionary<string, (string MountPath, DateTime CachedAt)>();

        /// <summary>
        /// Synchronous, cached variant of <see cref="GetStrmMountPath"/> for the ffprobe/ffmpeg
        /// hook, which Emby calls synchronously and therefore cannot await.
        ///
        /// It resolves the mount on the calling thread instead of <c>Task.Run(...).Result</c>, which
        /// blocked the calling thread <em>and</em> occupied a second thread-pool thread for every
        /// single probe, and it answers repeat probes of the same .strm from a short lived cache so
        /// the hot path usually does not call the mount manager at all.
        ///
        /// Emby's ffprobe entry point takes no <see cref="CancellationToken"/>, so this overload is
        /// the one place where the mount cannot be cancelled; the cached hit keeps that window
        /// small. Callers that do own a token use <see cref="GetStrmMountPath"/>.
        /// </summary>
        public string GetStrmMountPathCached(string strmPath)
        {
            if (string.IsNullOrEmpty(strmPath)) return null;

            if (_strmMountPathCache.TryGetValue(strmPath, out var cached) &&
                DateTime.UtcNow - cached.CachedAt < StrmMountPathCacheTtl)
            {
                return cached.MountPath;
            }

            var mountPath = GetStrmMountPath(strmPath, CancellationToken.None).GetAwaiter().GetResult();

            var now = DateTime.UtcNow;

            _strmMountPathCache[strmPath] = (mountPath, now);

            if (_strmMountPathCache.Count > StrmMountPathCacheLimit)
            {
                foreach (var entry in _strmMountPathCache)
                {
                    if (now - entry.Value.CachedAt >= StrmMountPathCacheTtl)
                    {
                        _strmMountPathCache.TryRemove(entry.Key, out _);
                    }
                }
            }

            return mountPath;
        }

        public BaseItem[] GetItemsByIds(long[] itemIds)
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery { ItemIds = itemIds });

            var dict = new Dictionary<long, BaseItem>();

            foreach (var item in items)
            {
                dict[item.InternalId] = item;
            }

            var found = new List<BaseItem>(itemIds.Length);

            foreach (var id in itemIds)
            {
                if (dict.TryGetValue(id, out var item))
                {
                    found.Add(item);
                }
            }

            return found.ToArray();
        }

        public List<CollectionFolder> GetMovieLibraries()
        {
            return GetLibrariesByCollectionType(CollectionType.Movies.ToString());
        }

        public List<CollectionFolder> GetSeriesLibraries()
        {
            return GetLibrariesByCollectionType(CollectionType.TvShows.ToString());
        }

        /// <summary>
        /// Collects the collection folders of one collection type. A folder without an explicit
        /// collection type counts as well: Emby leaves it unset for some libraries.
        /// </summary>
        private List<CollectionFolder> GetLibrariesByCollectionType(string collectionType)
        {
            var query = new InternalItemsQuery { IncludeItemTypes = new[] { nameof(CollectionFolder) } };

            var libraries = new List<CollectionFolder>();

            foreach (var folder in _libraryManager.GetItemList(query))
            {
                if (!(folder is CollectionFolder collectionFolder))
                {
                    continue;
                }

                if (collectionFolder.CollectionType == collectionType ||
                    collectionFolder.CollectionType is null)
                {
                    libraries.Add(collectionFolder);
                }
            }

            return libraries;
        }

        public List<Movie> FetchSplitMovieItems()
        {
            var libraries = GetMovieLibraries();

            if (!libraries.Any()) return new List<Movie>();

            _logger?.Info("MergeMovie - Libraries: " + string.Join(", ", libraries.Select(l => l.Name)));

            var libraryIds = new List<long>();

            foreach (var library in libraries)
            {
                libraryIds.Add(library.InternalId);
            }

            var movieQuery = new InternalItemsQuery
            {
                Recursive = true,
                ParentIds = libraryIds.ToArray(),
                GroupByPresentationUniqueKey = true,
                IncludeItemTypes = new[] { nameof(Movie) }
            };

            var altMovies = new List<Movie>();

            foreach (var movie in _libraryManager.GetItemList(movieQuery))
            {
                if (!(movie is Movie typedMovie))
                {
                    continue;
                }

                if (typedMovie.GetAlternateVersionIds().Count > 0)
                {
                    altMovies.Add(typedMovie);
                }
            }

            return altMovies;
        }

        private const string MovieDbFetcherName = "TheMovieDb";

        public void ApplyNewLibraryMovieDbPreference(CollectionFolder library)
        {
            var internalId = library.InternalId;

            if (internalId == 0) return;

            Task.Run(async () =>
            {
                try
                {
                    // Library options are persisted right after the ItemAdded event is raised.
                    await Task.Delay(500).ConfigureAwait(false);

                    var options = CollectionFolder.GetLibraryOptions(internalId, null, CancellationToken.None);

                    if (options.TypeOptions.Length == 0)
                    {
                        options.TypeOptions =
                            _providerManager.GetDefaultLibraryOptions(options.ContentType).TypeOptions;
                    }

                    var availableTypeOptions = _providerManager.GetLibraryOptionsInfo(options.ContentType).TypeOptions;
                    var changed = false;

                    foreach (var typeOptions in options.TypeOptions)
                    {
                        var available = availableTypeOptions.FirstOrDefault(t =>
                            string.Equals(t.Type, typeOptions.Type, StringComparison.OrdinalIgnoreCase));

                        if (available is null) continue;

                        var metadataFetchers = typeOptions.MetadataFetchers;
                        var metadataFetcherOrder = typeOptions.MetadataFetcherOrder;
                        var imageFetchers = typeOptions.ImageFetchers;
                        var imageFetcherOrder = typeOptions.ImageFetcherOrder;

                        // TheMovieDb takes priority, while other fetchers such as TheTVDB stay enabled as fallback.
                        changed |= PromoteMovieDbFetcher(available.MetadataFetchers, ref metadataFetchers,
                            ref metadataFetcherOrder);
                        changed |= PromoteMovieDbFetcher(available.ImageFetchers, ref imageFetchers,
                            ref imageFetcherOrder);

                        typeOptions.MetadataFetchers = metadataFetchers;
                        typeOptions.MetadataFetcherOrder = metadataFetcherOrder;
                        typeOptions.ImageFetchers = imageFetchers;
                        typeOptions.ImageFetcherOrder = imageFetcherOrder;
                    }

                    if (changed)
                    {
                        CollectionFolder.SaveLibraryOptions(internalId, options);
                        _logger?.Info("New library {0} prefers TheMovieDb for metadata and images", library.Name);
                    }
                }
                catch (Exception e)
                {
                    _logger?.ErrorException("ApplyNewLibraryMovieDbPreference", e);
                }
            });
        }

        private static bool PromoteMovieDbFetcher(LibraryOptionInfo[] supportedFetchers, ref string[] enabledFetchers,
            ref string[] fetcherOrder)
        {
            if (supportedFetchers is null || !supportedFetchers.Any(f =>
                    string.Equals(f.Name, MovieDbFetcherName, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            var newEnabledFetchers = new[] { MovieDbFetcherName }.Concat((enabledFetchers ?? Array.Empty<string>())
                .Where(f => !string.Equals(f, MovieDbFetcherName, StringComparison.OrdinalIgnoreCase))).ToArray();
            var newFetcherOrder = new[] { MovieDbFetcherName }.Concat((fetcherOrder ?? Array.Empty<string>())
                .Where(f => !string.Equals(f, MovieDbFetcherName, StringComparison.OrdinalIgnoreCase))).ToArray();

            var changed = !newEnabledFetchers.SequenceEqual(enabledFetchers ?? Array.Empty<string>()) ||
                          !newFetcherOrder.SequenceEqual(fetcherOrder ?? Array.Empty<string>());

            enabledFetchers = newEnabledFetchers;
            fetcherOrder = newFetcherOrder;

            return changed;
        }

        public void EnsureLibraryEnabledAutomaticSeriesGrouping()
        {
            foreach (var library in _libraryManager.GetVirtualFolders())
            {
                if (!IsSeriesLibrary(library)) continue;

                EnableSeriesGrouping(library);
            }
        }

        private static bool IsSeriesLibrary(VirtualFolderInfo library)
        {
            return library.CollectionType is null ||
                   library.CollectionType == CollectionType.TvShows.ToString();
        }

        private static void EnableSeriesGrouping(VirtualFolderInfo library)
        {
            var options = library.LibraryOptions;

            if (options.EnableAutomaticSeriesGrouping) return;
            if (!long.TryParse(library.ItemId, out var itemId)) return;

            options.EnableAutomaticSeriesGrouping = true;
            CollectionFolder.SaveLibraryOptions(itemId, options);
        }

        private FileSystemMetadata[] GetRelatedPaths(string basename, string folder)
        {
            var extensions = new List<string>
            {
                ".nfo",
                ".xml",
                ".srt",
                ".vtt",
                ".sub",
                ".idx",
                ".txt",
                ".edl",
                ".bif",
                ".smi",
                ".ttml",
                ".ass",
                ".json"
            };

            extensions.AddRange(BaseItem.SupportedImageExtensions);

            var candidates = _fileSystem.GetFiles(folder, extensions.ToArray(), false, false);
            var related = new List<FileSystemMetadata>();

            foreach (var candidate in candidates)
            {
                if (string.IsNullOrEmpty(candidate.FullName))
                {
                    continue;
                }

                var name = Path.GetFileNameWithoutExtension(candidate.FullName);

                if (name.StartsWith(basename, StringComparison.OrdinalIgnoreCase))
                {
                    related.Add(candidate);
                }
            }

            return related.ToArray();
        }

        public FileSystemMetadata[] GetDeletePaths(BaseItem item)
        {
            var basename = item.FileNameWithoutExtension;
            var folder = _fileSystem.GetDirectoryName(item.Path);
            var relatedFiles = GetRelatedPaths(basename, folder);

            var deletePaths = new List<FileSystemMetadata> { RootMetadata(item) };

            deletePaths.AddRange(relatedFiles);

            return deletePaths.ToArray();
        }

        public async Task RefreshEpisodeMetadata(Episode taskItem, CancellationToken cancellationToken)
        {
            await RefreshItemMetadata(taskItem, cancellationToken).ConfigureAwait(false);
        }

        public async Task RefreshMovieMetadata(Movie taskItem, CancellationToken cancellationToken)
        {
            var mode = Plugin.MetadataApi.GetMovieMetadataRefreshMode();
            if (mode == MovieMetadataRefreshMode.MissingFieldsOnly &&
                !Plugin.MetadataApi.MovieMetadataNeedsRefresh(taskItem))
            {
                _logger?.Info("MovieMetadataRefresh - Skipped complete item: " + taskItem.Name);

                if (Plugin.IntroDbApi != null)
                {
                    await Plugin.IntroDbApi.ApplyToMovieAsync(taskItem, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            await RefreshItemMetadata(taskItem, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Full metadata refresh for a single item, shared by the episode and movie refresh paths.
        /// Only the library options are adjusted: a type without any metadata or image fetcher
        /// (common in libraries that were trimmed down for fast scanning) falls back to TMDB so
        /// that the refresh can actually produce metadata.
        /// </summary>
        public async Task RefreshItemMetadata(BaseItem taskItem, CancellationToken cancellationToken)
        {
            var collectionFolders = (BaseItem[])_libraryManager.GetCollectionFolders(taskItem);
            var libraryOptions = _libraryManager.GetLibraryOptions(taskItem);
            var dummyLibraryOptions = CopyLibraryOptions(libraryOptions);
            var typeName = taskItem.GetType().Name;

            foreach (var typeOption in dummyLibraryOptions.TypeOptions)
            {
                if (typeOption.Type != typeName)
                {
                    continue;
                }

                EnsureTmdbFallback(typeOption);
                break;
            }

            var refreshOptions = Plugin.MetadataApi.GetMetadataFullRefreshOptions();

            var refresh = _providerManager.RefreshSingleItem(taskItem, refreshOptions, collectionFolders,
                dummyLibraryOptions, cancellationToken);

            await refresh.ConfigureAwait(false);
        }

        /// <summary>The fetcher name Emby uses for TMDB.</summary>
        private const string TmdbFetcherName = "TheMovieDb";

        /// <summary>The entry for the item itself, next to the files that belong to it.</summary>
        private static FileSystemMetadata RootMetadata(BaseItem item)
        {
            return new FileSystemMetadata { FullName = item.Path, IsDirectory = item.IsFolder };
        }

        /// <summary>
        /// Gives a trimmed down type option the TMDB fetcher back, so that a refresh of that type
        /// can still produce metadata and images.
        /// </summary>
        private static void EnsureTmdbFallback(TypeOptions typeOption)
        {
            if (typeOption.MetadataFetchers.Length == 0)
            {
                typeOption.MetadataFetchers = new[] { TmdbFetcherName };
            }

            if (typeOption.ImageFetchers.Length == 0)
            {
                typeOption.ImageFetchers = new[] { TmdbFetcherName };
            }
        }

        /// <summary>
        /// Conditions shared by the episode and movie refresh rules. All of them apply to movies
        /// too; only the default episode name rule is episode specific.
        /// </summary>
        private static bool HasRefreshCondition(BaseItem item, HashSet<EpisodeRefreshOption> refreshOptions,
            bool isEpisode)
        {
            var overview = item.Overview;
            var primaryImageInfo = item.GetImageInfo(ImageType.Primary, 0);
            var dimensionsMatch = item.Width > 0 && item.Height > 0 && item.Width == primaryImageInfo?.Width &&
                                  item.Height == primaryImageInfo?.Height;

            var needsImage = refreshOptions.Contains(EpisodeRefreshOption.NoImage) && primaryImageInfo is null;
            var needsChineseOverview = refreshOptions.Contains(EpisodeRefreshOption.NonChineseOverview) &&
                                       !IsChinese(overview);
            var needsChineseName = isEpisode &&
                                    refreshOptions.Contains(EpisodeRefreshOption.DefaultEpisodeName) &&
                                    IsDefaultChineseEpisodeName(item.Name);
            var needsCapturedImage = refreshOptions.Contains(EpisodeRefreshOption.ReplaceCapturedImage) &&
                                     dimensionsMatch;

            return string.IsNullOrWhiteSpace(overview) || needsImage || needsChineseOverview || needsChineseName ||
                   needsCapturedImage;
        }

        /// <summary>True when the series carries a TMDB, IMDB or TVDB id.</summary>
        private static bool HasSeriesProviderIds(Series series)
        {
            if (series == null)
            {
                return false;
            }

            return series.HasProviderId(MetadataProviders.Tmdb) ||
                   series.HasProviderId(MetadataProviders.Imdb) ||
                   series.HasProviderId(MetadataProviders.Tvdb);
        }

        private bool EpisodeNeedsRefresh(Episode item, DateTimeOffset lookBackTime,
            HashSet<EpisodeRefreshOption> episodeRefreshOptions, bool includeNoPrem)
        {
            var hasProviderIds = HasSeriesProviderIds(item.Series);

            return HasRefreshCondition(item, episodeRefreshOptions, true) && hasProviderIds &&
                   IsPremiereDateInScope(item, lookBackTime, includeNoPrem);
        }

        private static bool MovieNeedsRefresh(Movie item, DateTimeOffset lookBackTime,
            HashSet<EpisodeRefreshOption> movieRefreshOptions, bool includeNoDate)
        {
            var hasProviderIds = item.HasProviderId(MetadataProviders.Tmdb) ||
                                 item.HasProviderId(MetadataProviders.Imdb) ||
                                 item.HasProviderId(MetadataProviders.Tvdb);

            return HasRefreshCondition(item, movieRefreshOptions, false) && hasProviderIds &&
                   IsDateCreatedInScope(item, lookBackTime, includeNoDate);
        }

        /// <summary>
        /// Movies are scoped by when they entered the library. Their release date is usually far
        /// beyond any lookback window, so it would exclude nearly every movie.
        /// </summary>
        private static bool IsDateCreatedInScope(BaseItem item, DateTimeOffset lookBackTime, bool includeNoDate)
        {
            var dateCreated = item.DateCreated;

            if (dateCreated == DateTimeOffset.MinValue) return includeNoDate;

            return dateCreated > lookBackTime;
        }

        public List<Episode> FetchEpisodeRefreshTaskItems()
        {
            var lookBackDays = Plugin.Instance.GetPluginOptions().MetadataEnhanceOptions.EpisodeRefreshLookbackDays;
            _logger?.Info("EpisodeRefresh - Lookback days: " + lookBackDays);
            var lookBackTime = DateTimeOffset.UtcNow.AddDays(-lookBackDays);

            var episodeRefreshOptions = GetEpisodeRefreshOptions();

            var episodeIds = GetItemIds(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Episode) }, HasIndexNumber = true, IsLocked = false
            });

            var itemsToRefresh = CollectNeeded<Episode>(episodeIds,
                episode => EpisodeNeedsRefresh(episode, lookBackTime, episodeRefreshOptions, true));

            itemsToRefresh = itemsToRefresh.OrderByDescending(GetPremiereDateOrDefault).ToList();

            _logger?.Info("EpisodeRefresh - Number of items: " + itemsToRefresh.Count);

            return itemsToRefresh;
        }

        /// <summary>
        /// Movies matching the same rules as episodes. Items are scoped by the date they were
        /// added to the library, using the episode lookback days.
        /// </summary>
        /// <summary>
        /// Batch 11: movies targeted by the mode-based metadata refresh task.
        /// </summary>
        public List<Movie> FetchMovieMetadataRefreshTaskItems()
        {
            var mode = Plugin.MetadataApi.GetMovieMetadataRefreshMode();
            _logger?.Info("MovieMetadataRefresh - Mode: " + mode);

            var movieIds = GetItemIds(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Movie) }, IsVirtualItem = false, IsLocked = false
            });

            var itemsToRefresh = CollectNeeded<Movie>(movieIds,
                movie => Plugin.MetadataApi.MovieMetadataNeedsRefresh(movie));

            itemsToRefresh = itemsToRefresh.OrderByDescending(m => m.DateCreated).ToList();

            _logger?.Info("MovieMetadataRefresh - Number of items: " + itemsToRefresh.Count);

            return itemsToRefresh;
        }

        public List<Movie> FetchMovieRefreshTaskItems()
        {
            if (!Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.MovieRefreshOptions.EnableMovieRefresh)
            {
                _logger?.Info("MovieRefresh - Disabled");
                return new List<Movie>();
            }

            var lookBackDays = Plugin.Instance.GetPluginOptions().MetadataEnhanceOptions.EpisodeRefreshLookbackDays;
            _logger?.Info("MovieRefresh - Lookback days: " + lookBackDays);
            var lookBackTime = DateTimeOffset.UtcNow.AddDays(-lookBackDays);

            var movieRefreshOptions = GetEpisodeRefreshOptions();

            var movieIds = GetItemIds(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Movie) }, IsLocked = false
            });

            var missingFieldsOnly =
                Plugin.MetadataApi.GetMovieMetadataRefreshMode() == MovieMetadataRefreshMode.MissingFieldsOnly;
            var itemsToRefresh = CollectNeeded<Movie>(movieIds, movie =>
                (!missingFieldsOnly || Plugin.MetadataApi.MovieMetadataNeedsRefresh(movie)) &&
                MovieNeedsRefresh(movie, lookBackTime, movieRefreshOptions, true));

            itemsToRefresh = itemsToRefresh.OrderByDescending(m => m.DateCreated).ToList();

            _logger?.Info("MovieRefresh - Number of items: " + itemsToRefresh.Count);

            return itemsToRefresh;
        }

        public List<BaseItem> FetchEpisodeRefreshQueueItems(List<BaseItem> items)
        {
            const int lookBackDays = 90;
            _logger?.Info("EpisodeRefresh - Lookback days: " + lookBackDays);
            var lookBackTime = DateTimeOffset.UtcNow.AddDays(-lookBackDays);

            var episodeRefreshOptions = GetEpisodeRefreshOptions();

            var itemsToRefresh = new List<BaseItem>();

            // Movies take part in the same catch-up; they are scoped by the date added because
            // their release date is rarely inside the window.
            itemsToRefresh.AddRange(items.OfType<Movie>()
                .Where(m => MovieNeedsRefresh(m, lookBackTime, episodeRefreshOptions, false)));

            foreach (var group in items.OfType<Episode>().GroupBy(i => i.Season))
            {
                itemsToRefresh.AddRange(
                    LoadOtherSeasonEpisodes(group.Key, group, lookBackTime, episodeRefreshOptions));
            }

            _logger?.Info("EpisodeRefresh - Number of items: " + itemsToRefresh.Count);

            return itemsToRefresh;
        }

        /// <summary>
        /// The other episodes of a season that the catch-up should refresh. The episodes that
        /// are already in the queue are excluded because the caller evaluated them itself.
        /// </summary>
        private IEnumerable<Episode> LoadOtherSeasonEpisodes(Season season, IEnumerable<Episode> queued,
            DateTimeOffset lookBackTime, HashSet<EpisodeRefreshOption> episodeRefreshOptions)
        {
            var excludedIds = queued.Select(e => e.InternalId).ToArray();

            var seasonEpisodes = season.GetEpisodes(new InternalItemsQuery
            {
                ExcludeItemIds = excludedIds,
                IncludeItemTypes = new[] { nameof(Episode) },
                HasIndexNumber = true,
                IsLocked = false,
                OrderBy = new (string, SortOrder)[] { (ItemSortBy.IndexNumber, SortOrder.Ascending) }
            });

            return seasonEpisodes.Items.OfType<Episode>()
                .Where(e => EpisodeNeedsRefresh(e, lookBackTime, episodeRefreshOptions, false));
        }

        private HashSet<EpisodeRefreshOption> GetEpisodeRefreshOptions()
        {
            var scope = Plugin.Instance.GetPluginOptions().MetadataEnhanceOptions.EpisodeRefreshScope;
            _logger?.Info("EpisodeRefresh - Scope: " + scope);

            var selected = new HashSet<EpisodeRefreshOption>();

            foreach (EpisodeRefreshOption option in Enum.GetValues(typeof(EpisodeRefreshOption)))
            {
                if (scope?.Contains(option.ToString(), StringComparison.OrdinalIgnoreCase) is true)
                {
                    selected.Add(option);
                }
            }

            return selected;
        }
    }
}
