using MediaBrowser.Controller.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using StrmAssistant.Common;
using StrmAssistant.Web.Api;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace StrmAssistant.Web.Service
{
    public class LibraryService : AuthorizedApiService
    {
        /// <summary>The plugin log, independent of the per-request logger of the base service.</summary>
        private ILogger PluginLog => Plugin.Instance?.Logger;

        /// <summary>Name similarity above which two episodes are treated as the same episode.</summary>
        private const double SimilarEpisodeThreshold = 0.92;

        private readonly ILibraryManager _libraryManager;
        private readonly IFileSystem _fileSystem;
        private readonly IItemRepository _itemRepository;

        public LibraryService(ILibraryManager libraryManager, IItemRepository itemRepository, IFileSystem fileSystem)
        {
            _libraryManager = libraryManager;
            _itemRepository = itemRepository;
            _fileSystem = fileSystem;
        }

        /// <summary>The item the request points at, resolved through the shared id resolver.</summary>
        private BaseItem ResolveRequestItem(string requestId, string action)
        {
            return ItemIdResolver.TryGet(_libraryManager, requestId, action);
        }

        public object Any(DeleteVersion request)
        {
            // Administrator only. The check runs before the item is resolved so that a refused
            // request cannot delete a file, an item or a metadata folder.
            var decision = RequireAdministrator("DeleteVersion", out var user);

            if (decision != RequestAuthorization.AccessDecision.Allowed)
            {
                return new DeleteVersionResponse { Message = Refuse("DeleteVersion", decision) };
            }

            var item = ResolveRequestItem(request?.Id, "DeleteVersion");

            if (!IsDeletableVersion(item))
            {
                return new DeleteVersionResponse { Message = "该条目没有可删除的版本。" };
            }

            if (!CanDeleteItem(item, user))
            {
                return new DeleteVersionResponse { Message = "没有权限删除该条目。" };
            }

            var deleteItems = new List<BaseItem>();

            if (item is Episode episode && request.DeleteParent)
            {
                deleteItems.AddRange(GetSeasonEpisodesSameVersion(episode));
            }
            else
            {
                deleteItems.Add(item);
            }

            foreach (var deleteItem in deleteItems)
            {
                if (!TryDeleteFiles(deleteItem)) continue;

                _itemRepository.DeleteItems(new[] { deleteItem });

                DeleteMetadataFolder(item);
            }

            return new DeleteVersionResponse { Success = true };
        }

        /// <summary>True for a movie or episode that has a file behind one of its versions.</summary>
        private static bool IsDeletableVersion(BaseItem item)
        {
            if (!(item is Video video)) return false;

            if (!(video is Movie || video is Episode)) return false;

            if (!video.IsFileProtocol) return false;

            return video.GetAlternateVersionIds().Count > 0;
        }

        /// <summary>
        /// True when the user may delete the item. Without a known identity the answer is no:
        /// falling back to the item's own flag would let an unidentified request delete files.
        /// </summary>
        private bool CanDeleteItem(BaseItem item, User user)
        {
            if (user is null) return false;

            var collectionFolders = _libraryManager.GetCollectionFolders(item);

            return item.CanDelete(user, collectionFolders);
        }

        /// <summary>Deletes the files of one version and reports whether that worked.</summary>
        private bool TryDeleteFiles(BaseItem deleteItem)
        {
            var proceedToDelete = true;
            var deletePaths = Plugin.LibraryApi.GetDeletePaths(deleteItem);

            foreach (var path in deletePaths)
            {
                if (path.IsDirectory) continue;

                try
                {
                    PluginLog?.Info("DeleteVersion - Attempting to delete file: " + path.FullName);
                    _fileSystem.DeleteFile(path.FullName, true);
                }
                catch (Exception e)
                {
                    if (e is IOException || e is UnauthorizedAccessException)
                    {
                        proceedToDelete = false;
                        PluginLog?.ErrorException("DeleteVersion - Failed to delete file: " + path.FullName, e);
                    }
                }
            }

            return proceedToDelete;
        }

        /// <summary>Removes the metadata folder of the item; failures do not stop the deletion.</summary>
        private void DeleteMetadataFolder(BaseItem item)
        {
            try
            {
                _fileSystem.DeleteDirectory(item.GetInternalMetadataPath(), true, true);
            }
            catch (Exception ex)
            {
                // Metadata folder cleanup is best effort; keep the reason visible.
                Plugin.Instance.Logger.Debug("DeleteVersion - Metadata folder cleanup failed: " +
                                             ex.Message + Environment.NewLine + ex.StackTrace);
            }
        }

        public object Any(SplitMultiVersion request)
        {
            // Administrator only. The guard runs before the state of the feature is read, so
            // a refused request gets the refusal and nothing else: it cannot tell whether
            // the split of the multiple versions is switched on.
            var decision = RequireAdministrator("SplitMultiVersion", out _);

            var gate = AdminOnlyGate.Evaluate(decision,
                () => Plugin.Instance?.GetPluginOptions()?.ExperienceEnhanceOptions?.MergeMultiVersion == true);

            if (AdminOnlyGate.IsRefusal(gate))
            {
                return new SplitMultiVersionResponse
                {
                    Message = Refuse("SplitMultiVersion", AdminOnlyGate.ToDecision(gate))
                };
            }

            if (gate == AdminOnlyGate.Outcome.FeatureDisabled)
            {
                return new SplitMultiVersionResponse { Message = "未启用拆分多版本。" };
            }

            var item = ItemIdResolver.TryGet(_libraryManager, request?.Id, "SplitMultiVersion");

            if (!(item is Movie movie) || !(movie is Video video))
            {
                return new SplitMultiVersionResponse { Message = "找不到该影片。" };
            }

            var alternateVersionIds = video.GetAlternateVersionIds();

            if (alternateVersionIds.Count == 0)
            {
                return new SplitMultiVersionResponse { Message = "该影片没有多个版本。" };
            }

            var versions = CollectVersions(movie, alternateVersionIds);

            PluginLog?.Info("SplitMultiVersion - Splitting group: " +
                          string.Join(", ", versions.Select(v => v.Name ?? v.InternalId.ToString())));

            // Emby's SplitItems only resets PresentationUniqueKey on every version and saves the
            // items. Nothing is moved or deleted, which is exactly what a strm library needs:
            // each version keeps its own strm file and metadata and becomes a separate entry.
            _libraryManager.SplitItems(movie);

            foreach (var version in versions)
            {
                PluginLog?.Info($"SplitMultiVersion - Movie split: {version.Name} - {version.Path}");
            }

            return new SplitMultiVersionResponse { Success = true };
        }

        /// <summary>Every version of the movie, the movie itself first.</summary>
        private List<BaseItem> CollectVersions(Movie movie, IEnumerable<long> alternateVersionIds)
        {
            var ids = new[] { movie.InternalId }.Concat(alternateVersionIds);

            return ids
                .Select(id => _libraryManager.GetItemById(id))
                .Where(i => i != null)
                .ToList();
        }

        private List<BaseItem> GetSeasonEpisodesSameVersion(Episode episode)
        {
            var parent = episode.Parent;
            var season = episode.Season;

            if (parent is null || season is null)
            {
                // Without a resolvable season structure, fall back to the target episode alone.
                return new List<BaseItem> { episode };
            }

            var seasonFolderChildren = parent.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { nameof(Episode) },
                    Recursive = false,
                    GroupByPresentationUniqueKey = false,
                })
                .ToList();

            var seasonEpisodesCount = season.GetEpisodeIds(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { nameof(Episode) }, GroupByPresentationUniqueKey = true
                })
                .Length;

            if (seasonFolderChildren.Count == seasonEpisodesCount)
            {
                return seasonFolderChildren;
            }

            return FindSimilarEpisodes(episode, season);
        }

        /// <summary>
        /// The season folder and the season do not hold the same episodes, so the episodes of
        /// the same file name are picked by comparing their cleaned names.
        /// </summary>
        private static List<BaseItem> FindSimilarEpisodes(Episode episode, Season season)
        {
            var targetCleaned = LanguageUtility.CleanEpisodeName(episode.FileNameWithoutExtension);

            var allEpisodes = season
                .GetEpisodes(new InternalItemsQuery
                {
                    GroupByPresentationUniqueKey = false, EnableTotalRecordCount = false
                })
                .Items.ToList();

            var similarEpisodes = new List<BaseItem>();

            foreach (var ep in allEpisodes)
            {
                var cleanedName = LanguageUtility.CleanEpisodeName(ep.FileNameWithoutExtension);
                var similarity = CommonUtility.LevenshteinDistance(targetCleaned, cleanedName);

                if (similarity > SimilarEpisodeThreshold)
                {
                    similarEpisodes.Add(ep);
                }
            }

            return similarEpisodes;
        }
    }
}
