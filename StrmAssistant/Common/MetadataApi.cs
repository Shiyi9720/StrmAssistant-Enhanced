using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using StrmAssistant.Options;
using StrmAssistant.Provider;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using static StrmAssistant.Common.LanguageUtility;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Everything the plugin needs to talk to MovieDb and to ask Emby for a metadata refresh.
    /// </summary>
    public class MetadataApi
    {
        /// <summary>The languages the server knows under a different name than MovieDb.</summary>
        private static readonly Dictionary<string, string> ServerLanguageAliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "pt", "pt-br" },
                { "por", "pt" },
                { "zhtw", "zh-tw" },
                { "zho", "zh-hk" }
            };

        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IServerConfigurationManager _configurationManager;
        private readonly ILocalizationManager _localizationManager;
        private readonly IFileSystem _fileSystem;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly IHttpClient _httpClient;

        private static readonly LruCache LruCache = new LruCache(20);
        private static long _lastRequestTicks;

        public const int RequestIntervalMs = 100;
        public static readonly TimeSpan DefaultCacheTime = TimeSpan.FromHours(6.0);

        private ISeriesMetadataProvider _movieDbSeriesProvider;

        public MetadataApi(ILibraryManager libraryManager, IFileSystem fileSystem,
            IServerConfigurationManager configurationManager, ILocalizationManager localizationManager,
            IJsonSerializer jsonSerializer, IHttpClient httpClient)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _configurationManager = configurationManager;
            _localizationManager = localizationManager;
            _fileSystem = fileSystem;
            _jsonSerializer = jsonSerializer;
            _httpClient = ProxyApi.Wrap(httpClient);
        }

        public MetadataRefreshOptions GetMetadataFullRefreshOptions()
        {
            return BuildRefreshOptions(MetadataRefreshMode.FullRefresh, true, true);
        }

        public MetadataRefreshOptions GetMetadataValidationRefreshOptions()
        {
            return BuildRefreshOptions(MetadataRefreshMode.ValidationOnly, false, false);
        }

        /// <summary>
        /// Refresh options for an existing movie. FullRefresh keeps the historical behaviour;
        /// the two narrower modes leave replace-all disabled so that provider data only fills
        /// values Emby does not already have.
        /// </summary>
        public MetadataRefreshOptions GetMovieMetadataRefreshOptions()
        {
            var mode = GetMovieMetadataRefreshMode();

            if (mode == MovieMetadataRefreshMode.FullRefresh)
            {
                return GetMetadataFullRefreshOptions();
            }

            return BuildRefreshOptions(MetadataRefreshMode.FullRefresh, false, false);
        }

        public MovieMetadataRefreshMode GetMovieMetadataRefreshMode()
        {
            return Plugin.Instance?.GetPluginOptions()?.MetadataEnhanceOptions?.MovieRefreshMode ??
                   MovieMetadataRefreshMode.FullRefresh;
        }

        /// <summary>
        /// Missing-fields mode only processes movies that still lack one of the core fields a
        /// MovieDb refresh can fill. The other modes always process the item.
        /// </summary>
        public bool MovieMetadataNeedsRefresh(Movie movie)
        {
            if (movie is null) return false;

            if (GetMovieMetadataRefreshMode() != MovieMetadataRefreshMode.MissingFieldsOnly) return true;

            var missingOverview = string.IsNullOrWhiteSpace(movie.Overview);
            var missingPoster = movie.GetImageInfo(ImageType.Primary, 0) is null;
            var missingGenres = movie.Genres is null || movie.Genres.Length == 0;
            var missingYear = !movie.ProductionYear.HasValue;
            var missingProviderId = !movie.HasProviderId(MetadataProviders.Tmdb) &&
                                    !movie.HasProviderId(MetadataProviders.Imdb);

            return missingOverview || missingPoster || missingGenres || missingYear || missingProviderId;
        }

        public string GetPreferredMetadataLanguage(BaseItem item)
        {
            var libraryOptions = _libraryManager.GetLibraryOptions(item);

            var fallbacks = new List<Func<string>>
            {
                () => item.PreferredMetadataLanguage,
                () => FirstNonEmptyParentLanguage(item),
                () => libraryOptions.PreferredMetadataLanguage
            };

            foreach (var fallback in fallbacks)
            {
                var value = fallback();
                if (!string.IsNullOrEmpty(value)) return value;
            }

            return ServerPreferredLanguage;
        }

        /// <summary>The preferred metadata language of the closest parent that has one.</summary>
        private static string FirstNonEmptyParentLanguage(BaseItem item)
        {
            foreach (var parent in item.GetParents())
            {
                var language = parent.PreferredMetadataLanguage;

                if (!string.IsNullOrEmpty(language))
                {
                    return language;
                }
            }

            return null;
        }

        public string GetServerPreferredMetadataLanguage()
        {
            return ServerPreferredLanguage;
        }

        /// <summary>The language the server itself is configured for.</summary>
        private string ServerPreferredLanguage => _configurationManager.Configuration.PreferredMetadataLanguage;

        public async Task<MetadataResult<Person>> GetPersonMetadataFromMovieDb(Person item,
            string preferredMetadataLanguage, IDirectoryService directoryService,
            CancellationToken cancellationToken)
        {
            var lookupInfo = PreparePersonLookupInfo(item, preferredMetadataLanguage);

            if (GetMovieDbPersonProvider() is IRemoteMetadataProvider<Person, PersonLookupInfo> provider)
            {
                // ApplicationHost exports can be transient, so the instance resolved here may not
                // be the one wrapped at startup. Patch it before it makes its request.
                MovieDbApi.EnsureProviderPatched(provider);

                return await GetMetadataFromProvider(provider, directoryService, lookupInfo, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await Task.FromResult(new MetadataResult<Person>()).ConfigureAwait(false);
        }

        /// <summary>
        /// Builds the lookup info of a person and pins the metadata language that the request
        /// should use.
        /// </summary>
        private PersonLookupInfo PreparePersonLookupInfo(Person item, string preferredMetadataLanguage)
        {
            var libraryOptions = _libraryManager.GetLibraryOptions(item);

            var lookupInfo = ((IHasLookupInfo<PersonLookupInfo>)item).GetLookupInfo(libraryOptions);

            lookupInfo.MetadataLanguage = preferredMetadataLanguage;

            return lookupInfo;
        }

        public string ProcessPersonInfo(string input, bool clean)
        {
            var result = input;

            if (IsChinese(result))
            {
                result = ConvertTraditionalToSimplified(result);
            }

            if (clean)
            {
                result = CleanPersonName(result);
            }

            return result;
        }

        public string GetCollectionOriginalLanguage(BoxSet collection)
        {
            var query = new InternalItemsQuery { CollectionIds = new[] { collection.InternalId } };

            var children = _libraryManager.GetItemList(query);

            var titles = children.Select(c => c.OriginalTitle);

            return GetLanguageByTitle(string.Join("|", titles));
        }

        public string ConvertToServerLanguage(string language)
        {
            if (language != null && ServerLanguageAliases.TryGetValue(language, out var alias))
            {
                return alias;
            }

            var languageInfo = _localizationManager.FindLanguageInfo(language.AsSpan());

            if (languageInfo == null)
            {
                return language;
            }

            return languageInfo.TwoLetterISOLanguageName;
        }

        public void UpdateSeriesPeople(Series series)
        {
            if (!series.ProviderIds.ContainsKey("Tmdb"))
            {
                return;
            }

            var peopleLists = CollectSeasonPeople(series);
            var seriesPeople = _libraryManager.GetItemPeople(series);

            peopleLists.Add(seriesPeople);

            _libraryManager.UpdatePeople(series, MergePeople(peopleLists));
        }

        public async Task<T> GetMovieDbResponse<T>(string url, string cacheKey, string cachePath,
            CancellationToken cancellationToken) where T : class
        {
            var cached = TryGetFromCache<T>(cacheKey, cachePath);

            if (cached != null)
            {
                return cached;
            }

            await WaitForRequestSlot().ConfigureAwait(false);

            _lastRequestTicks = DateTimeOffset.UtcNow.Ticks;

            try
            {
                using var response = await _httpClient.SendAsync(NewRequestOptions(url, cancellationToken), "GET")
                    .ConfigureAwait(false);

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    _logger?.Debug("Failed to get MovieDb response - " + response.StatusCode);
                    return null;
                }

                await using var contentStream = response.Content;
                var payload = _jsonSerializer.DeserializeFromStream<T>(contentStream);

                if (payload == null)
                {
                    return null;
                }

                AddOrUpdateCache(payload, cacheKey, cachePath);

                return payload;
            }
            catch (Exception e)
            {
                _logger?.Debug("Failed to get MovieDb response - " + e.Message);
                return null;
            }
        }

        public async Task<T> GetMovieDbResponse<T>(string url, CancellationToken cancellationToken) where T : class
        {
            // No cache keys: the caller manages caching itself.
            Task<T> pending = GetMovieDbResponse<T>(url, null, null, cancellationToken);

            return await pending;
        }

        public T TryGetFromCache<T>(string cacheKey, string cachePath) where T : class
        {
            if (string.IsNullOrEmpty(cacheKey) || string.IsNullOrEmpty(cachePath))
            {
                return null;
            }

            if (LruCache.TryGetFromCache(cacheKey, out T cached))
            {
                return cached;
            }

            var cacheFile = _fileSystem.GetFileSystemInfo(cachePath);

            if (!cacheFile.Exists)
            {
                return null;
            }

            var age = DateTimeOffset.UtcNow - _fileSystem.GetLastWriteTimeUtc(cacheFile);

            if (age > DefaultCacheTime)
            {
                return null;
            }

            var fromDisk = _jsonSerializer.DeserializeFromFile<T>(cachePath);
            LruCache.AddOrUpdateCache(cacheKey, fromDisk);

            return fromDisk;
        }

        public void AddOrUpdateCache<T>(T result, string cacheKey, string cachePath)
        {
            if (result is null) return;
            if (string.IsNullOrEmpty(cacheKey)) return;
            if (string.IsNullOrEmpty(cachePath)) return;

            var cacheDirectory = _fileSystem.GetDirectoryName(cachePath);

            _fileSystem.CreateDirectory(cacheDirectory);
            _jsonSerializer.SerializeToFile(result, cachePath);
            LruCache.AddOrUpdateCache(cacheKey, result);
        }

        /// <summary>
        /// The plugin-side MovieDb series provider used by the "view missing episodes" feature.
        /// It reuses the plugin's mirror-aware TMDB client and cache.
        /// </summary>
        public ISeriesMetadataProvider GetMovieDbSeriesProvider()
        {
            return _movieDbSeriesProvider ?? (_movieDbSeriesProvider = new MovieDbSeriesProvider());
        }

        public static string BuildMovieDbApiUrl(string endpoint, string language)
        {
            var apiRoot = MovieDbApi.GetEffectiveApiRoot().TrimEnd('/');
            var apiKey = MovieDbApi.GetEffectiveApiKey();

            var url = apiRoot + "/3/" + endpoint + "?api_key=" + Uri.EscapeDataString(apiKey ?? string.Empty);

            if (!string.IsNullOrEmpty(language))
            {
                url += "&language=" + Uri.EscapeDataString(language);
            }

            return url;
        }

        /// <summary>
        /// Loads the complete TMDB episode list of a series (all seasons) with a six-hour disk
        /// cache. Returns null when nothing could be fetched, so callers keep Emby's native
        /// behaviour instead of showing an empty list.
        /// </summary>
        public async Task<SeriesResponseInfo> GetSeriesAllEpisodes(string tmdbId, string language,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(tmdbId)) return null;

            var cacheKey = "tmdb_all_episodes_" + tmdbId + "_" + language;
            var cachePath = BuildSeriesCachePath(tmdbId, language);

            var seriesInfoResponse = TryGetFromCache<SeriesResponseInfo>(cacheKey, cachePath);

            if (seriesInfoResponse != null)
            {
                return seriesInfoResponse;
            }

            var seriesUrl = BuildMovieDbApiUrl("tv/" + tmdbId, language);
            seriesInfoResponse = await GetMovieDbResponse<SeriesResponseInfo>(seriesUrl, cancellationToken)
                .ConfigureAwait(false);

            if (seriesInfoResponse?.seasons is null) return null;

            var seasonResults = await FetchSeasonResponses(seriesInfoResponse.seasons, tmdbId, language,
                cancellationToken).ConfigureAwait(false);

            if (seasonResults is null) return null;

            seriesInfoResponse.seasons = seasonResults;

            if (seriesInfoResponse.seasons.All(season => season?.episodes is null || !season.episodes.Any()))
            {
                return null;
            }

            AddOrUpdateCache(seriesInfoResponse, cacheKey, cachePath);

            return seriesInfoResponse;
        }

        public Series GetSeriesByPath(string path)
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery { Path = path });

            var match = items.FirstOrDefault(item => item is Episode || item is Season || item is Series);

            switch (match)
            {
                case Episode episode:
                    return episode.Series;
                case Season season:
                    return season.Series;
                case Series series:
                    return series;
                default:
                    return null;
            }
        }

        /// <summary>Refresh options with the given mode and replace-all switches.</summary>
        private MetadataRefreshOptions BuildRefreshOptions(MetadataRefreshMode mode, bool replaceMetadata,
            bool replaceImages)
        {
            return new MetadataRefreshOptions(new DirectoryService(_logger, _fileSystem))
            {
                EnableRemoteContentProbe = false,
                MetadataRefreshMode = mode,
                ReplaceAllMetadata = replaceMetadata,
                ImageRefreshMode = mode,
                ReplaceAllImages = replaceImages,
                EnableThumbnailImageExtraction = false,
                EnableSubtitleDownloading = false
            };
        }

        private IMetadataProvider GetMovieDbPersonProvider()
        {
            return Plugin.Instance.ApplicationHost.GetExports<IMetadataProvider>()
                .FirstOrDefault(provider => provider.GetType().Name == "MovieDbPersonProvider");
        }

        private Task<MetadataResult<TItemType>> GetMetadataFromProvider<TItemType, TIdType>(
            IRemoteMetadataProvider<TItemType, TIdType> provider, IDirectoryService directoryService, TIdType id,
            CancellationToken cancellationToken) where TItemType : BaseItem, IHasLookupInfo<TIdType>, new()
            where TIdType : ItemLookupInfo, new()
        {
            var providerWithOptions = provider as IRemoteMetadataProviderWithOptions<TItemType, TIdType>;

            if (providerWithOptions == null)
            {
                return provider.GetMetadata(id, cancellationToken);
            }

            var options = BuildFetchOptions(id, directoryService);
            var result = providerWithOptions.GetMetadata(options, cancellationToken);

            return result;
        }

        /// <summary>The fetch options of a remote metadata request.</summary>
        private static RemoteMetadataFetchOptions<TIdType> BuildFetchOptions<TIdType>(
            TIdType id, IDirectoryService directoryService) where TIdType : ItemLookupInfo, new()
        {
            var options = new RemoteMetadataFetchOptions<TIdType>();

            options.SearchInfo = id;
            options.DirectoryService = directoryService;

            return options;
        }

        /// <summary>The people of every season of a series, in season order.</summary>
        private List<List<PersonInfo>> CollectSeasonPeople(Series series)
        {
            var seasonQuery = new InternalItemsQuery
            {
                IncludeItemTypes = new[] { nameof(Season) },
                ParentWithPresentationUniqueKeyFromItemId = series.InternalId,
                MinIndexNumber = 1,
                OrderBy = new (string, SortOrder)[] { (ItemSortBy.IndexNumber, SortOrder.Ascending) }
            };

            var seasons = _libraryManager.GetItemList(seasonQuery);

            return seasons.Select(s => _libraryManager.GetItemPeople(s)).ToList();
        }

        /// <summary>
        /// Merges the people of the seasons and of the series itself: the first season that
        /// knows a person wins, and a name is only kept once.
        /// </summary>
        private static List<PersonInfo> MergePeople(IReadOnlyList<List<PersonInfo>> peopleLists)
        {
            var combinedPeople = new List<PersonInfo>();
            var uniqueNames = new HashSet<string>();

            // Walk the lists column by column (all first entries, then all second entries, ...)
            // until every list is exhausted.
            var positions = new int[peopleLists.Count];

            while (true)
            {
                var advanced = false;

                for (var listIndex = 0; listIndex < peopleLists.Count; listIndex++)
                {
                    var seasonPeople = peopleLists[listIndex];
                    var position = positions[listIndex];

                    if (position >= seasonPeople.Count) continue;

                    advanced = true;
                    positions[listIndex] = position + 1;

                    var person = seasonPeople[position];

                    if (person != null && uniqueNames.Add(person.Name))
                    {
                        combinedPeople.Add(person);
                    }
                }

                if (!advanced) break;
            }

            return combinedPeople;
        }

        /// <summary>Waits until the next request slot of the shared throttle is free.</summary>
        private async Task WaitForRequestSlot()
        {
            var elapsedTicks = DateTimeOffset.UtcNow.Ticks - _lastRequestTicks;
            var waitMs = Math.Min((RequestIntervalMs * 10000L - elapsedTicks) / 10000L, RequestIntervalMs);

            if (waitMs <= 0L) return;

            _logger?.Debug("Throttling Tmdb by {0} ms", waitMs);

            await Task.Delay(Convert.ToInt32(waitMs)).ConfigureAwait(false);
        }

        private static HttpRequestOptions NewRequestOptions(string url, CancellationToken cancellationToken)
        {
            return new HttpRequestOptions
            {
                Url = url,
                CancellationToken = cancellationToken,
                AcceptHeader = "application/json",
                BufferContent = true,
                UserAgent = Plugin.Instance.UserAgent
            };
        }

        /// <summary>The file the episode list of a series is cached in.</summary>
        private static string BuildSeriesCachePath(string tmdbId, string language)
        {
            var cacheFilename = "series-all-episodes";
            if (!string.IsNullOrEmpty(language)) cacheFilename = cacheFilename + "-" + language;

            return Path.Combine(Plugin.Instance.ApplicationPaths.CachePath, "tmdb-tv", tmdbId,
                cacheFilename + ".json");
        }

        /// <summary>
        /// Loads the season documents of a series. Returns null when the run was cancelled, so
        /// the caller does not cache a half filled series.
        /// </summary>
        private async Task<List<SeasonResponseInfo>> FetchSeasonResponses(IEnumerable<SeasonResponseInfo> seasons,
            string tmdbId, string language, CancellationToken cancellationToken)
        {
            var seasonResults = new List<SeasonResponseInfo>();

            foreach (var season in seasons)
            {
                if (cancellationToken.IsCancellationRequested) return null;

                var seasonUrl = BuildMovieDbApiUrl("tv/" + tmdbId + "/season/" + season.season_number, language);
                var seasonInfoResponse = await GetMovieDbResponse<SeasonResponseInfo>(seasonUrl, cancellationToken)
                    .ConfigureAwait(false);

                if (seasonInfoResponse != null)
                {
                    seasonResults.Add(seasonInfoResponse);
                }
            }

            return seasonResults;
        }
    }
}
