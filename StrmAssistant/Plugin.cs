// Plugin entry point.
//
// Load order matters here and is documented in three places below, because Emby constructs this
// type before any other plugin code runs:
//   1. field assignments and the option cache (SnapshotOptions),
//   2. the service objects the rest of the plugin talks to (BuildApis),
//   3. wiring (WireEvents): static services, event subscriptions, then Harmony patches.
// Each stage is a separate method so the sequence is visible in one screen of code.

using StrmAssistant.Common;
using StrmAssistant.IntroSkip;
using StrmAssistant.Mod;
using StrmAssistant.Options;
using StrmAssistant.Properties;
using StrmAssistant.ScheduledTask;
using StrmAssistant.Web.Helper;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;

using Emby.Media.Common.Extensions;
using Emby.Web.GenericEdit.Common;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;

using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Notifications;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Events;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

using static StrmAssistant.Options.GeneralOptions;
using static StrmAssistant.Options.IntroSkipOptions;
using static StrmAssistant.Options.MediaInfoExtractOptions;
using static StrmAssistant.Options.MetadataEnhanceOptions;
using static StrmAssistant.Options.Utility;

namespace StrmAssistant
{
    public class Plugin : BasePluginSimpleUI<PluginOptions>, IHasThumbImage
    {
        // ------------------------------------------------------------------------------------
        // Process-wide services. Everything outside this class reaches the plugin through
        // these statics; their names and types are part of the plugin's internal contract.
        // ------------------------------------------------------------------------------------

        public static Plugin Instance { get; private set; }

        /// <summary>Library/folder access shared by every task and event handler.</summary>
        public static LibraryApi LibraryApi { get; set; }

        /// <summary>Media info extraction and sidecar persistence.</summary>
        public static MediaInfoApi MediaInfoApi { get; set; }

        /// <summary>Chapter and marker storage.</summary>
        public static ChapterApi ChapterApi { get; set; }

        /// <summary>Audio/visual fingerprint extraction used by IntroSkip.</summary>
        public static FingerprintApi FingerprintApi { get; set; }

        /// <summary>Per-library fingerprint settings.</summary>
        public static FingerprintLibraryApi FingerprintLibraryApi { get; set; }

        /// <summary>User-facing notifications (collection, metadata, image, ...).</summary>
        public static NotificationApi NotificationApi { get; set; }

        /// <summary>External subtitle lookup and persistence.</summary>
        public static SubtitleApi SubtitleApi { get; set; }

        /// <summary>MovieDb provider wrapper (local source, cache, image preferences).</summary>
        public static MovieDbApi MovieDbApi { get; set; }

        /// <summary>Favorites and playback-driven sessions.</summary>
        public static PlaySessionMonitor PlaySessionMonitor { get; set; }

        /// <summary>Metadata refresh helpers.</summary>
        public static MetadataApi MetadataApi { get; set; }

        /// <summary>Video thumbnails (BIF) for the web UI.</summary>
        public static VideoThumbnailApi VideoThumbnailApi { get; set; }

        /// <summary>Per-version playback progress.</summary>
        public static VersionPlaybackApi VersionPlaybackApi { get; set; }

        /// <summary>Per-version favorites.</summary>
        public static VersionFavoriteApi VersionFavoriteApi { get; set; }

        /// <summary>Box set home screen visibility choices.</summary>
        public static BoxSetHomeVisibilityStore BoxSetHomeVisibilityStore { get; set; }

        /// <summary>Douban ratings, cast and recommendations.</summary>
        public static DoubanApi DoubanApi { get; set; }

        /// <summary>On-disk cache for Douban responses.</summary>
        public static DoubanCacheApi DoubanCacheApi { get; set; }

        /// <summary>Discover channels and image proxy.</summary>
        public static DiscoverApi DiscoverApi { get; set; }

        /// <summary>Movie intro/credits database lookups.</summary>
        public static IntroDbApi IntroDbApi { get; set; }

        /// <summary>Media info for optical discs (BDMV/ISO).</summary>
        public static DiscMediaInfoApi DiscMediaInfoApi { get; set; }

        /// <summary>Distributed extraction across machines.</summary>
        public static DistributedExtractApi DistributedExtractApi { get; set; }

        /// <summary>Full-text search index for the web UI.</summary>
        public static SearchIndexService SearchIndexService { get; set; }

        public ILogger Logger { get; private set; }
        public IApplicationHost ApplicationHost { get; private set; }
        public IApplicationPaths ApplicationPaths { get; private set; }

        private ILibraryManager _libraryManager;
        private ICollectionManager _collectionManager;
        private IUserManager _userManager;
        private IUserDataManager _userDataManager;
        private IProviderManager _providerManager;
        private IFileSystem _fileSystem;
        private ITaskManager _taskManager;
        private IFfmpegManager _ffmpegManager;
        private ISessionManager _sessionManager;
        private IJsonSerializer _jsonSerializer;
        private IHttpClient _httpClient;
        private ILocalizationManager _localizationManager;

        // Server services the rest of the code borrows through the plugin instance.
        internal IFfmpegManager FfmpegManager => _ffmpegManager;
        internal IFileSystem FileSystem => _fileSystem;
        internal IJsonSerializer JsonSerializer => _jsonSerializer;
        internal IHttpClient HttpClient => _httpClient;
        internal ILocalizationManager LocalizationManager => _localizationManager;

        internal ITaskManager TaskManager => _taskManager;
        internal ISessionManager SessionManager => _sessionManager;
        internal ILibraryManager LibraryManager => _libraryManager;
        internal ICollectionManager CollectionManager => _collectionManager;
        internal IUserManager UserManager => _userManager;
        internal IUserDataManager UserDataManager => _userDataManager;
        internal IProviderManager ProviderManager => _providerManager;

        // ------------------------------------------------------------------------------------
        // Option snapshot. One field per option that has a side effect outside a single call,
        // so a hot path can compare against the value it acted on without re-reading the
        // configuration file. Grouped by the options object they come from.
        // ------------------------------------------------------------------------------------

        private bool _currentSuppressOnOptionsSaved;
        private bool _skipOptionsSanitizeOnce;

        // General.
        private bool _currentCatchupMode;
        private bool _currentDeepDelete;
        private bool _currentEnableFavoriteCatchupPriority;
        private int _currentIntroDetectionMaxConcurrentCount;
        private int _currentMaxConcurrentCount;
        private int _currentTier2ConcurrentCount;

        // Media info extraction.
        private bool _currentAutoExtractOnItemAdded;
        private bool _currentExclusiveExtract;
        private bool _currentMediaInfoRestoreMode;
        private bool _currentPersistMediaInfo;

        // Intro skip.
        private bool _currentEnableIntroSkip;
        private bool _currentUnlockIntroSkip;

        // Experience enhancements.
        private bool _currentAutoMarkPreviousEpisodesPlayed;
        private bool _currentBeautifyMissingMetadata;
        private bool _currentCrossLibraryFavoriteSeparation;
        private bool _currentEnhanceMissingEpisodes;
        private bool _currentMergeMultiVersion;
        private bool _currentNoBoxsetsAutoCreation;

        // Metadata enhancements.
        private ChineseMetadataOrderOption _currentChineseMetadataOrder;
        private bool _currentConvertSimplifiedToTraditional;
        private string _currentDiscoverChannelName;
        private bool _currentDistinguishChinesePosters;
        private bool _currentEnableAltMovieDbUrl;
        private bool _currentEnableLocalMetadataSource;
        private bool _currentEnableLocalMovieDb;
        private bool _currentEnableMovieDbCache;
        private string _currentLocalDiscoveryAddress;
        private bool _currentNewLibraryMovieDb;
        private bool _currentPreferOriginalPoster;
        private bool _currentPreferTraditionalChinese;

        /// <summary>
        /// Library types that never hold the media this plugin works on. Built from the enum so a
        /// renamed constant cannot silently drop an exclusion.
        /// </summary>
        internal static readonly HashSet<string> ExcludedCollectionTypes = BuildExcludedTypes();

        private static HashSet<string> BuildExcludedTypes()
        {
            var kinds = new[]
            {
                CollectionType.Books,
                CollectionType.Photos,
                CollectionType.Games,
                CollectionType.LiveTv,
                CollectionType.Playlists,
                CollectionType.BoxSets
            };

            var names = new HashSet<string>(StringComparer.Ordinal);

            foreach (var kind in kinds)
            {
                names.Add(kind.ToString());
            }

            return names;
        }

        private ApiFactory _apiFactory;

        private readonly Guid _id = new Guid("63c322b7-a371-41a3-b11f-04f8418b37d8");

        internal static string _satelliteRoot;

        /// <summary>
        /// 依赖程序集放这个后缀的子目录（如 StrmAssistantLite.deps），不要放插件目录顶层。
        /// Emby 启动时会把 plugins 顶层的每个 *.dll 按字节加载并 GetTypes（见
        /// ApplicationHost.DiscoverTypes/LoadAssembly）；按字节加载的程序集不会按名字绑定它的
        /// 依赖，扫描 0Harmony/MonoMod/Cecil 时就会抛 "Could not load MonoMod.Utils / Mono.Cecil"
        /// 和 ReflectionTypeLoadException。子目录不在扫描范围内，改为由本回调在插件初始化时按需加载。
        /// </summary>
        private const string DependencyFolderSuffix = ".deps";

        // ------------------------------------------------------------------------------------
        // Static constructor: assembly resolution. Runs once, before any instance exists.
        // ------------------------------------------------------------------------------------

        static Plugin()
        {
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
        }

        /// <summary>
        /// 卫星程序集（zh/zh-hant）跟随插件放在 &lt;plugins&gt;/&lt;culture&gt;/ 子目录。
        /// Emby 用 Assembly.Load(bytes) 加载插件主程序集（无位置），卫星查找只能靠
        /// AppDomain.AssemblyResolve 兜底（Resource.Embedder 的做法）。
        /// </summary>
        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                Plugin.Instance?.Logger.Debug("[AssemblyResolve] {0} ui={1}", args.Name,
                    CultureInfo.CurrentUICulture?.Name);

                var requested = new AssemblyName(args.Name);

                // 已经加载过（例如 Emby 自己按插件目录加载了 0Harmony）就绝不重复加载：
                // 同一程序集两份会带来类型标识冲突（Harmony/MonoMod 的泛型约束异常就是它）
                var alreadyLoaded = FindLoadedByName(requested.Name);

                if (alreadyLoaded != null)
                {
                    return alreadyLoaded;
                }

                if (string.IsNullOrEmpty(_satelliteRoot))
                {
                    return null;
                }

                var path = ResolveAssemblyPath(requested);

                if (path == null)
                {
                    return null;
                }

                var loaded = File.Exists(path) ? Assembly.Load(File.ReadAllBytes(path)) : null;
                Plugin.Instance?.Logger.Debug("[LoadDependency] {0} -> {1} loaded={2}", requested.FullName, path,
                    loaded != null);
                return loaded;
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Debug("[LoadDependency] Failed to load " + args.Name +
                                               Environment.NewLine + e);
                return null;
            }
        }

        private static Assembly FindLoadedByName(string simpleName)
        {
            foreach (var candidate in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(candidate.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            return null;
        }

        private static string ResolveAssemblyPath(AssemblyName requested)
        {
            if (requested.Name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
            {
                var culture = requested.CultureName;

                if (string.IsNullOrEmpty(culture))
                {
                    return null;
                }

                return Path.Combine(_satelliteRoot, culture, requested.Name + ".dll");
            }

            // 插件主程序集是按字节加载的，默认探测不会看插件目录；依赖（如
            // 0Harmony / MonoMod.* / Mono.Cecil / ToolGood.Words.Pinyin）优先从
            // <plugins>/<AssemblyName>.deps/ 加载，找不到再回退旧的顶层布局。
            var depsRoot = Path.Combine(_satelliteRoot,
                typeof(Plugin).Assembly.GetName().Name + DependencyFolderSuffix);
            var besideDeps = Path.Combine(depsRoot, requested.Name + ".dll");

            if (File.Exists(besideDeps))
            {
                return besideDeps;
            }

            return Path.Combine(_satelliteRoot, requested.Name + ".dll");
        }

        // ------------------------------------------------------------------------------------
        // Construction: three stages, in this order.
        // ------------------------------------------------------------------------------------

        public Plugin(IApplicationHost applicationHost, IApplicationPaths applicationPaths, ILogManager logManager,
            IFileSystem fileSystem, ILibraryManager libraryManager, ISessionManager sessionManager,
            IItemRepository itemRepository, INotificationManager notificationManager, ILibraryMonitor libraryMonitor,
            IMediaSourceManager mediaSourceManager, IMediaMountManager mediaMountManager,
            IProviderManager providerManager, IMediaProbeManager mediaProbeManager,
            ILocalizationManager localizationManager, IUserManager userManager, IUserDataManager userDataManager,
            IFfmpegManager ffmpegManager, IMediaEncoder mediaEncoder, IJsonSerializer jsonSerializer,
            IHttpClient httpClient, IServerApplicationHost serverApplicationHost,
            IServerConfigurationManager configurationManager, ITaskManager taskManager,
            IImageExtractionManager imageExtractionManager, IServerApplicationPaths serverApplicationPaths,
            IImageProcessor imageProcessor, ICollectionManager collectionManager) : base(applicationHost)
        {
            Instance = this;
            // 尽早记录插件目录：后续任何服务（如需要 0Harmony 的 UnifiedRatingService）都可能触发依赖解析
            _satelliteRoot = applicationPaths.PluginsPath;

            var logger = logManager.GetLogger(Name);
            logger.Info("Plugin is getting loaded.");

            // The two server objects every later stage needs (discovery and data folders), plus
            // the logger, are captured through one accessor so the field order stays obvious.
            AdoptServer(logger, applicationHost, applicationPaths);

            CaptureServices(libraryManager, collectionManager, userManager, userDataManager, providerManager,
                fileSystem, taskManager, ffmpegManager, sessionManager, jsonSerializer, httpClient,
                localizationManager);

            SnapshotOptions();
            InitializeOptionCache();
            HandleDebugFlag();

            BuildApis(applicationPaths, serverApplicationPaths, serverApplicationHost, configurationManager,
                itemRepository, notificationManager, libraryMonitor, mediaSourceManager, mediaMountManager,
                mediaProbeManager, mediaEncoder, imageExtractionManager, imageProcessor);

            BuildRemainingApis();
            InitializeStaticServices();
            StartConditionalServices();
            SubscribeToServerEvents();
            InstallPatches();
            SearchIndexService.Initialize();
        }

        /// <summary>
        /// Reads every option that is later compared against its previous value, before any of
        /// the services are built (they may read the options themselves).
        /// </summary>
        private void SnapshotOptions()
        {
            var options = GetOptions();

            var general = options.GeneralOptions;

            // General options.
            Take(ref _currentCatchupMode, general.CatchupMode);
            Take(ref _currentDeepDelete, general.DeepDelete);
            Take(ref _currentEnableFavoriteCatchupPriority, general.EnableFavoriteCatchupPriority);
            Take(ref _currentIntroDetectionMaxConcurrentCount, general.IntroDetectionMaxConcurrentCount);
            Take(ref _currentMaxConcurrentCount, general.MaxConcurrentCount);
            Take(ref _currentTier2ConcurrentCount, general.Tier2MaxConcurrentCount);

            var extract = options.MediaInfoExtractOptions;

            // Media info extraction.
            var persistMode = extract.PersistMediaInfoMode;
            Take(ref _currentAutoExtractOnItemAdded, extract.AutoExtractOnItemAdded);
            Take(ref _currentExclusiveExtract, extract.ExclusiveExtract);
            Take(ref _currentMediaInfoRestoreMode, persistMode == PersistMediaInfoOption.Restore.ToString());
            Take(ref _currentPersistMediaInfo, persistMode != PersistMediaInfoOption.None.ToString());

            var introSkip = options.IntroSkipOptions;

            // Intro skip.
            Take(ref _currentEnableIntroSkip, introSkip.EnableIntroSkip);
            Take(ref _currentUnlockIntroSkip, introSkip.UnlockIntroSkip);

            var experience = options.ExperienceEnhanceOptions;

            // Experience enhancements.
            Take(ref _currentAutoMarkPreviousEpisodesPlayed, experience.AutoMarkPreviousEpisodesPlayed);
            Take(ref _currentBeautifyMissingMetadata, experience.BeautifyMissingMetadata);
            var favorites = experience.VersionFavoriteOptions;
            Take(ref _currentCrossLibraryFavoriteSeparation, favorites.EnableCrossLibraryFavoriteSeparation);
            Take(ref _currentEnhanceMissingEpisodes, experience.EnhanceMissingEpisodes);
            Take(ref _currentMergeMultiVersion, experience.MergeMultiVersion);
            Take(ref _currentNoBoxsetsAutoCreation, experience.NoBoxsetsAutoCreation);

            var metadata = options.MetadataEnhanceOptions;

            // Metadata enhancements.
            Take(ref _currentChineseMetadataOrder, metadata.ChineseMetadataOrder);
            Take(ref _currentConvertSimplifiedToTraditional, metadata.ConvertSimplifiedToTraditional);
            Take(ref _currentDistinguishChinesePosters, metadata.DistinguishChinesePosters);
            Take(ref _currentEnableAltMovieDbUrl, metadata.EnableAltMovieDbUrl);
            Take(ref _currentEnableLocalMovieDb, metadata.EnableLocalMovieDb);
            Take(ref _currentEnableMovieDbCache, metadata.EnableMovieDbCache);
            Take(ref _currentEnableLocalMetadataSource, options.EnableLocalMetadataSource);
            Take(ref _currentNewLibraryMovieDb, metadata.NewLibraryMovieDb);
            Take(ref _currentPreferOriginalPoster, metadata.PreferOriginalPoster);
            Take(ref _currentPreferTraditionalChinese, metadata.PreferTraditionalChinese);

            var network = options.NetworkOptions;
            Take(ref _currentLocalDiscoveryAddress, network.LocalDiscoveryAddress);

            var discover = options.DiscoverOptions;
            Take(ref _currentDiscoverChannelName, discover?.ChannelName);
        }

        /// <summary>
        /// Publishes the logger and the two server objects the later stages read.
        /// </summary>
        private void AdoptServer(ILogger logger, IApplicationHost host, IApplicationPaths paths)
        {
            Logger = logger;
            ApplicationHost = host;
            ApplicationPaths = paths;
        }

        /// <summary>
        /// Captures the server services the plugin keeps for the lifetime of the process. Several
        /// of them are also handed to the API objects unchanged; keeping the fields here means a
        /// later stage never has to carry 12 constructor arguments around.
        /// </summary>
        private void CaptureServices(ILibraryManager libraryManager, ICollectionManager collectionManager,
            IUserManager userManager, IUserDataManager userDataManager, IProviderManager providerManager,
            IFileSystem fileSystem, ITaskManager taskManager, IFfmpegManager ffmpegManager,
            ISessionManager sessionManager, IJsonSerializer jsonSerializer, IHttpClient httpClient,
            ILocalizationManager localizationManager)
        {
            // Alphabetical by field name so the list is easy to scan; the constructor's own order
            // is fixed by Emby and does not have to match.
            _collectionManager = collectionManager;
            _ffmpegManager = ffmpegManager;
            _fileSystem = fileSystem;
            _httpClient = httpClient;
            _jsonSerializer = jsonSerializer;
            _libraryManager = libraryManager;
            _localizationManager = localizationManager;
            _providerManager = providerManager;
            _sessionManager = sessionManager;
            _taskManager = taskManager;
            _userDataManager = userDataManager;
            _userManager = userManager;
        }

        /// <summary>
        /// Overwrites a cached option value. Used while taking the snapshot and while writing the
        /// new one back; the return value is ignored unless the caller asks whether it changed.
        /// </summary>
        private static void Take<T>(ref T stored, T next)
        {
            stored = next;
        }

        /// <summary>
        /// Stores <paramref name="next"/> in <paramref name="stored"/> when it differs, and reports
        /// whether the value changed. Used by every option that has to start or stop a subsystem
        /// the moment the new value is saved.
        /// </summary>
        private static bool Changed<T>(ref T stored, T next)
        {
            if (EqualityComparer<T>.Default.Equals(stored, next))
            {
                return false;
            }

            stored = next;
            return true;
        }

        /// <summary>
        /// Debug mode comes from the options page for one session only: the flag is consumed and
        /// written back as off, so a restart does not silently stay in debug mode. A debugger
        /// attached to the server turns it on as well.
        /// </summary>
        private void HandleDebugFlag()
        {
            var about = GetOptions().AboutOptions;

            if (about.DebugMode)
            {
                about.DebugMode = false;
                DebugMode = true;
                SavePluginOptionsSuppress();
                return;
            }

            DebugMode = Debugger.IsAttached;
        }

        /// <summary>
        /// Builds the service objects. Order is the historical one: later constructors depend on
        /// earlier statics (LibraryApi is read by several of them). The construction itself lives
        /// in <see cref="ApiFactory"/> so this stage stays a one-liner.
        /// </summary>
        private void BuildApis(IApplicationPaths applicationPaths, IServerApplicationPaths serverApplicationPaths,
            IServerApplicationHost serverApplicationHost, IServerConfigurationManager configurationManager,
            IItemRepository itemRepository, INotificationManager notificationManager, ILibraryMonitor libraryMonitor,
            IMediaSourceManager mediaSourceManager, IMediaMountManager mediaMountManager,
            IMediaProbeManager mediaProbeManager, IMediaEncoder mediaEncoder,
            IImageExtractionManager imageExtractionManager, IImageProcessor imageProcessor)
        {
            _apiFactory = new ApiFactory(this, applicationPaths, serverApplicationPaths, serverApplicationHost,
                configurationManager, itemRepository, notificationManager, libraryMonitor, mediaSourceManager,
                mediaMountManager, mediaProbeManager, mediaEncoder, imageExtractionManager, imageProcessor);

            _apiFactory.BuildCore();
        }

        /// <summary>
        /// Second half of the service construction; runs after the static initialisers so the
        /// constructor keeps the original interleaving.
        /// </summary>
        private void BuildRemainingApis()
        {
            _apiFactory.BuildRest();
        }

        /// <summary>
        /// Services that are pure statics: they publish themselves and are then configured with
        /// the current option values.
        /// </summary>
        private void InitializeStaticServices()
        {
            var options = GetOptions();
            var proxy = ProxyApi.Wrap(_httpClient);

            // Each local-source service publishes itself through its own static Initialize; they
            // are listed once here so the required order stays readable.
            var boot = new Action[]
            {
                () => LocalEpisodeGroup.Initialize(_libraryManager, _jsonSerializer),
                () => RemoteEpisodeGroup.Initialize(_libraryManager, _jsonSerializer, _httpClient, Logger),
                () => LocalMetadataSource.Initialize(Logger, _jsonSerializer, proxy),
                () => LocalMetadataTagService.Initialize(_libraryManager, _jsonSerializer),
                () => LocalExternalIdService.Initialize(_libraryManager),
                () => LocalEpisodeOrderService.Initialize(_libraryManager),
                () => OverrideImageService.Initialize(_libraryManager, _providerManager, _jsonSerializer),
                () => UnifiedRatingService.Initialize(_jsonSerializer),
                () => UnifiedRatingService.ApplyOptions(options),
                () => CustomSpecialsOrderService.Initialize(_libraryManager, _jsonSerializer),
            };

            foreach (var step in boot)
            {
                step();
            }
        }

        /// <summary>
        /// Starts the option-gated subsystems. Anything not switched on installs nothing.
        /// </summary>
        private void StartConditionalServices()
        {
            if (_currentCatchupMode)
            {
                QueueManager.Initialize();
            }

            if (_currentEnableIntroSkip || _currentAutoMarkPreviousEpisodesPlayed)
            {
                PlaySessionMonitor.Initialize();
            }

            if (NeedsMovieDbApi())
            {
                MovieDbApi.Initialize();
            }
        }

        /// <summary>
        /// True when at least one option that MovieDbApi serves is set away from its default.
        /// </summary>
        private bool NeedsMovieDbApi()
        {
            var flags = new[]
            {
                _currentPreferTraditionalChinese, _currentEnableAltMovieDbUrl, _currentEnableLocalMovieDb,
                _currentEnableMovieDbCache, _currentEnableLocalMetadataSource, _currentDistinguishChinesePosters,
                _currentPreferOriginalPoster, _currentConvertSimplifiedToTraditional
            };

            if (flags.Any(flag => flag))
            {
                return true;
            }

            return _currentChineseMetadataOrder != ChineseMetadataOrderOption.LibraryDefault;
        }

        // ------------------------------------------------------------------------------------
        // Event wiring. Order is the historical one; handlers are added in the same sequence so
        // a handler that runs during construction sees the same state as before.
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// Subscribes every handler in the order the plugin has always used. The two deferred
        /// housekeeping tasks are started half way through (after the created/deleted user hooks
        /// and before the remaining ones), which is where they were started when this code lived
        /// inline in the constructor.
        /// </summary>
        private void SubscribeToServerEvents()
        {
            AttachItemEvents();
            AttachCollectionEvents();
            AttachRefreshEvents();
            AttachUserLifecycleEvents();

            StartDeferredHousekeeping();

            AttachUserPreferenceEvents();
            AttachOptionsAndPlaybackEvents();
        }

        private void AttachItemEvents()
        {
            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemRemoved += OnItemRemoved;
            _libraryManager.ItemUpdated += OnItemUpdated;
        }

        /// <summary>
        /// Emby's collection membership API raises these instead of ItemAdded/ItemRemoved with a
        /// BoxSet parent, so the two item-level collection events were never sent.
        /// </summary>
        private void AttachCollectionEvents()
        {
            _collectionManager.ItemsAddedToCollection += OnCollectionItemsAdded;
            _collectionManager.ItemsRemovedFromCollection += OnCollectionItemsRemoved;
        }

        /// <summary>
        /// Metadata refreshes. RefreshCompleted is subscribed first, RefreshStarted second; both
        /// feed the MovieDb wrapper and the per-item post-processing.
        /// </summary>
        private void AttachRefreshEvents()
        {
            _providerManager.RefreshCompleted += OnRefreshCompleted;
            _providerManager.RefreshStarted += OnRefreshStarted;
        }

        private void AttachUserLifecycleEvents()
        {
            _userManager.UserCreated += OnUserCreated;
            _userManager.UserDeleted += OnUserDeleted;
        }

        private void AttachUserPreferenceEvents()
        {
            _userManager.UserConfigurationUpdated += OnUserConfigurationUpdated;
            _userDataManager.UserDataSaved += OnUserDataSaved;
        }

        private void AttachOptionsAndPlaybackEvents()
        {
            CollectionFolder.LibraryOptionsUpdated += OnLibraryOptionsUpdated;
            _sessionManager.PlaybackStopped += OnPlaybackStopped;
        }

        /// <summary>
        /// Refreshes the localized page title (the satellite resources may not be loaded yet at
        /// construction) and re-applies the MovieDb provider wrapper once the server has settled.
        /// </summary>
        private void StartDeferredHousekeeping()
        {
            Properties.Resources.ResetCachedResources();
            RefreshPageInfoDisplayName();

            RunLater(new[] { 5000, 20000 }, RefreshPageInfoDisplayName);
            RunLater(new[] { 5000, 20000, 60000 }, () => MovieDbApi?.EnsureLiveProvidersPatched());
        }

        private static void RunLater(IEnumerable<int> delaysMs, Action work)
        {
            System.Threading.Tasks.Task.Run(async () =>
            {
                foreach (var delay in delaysMs)
                {
                    await System.Threading.Tasks.Task.Delay(delay).ConfigureAwait(false);
                    work();
                }
            });
        }

        /// <summary>
        /// Harmony patches must be applied once every plugin service they may call is
        /// constructed. <see cref="PatchManager.Initialize"/> also decides whether the mod is
        /// usable at all (Harmony self-test and the mandatory ffprobe hooks); IsModSupported
        /// reflects that result from here on.
        /// </summary>
        private void InstallPatches()
        {
            PatchManager.Initialize();

            // Optional patches are only constructed when the option is on, so a default
            // installation performs no extra reflection lookups and installs no detours.
            if (_currentBeautifyMissingMetadata)
            {
                new BeautifyMissingMetadata();
            }

            if (_currentEnhanceMissingEpisodes)
            {
                new EnhanceMissingEpisodes();
            }

            if (_currentNoBoxsetsAutoCreation)
            {
                new NoBoxsetsAutoCreation();
            }
        }

        // ------------------------------------------------------------------------------------
        // Event handlers
        // ------------------------------------------------------------------------------------

        private void OnPlaybackStopped(object sender, PlaybackStopEventArgs e)
        {
            var watched = e.Item as Video; // only video carries alternate versions
            var wanted = _currentExclusiveExtract && IsExclusiveFeatureSelected(ExclusiveControl.ExtractAlternative);

            if (watched == null || !wanted)
            {
                return;
            }

            var targetItem = MediaInfoApi.GetItemByMediaSourceId(e.Item, e.MediaSourceId);

            if (targetItem == null)
            {
                return;
            }

            var refreshOptions = MediaInfoApi.GetMediaInfoRefreshOptions();
            MediaInfoApi.QueueRefreshAlternateVersions(targetItem, refreshOptions, false);
        }

        private void OnRefreshStarted(object sender, GenericEventArgs<RefreshProgressInfo> e)
        {
            MovieDbApi?.EnsureLiveProvidersPatched();
        }

        private void OnRefreshCompleted(object sender, GenericEventArgs<RefreshProgressInfo> e)
        {
            var refreshedItem = e.Argument.Item;

            if (refreshedItem is Video)
            {
                MediaInfoApi.RemoveBlacklistedSubtitleStreams(refreshedItem, "Refresh Completed");
            }

            // ItemUpdated fires several times while a refresh is still saving; re-apply the
            // local-source item files after the final save so a full refresh cannot overwrite
            // the tags, external ids, sort order or override image applied by this plugin.
            if (refreshedItem != null)
            {
                ApplyLocalSourceOverrides(refreshedItem);
            }

            if (_libraryManager.IsScanRunning)
            {
                return;
            }

            var options = GetOptions();

            if (IntroDbApi != null && refreshedItem is Movie movie &&
                (options.IntroSkipOptions.IntroDbOptions.EnableMovieIntroDb ||
                 options.IntroSkipOptions.SkipDbOptions.EnableSkipDb ||
                 options.IntroSkipOptions.TodbOptions.EnableTodb))
            {
                _ = IntroDbApi.ApplyToMovieAsync(movie, System.Threading.CancellationToken.None);
            }

            if (options.MetadataEnhanceOptions.EnableDoubanSupplement &&
                (refreshedItem is Movie || refreshedItem is Series))
            {
                _ = DoubanApi.SupplementAsync(refreshedItem, System.Threading.CancellationToken.None);
            }

            if (_currentMergeMultiVersion && refreshedItem.IsTopParent)
            {
                TriggerMergeForScannedLibrary(e.Argument.CollectionFolders);
            }
        }

        private static void ApplyLocalSourceOverrides(BaseItem item)
        {
            Artwork(item);
            MetadataTags(item);
            ExternalIds(item);
            EpisodeOrder(item);
        }

        /// <summary>
        /// A scan of a top-level movie library runs the merge task immediately, scoped to that
        /// library, instead of waiting for the scheduled run.
        /// </summary>
        private void TriggerMergeForScannedLibrary(IEnumerable<BaseItem> collectionFolders)
        {
            var library = collectionFolders.OfType<CollectionFolder>().FirstOrDefault();

            if (library == null)
            {
                return;
            }

            var type = library.CollectionType;

            if (type != CollectionType.Movies.ToString() && type != null)
            {
                return;
            }

            MergeMultiVersionTask.CurrentScanLibrary.Value = library;

            foreach (var scheduled in _taskManager.ScheduledTasks)
            {
                if (!(scheduled.ScheduledTask is MergeMultiVersionTask))
                {
                    continue;
                }

                _ = _taskManager.Execute(scheduled, new TaskOptions());
                return;
            }
        }

        private void OnUserCreated(object sender, GenericEventArgs<User> e)
        {
            var created = e.Argument;

            LibraryApi.FetchUsers();
            System.Threading.Tasks.Task.Run(() => NotificationApi.ClearUserNotificationSettings(created));
        }

        private void OnUserDeleted(object sender, GenericEventArgs<User> e)
        {
            // The user list feeds scope validation.
            LibraryApi.FetchUsers();
        }

        private void OnUserConfigurationUpdated(object sender, GenericEventArgs<User> e)
        {
            var policy = e.Argument.Policy;

            if (policy.IsAdministrator)
            {
                // Only an admin's own view order matters on the home screen.
                LibraryApi.FetchAdminOrderedViews();
            }
        }

        private void OnLibraryOptionsUpdated(object sender, GenericEventArgs<Tuple<CollectionFolder, LibraryOptions>> e)
        {
            var library = e.Argument.Item1;

            if (LibraryApi.ExcludedCollectionTypes.Contains(library.CollectionType))
            {
                return;
            }

            LibraryApi.UpdateLibraryPathsInScope();

            var isTvLibrary = library.CollectionType is null ||
                              library.CollectionType == CollectionType.TvShows.ToString();

            if (!isTvLibrary)
            {
                return;
            }

            PlaySessionMonitor.UpdateLibraryPathsInScope();
            FingerprintApi.UpdateLibraryPathsInScope();

            if (_currentUnlockIntroSkip)
            {
                FingerprintApi.UpdateLibraryIntroDetectionFingerprintLength();
            }

            if (!_currentMergeMultiVersion)
            {
                return;
            }

            LibraryApi.EnsureLibraryEnabledAutomaticSeriesGrouping();
        }

        private async void OnItemAdded(object sender, ItemChangeEventArgs e)
        {
            SyncItemSidecars(e.Item);

            try
            {
                HandleCollectionNotification(e);
                HandleNewLibraryMovieDb(e);

                var restoredMediaInfo = await HandlePersistedMediaInfoAsync(e).ConfigureAwait(false);

                HandleCatchupEnqueue(e, restoredMediaInfo);
                HandleItemNotifications(e);
            }
            catch (Exception ex)
            {
                // Event handlers must never throw, but failures need to be visible.
                Logger.ErrorException("Plugin event handler failed", ex);
            }

            try
            {
                await AutoExtractOnItemAddedAsync(e.Item).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Never let the ItemAdded handler throw: library scans would inherit the failure.
                Logger.Warn("AutoExtract - ItemAdded handling failed: " + ex.Message + Environment.NewLine +
                            ex.StackTrace);
            }
        }

        /// <summary>
        /// Every item change re-runs the local-source writers for that item: the search index is
        /// told about it, then the sidecar-backed fields (tags, external ids, episode order,
        /// override image, specials order) are written back on top of whatever Emby just saved.
        /// </summary>
        private static void NotifyLocalSourceChanged(BaseItem item)
        {
            SearchIndexService.NotifyItemChanged(item);

            Artwork(item);
            MetadataTags(item);
            ExternalIds(item);
            EpisodeOrder(item);
        }

        /// <summary>
        /// The full sidecar refresh for the two item handlers: the shared four writers plus the
        /// specials order, in the order the handlers have always used. The post-refresh path
        /// deliberately skips the specials order.
        /// </summary>
        private static void SyncItemSidecars(BaseItem item)
        {
            NotifyLocalSourceChanged(item);
            SpecialsOrder(item);
        }

        private static void SpecialsOrder(BaseItem item)
        {
            CustomSpecialsOrderService.Apply(item);
        }

        private static void Artwork(BaseItem item)
        {
            _ = OverrideImageService.ApplyAsync(item);
        }

        private static void MetadataTags(BaseItem item)
        {
            LocalMetadataTagService.Apply(item);
        }

        private static void ExternalIds(BaseItem item)
        {
            LocalExternalIdService.Apply(item);
        }

        private static void EpisodeOrder(BaseItem item)
        {
            LocalEpisodeOrderService.Apply(item);
        }

        private void HandleCollectionNotification(ItemChangeEventArgs e)
        {
            if (!GetOptions().NotificationOptions.EnableCollectionNotification)
            {
                return;
            }

            if (e.Item is BoxSet boxSet)
            {
                NotificationApi.CollectionCreatedSendNotification(boxSet);
                return;
            }

            if (e.Parent is BoxSet collection)
            {
                NotificationApi.CollectionItemUpdateSendNotification(collection, e.Item, true);
            }
        }

        private void HandleNewLibraryMovieDb(ItemChangeEventArgs e)
        {
            if (_currentNewLibraryMovieDb && e.Item is CollectionFolder newLibrary)
            {
                LibraryApi.ApplyNewLibraryMovieDbPreference(newLibrary);
            }
        }

        /// <summary>
        /// Restores (or refreshes) the persisted media info for a new item. Returns true when the
        /// media info was found, either in the item itself or in its JSON sidecar.
        /// </summary>
        private async System.Threading.Tasks.Task<bool> HandlePersistedMediaInfoAsync(ItemChangeEventArgs e)
        {
            if (!_currentPersistMediaInfo)
            {
                return false;
            }

            if (!(e.Item is Video || e.Item is Audio))
            {
                return false;
            }

            if (!LibraryApi.HasMediaInfo(e.Item))
            {
                var reader = new DirectoryService(Logger, _fileSystem);

                return await MediaInfoApi.DeserializeMediaInfo(e.Item, reader, "OnItemAdded Restore", true)
                    .ConfigureAwait(false);
            }

            // Present already: write it back so the sidecar matches this item's id.
            var writer = new DirectoryService(Logger, _fileSystem);

            _ = MediaInfoApi.SerializeMediaInfo(e.Item.InternalId, writer, true, "OnItemAdded Overwrite")
                .ConfigureAwait(false);

            return true;
        }

        private void HandleCatchupEnqueue(ItemChangeEventArgs e, bool restoredMediaInfo)
        {
            if (!_currentCatchupMode || !(e.Item is Video || e.Item is Audio))
            {
                return;
            }

            // The fingerprint branch takes priority; the media info and intro skip branches are
            // its alternative. Episode refresh is considered either way.
            var fingerprintClaimed = TryFavoriteFingerprintPriority(e, restoredMediaInfo);

            if (!fingerprintClaimed)
            {
                if (IsCatchupTaskSelected(CatchupTask.MediaInfo) && !restoredMediaInfo)
                {
                    // Registers the id as pending, so the auto-extract path (which runs
                    // 15s later) sees the item as already queued instead of enqueueing
                    // it a second time.
                    QueueManager.TryEnqueueMediaInfo(e.Item);
                }

                HandleIntroSkipEnqueue(e, restoredMediaInfo);
            }

            HandleEpisodeRefreshEnqueue(e);
        }

        private bool TryFavoriteFingerprintPriority(ItemChangeEventArgs e, bool restoredMediaInfo)
        {
            if (!_currentUnlockIntroSkip || !_currentCatchupMode)
            {
                return false;
            }

            if (!IsCatchupTaskSelected(CatchupTask.Fingerprint) || !(e.Item is Episode))
            {
                return false;
            }

            if (!FingerprintApi.IsLibraryInScope(e.Item))
            {
                return false;
            }

            if (restoredMediaInfo && !FingerprintApi.IsExtractNeeded(e.Item))
            {
                return false;
            }

            QueueManager.FingerprintItemQueue.Enqueue(e.Item);
            return true;
        }

        private void HandleIntroSkipEnqueue(ItemChangeEventArgs e, bool restoredMediaInfo)
        {
            if (!IsCatchupTaskSelected(CatchupTask.IntroSkip))
            {
                return;
            }

            if (!(e.Item is Episode episode))
            {
                return;
            }

            if (!PlaySessionMonitor.IsLibraryInScope(episode))
            {
                return;
            }

            if (!restoredMediaInfo)
            {
                QueueManager.TryEnqueueMediaInfo(episode);
                return;
            }

            if (ChapterApi.SeasonHasIntroCredits(episode))
            {
                QueueManager.IntroSkipItemQueue.Enqueue(episode);
            }
        }

        private void HandleEpisodeRefreshEnqueue(ItemChangeEventArgs e)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-90);
            var recentlyAddedEpisode = false;

            if (e.Item is Episode episode)
            {
                recentlyAddedEpisode = LibraryApi.IsPremiereDateInScope(episode, cutoff, false);
            }

            // Movies join the same catch-up when movie refresh is enabled; the queue
            // filters them with the episode rules against the date they were added.
            var movieRefresh = e.Item is Movie &&
                               GetOptions().MediaInfoExtractOptions.MovieRefreshOptions.EnableMovieRefresh;

            if (!IsCatchupTaskSelected(CatchupTask.EpisodeRefresh))
            {
                return;
            }

            if (!recentlyAddedEpisode && !movieRefresh)
            {
                return;
            }

            QueueManager.EpisodeRefreshItemQueue.Enqueue(e.Item);
        }

        private void HandleItemNotifications(ItemChangeEventArgs e)
        {
            var item = e.Item;

            if (IsFavoriteWatchedType(item))
            {
                NotificationApi.FavoritesUpdateSendNotification(item);
            }

            if (IsEpisodeOfSeries(item))
            {
                NotificationApi.SeriesItemChangedSendNotification(item, true);
            }

            // Capture the metadata before-image so a later refresh that turns the diff on
            // has something to compare against. Only kept while the switch is on.
            if (GetOptions().NotificationOptions.EnableMetadataNotification)
            {
                NotificationApi.RememberSnapshot(item);
            }
        }

        private static bool IsFavoriteWatchedType(BaseItem item)
        {
            switch (item)
            {
                case Movie _:
                case Series _:
                case Episode _:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsEpisodeOfSeries(BaseItem item)
        {
            return item is Episode;
        }

        /// <summary>
        /// Queues a newly added item for media info extraction and, when enabled, primary image
        /// capture. Runs independently of Catch-up Mode; the new option is the switch for this
        /// path. An item the catch-up block already claimed on the same ItemAdded event is left
        /// to that path. Everything is best effort: failures are logged as warnings and never
        /// propagate into Emby's library scan.
        /// </summary>
        private async System.Threading.Tasks.Task AutoExtractOnItemAddedAsync(BaseItem addedItem)
        {
            try
            {
                if (!IsExtractableOnAdd(addedItem))
                {
                    return;
                }

                var itemId = addedItem.InternalId;

                // The catch-up block above runs on this very event and, for the items it takes
                // over, registers the id as pending before enqueueing. Read that claim here,
                // while it is still from this add: the delay below is long enough for the worker
                // to have finished the item, so an extraction that could not produce media info
                // (unreadable source) would otherwise be queued a second time by this path. Only
                // the path that claims the item on ItemAdded extracts it once.
                if (QueueManager.PendingMediaInfoItemIds.ContainsKey(itemId))
                {
                    LogAlreadyQueued(addedItem);
                    return;
                }

                // Let the scan finish persisting the item and populating its streams/images.
                await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);

                // Re-read the options after the delay so a toggle made meanwhile is honoured.
                var options = GetOptions().MediaInfoExtractOptions;

                if (!options.AutoExtractOnItemAdded)
                {
                    return;
                }

                // Re-fetch the item so we see the state written by the scan, not the event payload.
                var item = _libraryManager.GetItemById(itemId);

                if (!IsExtractableNow(item))
                {
                    return;
                }

                if (!LibraryApi.IsLibraryInScope(item))
                {
                    return;
                }

                var hasMediaInfo = LibraryApi.HasMediaInfo(item);
                var wantsImage = options.EnableImageCapture && !item.HasImage(ImageType.Primary);

                if (hasMediaInfo && !wantsImage)
                {
                    return;
                }

                // The container/extension exclusion only applies to image capture. A missing
                // media info is still worth extracting for containers that cannot be captured.
                if (hasMediaInfo && LibraryApi.IsImageCaptureExcluded(item))
                {
                    return;
                }

                if (MediaInfoBlacklist.FromOptions().IsExcluded(item))
                {
                    return;
                }

                EnqueueAutoExtract(item);
            }
            catch (Exception ex)
            {
                Logger.Warn("AutoExtract - ItemAdded handling failed: " + addedItem?.Name + " - " +
                            addedItem?.Path + " - " + ex.Message + Environment.NewLine + ex.StackTrace);
            }
        }

        private bool IsExtractableOnAdd(BaseItem item)
        {
            if (item is null)
            {
                return false;
            }

            if (!GetOptions().MediaInfoExtractOptions.AutoExtractOnItemAdded)
            {
                return false;
            }

            return item is Movie || item is Episode || item is Video;
        }

        private static bool IsExtractableNow(BaseItem item)
        {
            if (item is null)
            {
                return false;
            }

#pragma warning disable CS0618 // IsFolder is obsolete but the type check alone is not enough for callers passing a folder-typed instance.
            if (item.IsFolder)
            {
                return false;
            }
#pragma warning restore CS0618

            return item is Movie || item is Episode || item is Video;
        }

        private void EnqueueAutoExtract(BaseItem item)
        {
            // O(1) admission check: the id is pending for as long as the item is queued or
            // being processed, so this rejects a concurrent ItemAdded, and equally a catch-up
            // enqueue that happened while the first pass was still running.
            if (!QueueManager.TryEnqueueMediaInfo(item))
            {
                LogAlreadyQueued(item);
                return;
            }

            try
            {
                QueueManager.EnsureMediaInfoProcessTaskStarted();
            }
            catch
            {
                QueueManager.PendingMediaInfoItemIds.TryRemove(item.InternalId, out _);
                throw;
            }

            Logger.Info("AutoExtract - Queued: " + item.Name + " - " + item.Path);
        }

        private void LogAlreadyQueued(BaseItem item)
        {
            Logger.Debug("AutoExtract - Already queued: " + item.Name + " - " + item.Path);
        }

        private void OnItemRemoved(object sender, ItemChangeEventArgs e)
        {
            ItemBlacklist.InvalidateInstanceCache();
            SearchIndexService.NotifyItemRemoved(e.Item.InternalId);
            NotificationApi.ForgetSnapshot(e.Item.InternalId);

            try
            {
                if (GetOptions().NotificationOptions.EnableCollectionNotification)
                {
                    if (e.Item is BoxSet boxSet)
                    {
                        NotificationApi.CollectionDeletedSendNotification(boxSet);
                    }
                    else if (e.Parent is BoxSet collection)
                    {
                        NotificationApi.CollectionItemUpdateSendNotification(collection, e.Item, false);
                    }
                }

                if (e.Item is Episode)
                {
                    NotificationApi.SeriesItemChangedSendNotification(e.Item, false);
                }
            }
            catch (Exception ex)
            {
                // Event handlers must never throw, but failures need to be visible.
                Logger.ErrorException("Plugin event handler failed", ex);
            }

            DropPersistedMediaInfo(e.Item);
        }

        /// <summary>
        /// Removes the JSON sidecar of a deleted video, unless Restore mode is on (the file may be
        /// put back by a later scan).
        /// </summary>
        private void DropPersistedMediaInfo(BaseItem removed)
        {
            if (_currentMediaInfoRestoreMode)
            {
                return;
            }

            if (!(removed is Video))
            {
                return;
            }

            var directoryService = new DirectoryService(Logger, _fileSystem);
            MediaInfoApi.DeleteMediaInfoJson(removed, directoryService, "Item Removed Event");
        }

        private void OnCollectionItemsAdded(object sender, CollectionModifiedEventArgs e)
        {
            NotifyCollectionMembershipChanged(e, true);
        }

        private void OnCollectionItemsRemoved(object sender, CollectionModifiedEventArgs e)
        {
            NotifyCollectionMembershipChanged(e, false);
        }

        /// <summary>
        /// Emby reports collection membership changes through ICollectionManager's events; the
        /// items keep their library parent, so the BoxSet parent check in OnItemAdded/Removed
        /// never matches. Each changed item is reported individually, which is what the
        /// collection.items.added / collection.items.removed event ids are for.
        /// </summary>
        private void NotifyCollectionMembershipChanged(CollectionModifiedEventArgs e, bool added)
        {
            try
            {
                if (!GetOptions().NotificationOptions.EnableCollectionNotification)
                {
                    return;
                }

                if (e?.Collection is null || e.ItemsChanged is null)
                {
                    return;
                }

                foreach (var itemId in e.ItemsChanged)
                {
                    var item = _libraryManager.GetItemById(itemId);

                    if (item is null)
                    {
                        continue;
                    }

                    NotificationApi.CollectionItemUpdateSendNotification(e.Collection, item, added);
                }
            }
            catch (Exception ex)
            {
                // Event handlers must never throw, but failures need to be visible.
                Logger.ErrorException("Plugin collection event handler failed", ex);
            }
        }

        private void OnItemUpdated(object sender, ItemChangeEventArgs e)
        {
            ItemBlacklist.InvalidateInstanceCache();
            SyncItemSidecars(e.Item);

            try
            {
                HandleItemUpdatedNotifications(e);
            }
            catch (Exception ex)
            {
                // Event handlers must never throw, but failures need to be visible.
                Logger.ErrorException("Plugin event handler failed", ex);
            }
        }

        private void HandleItemUpdatedNotifications(ItemChangeEventArgs e)
        {
            var options = GetOptions().NotificationOptions;
            var reason = e.UpdateReason;
            var metadataUpdated = IsMetadataChange(reason);

            if (e.Item is BoxSet boxSet)
            {
                if (options.EnableCollectionNotification && metadataUpdated)
                {
                    NotificationApi.CollectionUpdatedSendNotification(boxSet);
                }

                return;
            }

            if (!options.EnableMetadataNotification && !options.EnableImageNotification)
            {
                return;
            }

            if (!IsNotifiable(e.Item))
            {
                return;
            }

            if (options.EnableMetadataNotification && metadataUpdated)
            {
                SendMetadataDiffNotification(e.Item);
            }

            if (options.EnableImageNotification && (reason & ItemUpdateType.ImageUpdate) != 0)
            {
                NotificationApi.ImageUpdateSendNotification(e.Item);
            }
        }

        private static bool IsMetadataChange(ItemUpdateType reason)
        {
            const ItemUpdateType metadataMask = ItemUpdateType.MetadataImport | ItemUpdateType.MetadataDownload |
                                                ItemUpdateType.MetadataEdit;

            return (reason & metadataMask) != 0;
        }

        /// <summary>
        /// Types whose metadata or artwork changes are worth a notification. Folders, people and
        /// other derived entries are skipped. Audio and Movie/Episode/Season all derive from
        /// Video, which is why the pattern covers four of the six cases.
        /// </summary>
        private static bool IsNotifiable(BaseItem item)
        {
            switch (item)
            {
                case Video _:
                case Series _:
                case MusicAlbum _:
                    return true;
                default:
                    return false;
            }
        }

        private void SendMetadataDiffNotification(BaseItem item)
        {
            var id = item.InternalId;
            var before = NotificationApi.TakeSnapshot(id);

            var after = MetadataSnapshot.FromItem(item);

            var changes = MetadataDiff.Compare(before?.Values, after?.Values);
            NotificationApi.MetadataUpdateSendNotification(item, changes);
        }

        private void OnUserDataSaved(object sender, UserDataSaveEventArgs e)
        {
            if (e.UserData?.IsFavorite != true)
            {
                return;
            }

            if (TryFavoriteFingerprintOnFavorite(e))
            {
                return;
            }

            if (!_currentCatchupMode || !IsCatchupTaskSelected(CatchupTask.MediaInfo))
            {
                return;
            }

            if (_currentEnableFavoriteCatchupPriority)
            {
                QueueManager.TryEnqueueMediaInfo(e.Item, true);
                return;
            }

            QueueManager.TryEnqueueMediaInfo(e.Item);
        }

        private bool TryFavoriteFingerprintOnFavorite(UserDataSaveEventArgs e)
        {
            if (!_currentUnlockIntroSkip || !_currentCatchupMode)
            {
                return false;
            }

            if (!IsCatchupTaskSelected(CatchupTask.Fingerprint))
            {
                return false;
            }

            if (!(e.Item is Episode || e.Item is Series))
            {
                return false;
            }

            if (!FingerprintApi.IsLibraryInScope(e.Item))
            {
                return false;
            }

            if (_currentEnableFavoriteCatchupPriority)
            {
                QueueManager.FavoriteFingerprintItemQueue.Enqueue(e.Item);
            }
            else
            {
                QueueManager.FingerprintItemQueue.Enqueue(e.Item);
            }

            return true;
        }

        // ------------------------------------------------------------------------------------
        // Public surface
        // ------------------------------------------------------------------------------------

        public ImageFormat ThumbImageFormat => ImageFormat.Png;

        public override Guid Id
        {
            get { return _id; }
        }

        public override string Description => LocalizedOrDefault("Plugin_Description",
            "Extract MediaInfo and Enable IntroSkip");

        public sealed override string Name => LocalizedOrDefault("Plugin_Name", "Strm Assistant");

        public string CurrentVersion
        {
            get
            {
                var assemblyName = Assembly.GetExecutingAssembly().GetName();
                return assemblyName.Version?.ToString();
            }
        }

        /// <summary>
        /// Reads a localized string, falling back to the neutral text when the satellite resource
        /// for the current culture has not been loaded yet.
        /// </summary>
        private string LocalizedOrDefault(string key, string fallback)
        {
            var text = Properties.Resources.ResourceManager.GetString(key, DefaultUICulture);
            return text ?? fallback;
        }

        // HTTP 头只能是 ASCII；Name 已本地化为中文，不能直接拼进 User-Agent
        public string UserAgent => $"StrmAssistantLite/{CurrentVersion}";

        public CultureInfo DefaultUICulture => new CultureInfo("zh-CN");

        public bool DebugMode;

        /// <summary>
        /// True only while the Harmony mod is actually operational. When Harmony cannot install
        /// its hooks (or the mandatory ffprobe patches fail) every exclusive feature must be
        /// presented as unavailable instead of pretending to run.
        /// </summary>
        public bool IsModSupported => PatchManager.IsModOperational;

        /// <summary>
        /// True only when the engine is operational AND the ExclusiveExtract patch group itself
        /// is still installed on its default approach. An unrelated optional patch (Beautify,
        /// EnhanceMissingEpisodes, NoBoxsets, ...) failing must not change this.
        /// </summary>
        public bool IsExclusiveExtractSupported =>
            ModAvailability.IsFeatureAvailable(IsModSupported,
                PatchManager.ExclusiveExtract?.PatchTracker.IsAvailable ?? false);

        /// <summary>
        /// True only when the engine is operational AND the DeepDelete patch group itself is
        /// still installed on its default approach.
        /// </summary>
        public bool IsDeepDeleteSupported =>
            ModAvailability.IsFeatureAvailable(IsModSupported,
                PatchManager.DeepDelete?.PatchTracker.IsAvailable ?? false);

        public Stream GetThumbImage()
        {
            var resource = GetType().Namespace + ".Properties.thumb.png";
            return GetType().Assembly.GetManifestResourceStream(resource);
        }

        public PluginOptions GetPluginOptions()
        {
            return GetOptions();
        }

        /// <summary>
        /// Saves the current options without the console-style logging that OnOptionsSaved normally
        /// emits; used while the plugin is still constructing itself.
        /// </summary>
        public void SavePluginOptionsSuppress()
        {
            _currentSuppressOnOptionsSaved = true;

            var options = GetOptions();
            SaveOptions(options);
        }

        /// <summary>
        /// Persists the per-library intro detection fingerprint overrides edited on the plugin's
        /// own settings page. The scope sanitizing in <see cref="OnOptionsSaving"/> relies on
        /// transient library/user lists that only exist after the generic options page has been
        /// shown, so this targeted save skips it; the regular save pipeline (including
        /// <see cref="FingerprintApi.UpdateLibraryIntroDetectionFingerprintLength"/>) still runs,
        /// which makes the new values effective without a restart.
        /// </summary>
        public void SaveLibraryIntroDetectionFingerprintOptions(
            IEnumerable<LibraryIntroDetectionFingerprintOption> libraryOptions)
        {
            var collection = new LibraryIntroDetectionFingerprintOptionCollection();

            foreach (var option in libraryOptions.Select(SanitizedFingerprintOption))
            {
                collection.Add(option);
            }

            var options = GetPluginOptions();
            options.IntroSkipOptions.LibraryIntroDetectionFingerprintOptions = collection;

            _skipOptionsSanitizeOnce = true;
            // The verbose option logging in OnOptionsSaved resolves library/user names from lists
            // that are only populated when the generic settings page is shown, so suppress it for
            // this targeted save as well.
            _currentSuppressOnOptionsSaved = true;

            try
            {
                SaveOptions(options);
            }
            finally
            {
                _skipOptionsSanitizeOnce = false;
                _currentSuppressOnOptionsSaved = false;
            }
        }

        /// <summary>
        /// Copies one fingerprint override with its minutes clamped to the range the engine can
        /// use (2 to 20).
        /// </summary>
        private static LibraryIntroDetectionFingerprintOption SanitizedFingerprintOption(
            LibraryIntroDetectionFingerprintOption option)
        {
            var minutes = option.IntroDetectionFingerprintMinutes;
            minutes = Math.Max(2, Math.Min(20, minutes));

            return new LibraryIntroDetectionFingerprintOption
            {
                LibraryId = option.LibraryId,
                LibraryName = option.LibraryName,
                Override = option.Override,
                IntroDetectionFingerprintMinutes = minutes
            };
        }

        // ------------------------------------------------------------------------------------
        // Options pipeline
        // ------------------------------------------------------------------------------------

        protected override bool OnOptionsSaving(PluginOptions options)
        {
            if (!_skipOptionsSanitizeOnce)
            {
                new OptionSanitizer(options).Run();
            }

            return base.OnOptionsSaving(options);
        }

        protected override void OnOptionsSaved(PluginOptions options)
        {
            var suppress = _currentSuppressOnOptionsSaved;

            // Option-derived parsers (container/extension sets, blacklist wildcards, subtitle
            // patterns) are cached. Drop them so the next item sees the saved values.
            LibraryApi.InvalidateMediaExclusionCache();
            ItemBlacklist.InvalidateParsedCache();
            SubtitleBlacklist.InvalidateCache();

            ApplyCatchupOptions(options, suppress);
            ApplyNetworkOptions(options, suppress);
            ApplyExtractOptions(options, suppress);
            ApplyNotificationOptions(options, suppress);
            ApplyConcurrencyOptions(options);
            RefreshPersistFlags(options);
            ApplyIntroSkipOptions(options, suppress);
            ApplyExperienceOptions(options, suppress);
            ApplyMetadataOptions(options, suppress);
            ApplySearchLogging(options, suppress);
            ApplyExclusiveOptions(options, suppress);
            ApplyOptionalPatchOptions(options);

            SearchIndexService.OnOptionsSaved();
            ApplyDiscoverOptions(options);

            if (suppress)
            {
                _currentSuppressOnOptionsSaved = false;
            }

            base.OnOptionsSaved(options);
        }

        /// <summary>
        /// Writes one "&lt;option name&gt; is set to &lt;value&gt;" line to the plugin log.
        /// </summary>
        private void LogOption(string name, object value)
        {
            Logger.Info(name + " is set to {0}", value);
        }

        private void ApplyCatchupOptions(PluginOptions options, bool suppress)
        {
            var general = options.GeneralOptions;
            var extract = options.MediaInfoExtractOptions;

            var catchupMode = general.CatchupMode;
            var autoExtract = extract.AutoExtractOnItemAdded;

            var catchupChanged = Changed(ref _currentCatchupMode, catchupMode);
            var autoExtractChanged = Changed(ref _currentAutoExtractOnItemAdded, autoExtract);

            if (catchupMode)
            {
                if (catchupChanged)
                {
                    QueueManager.Initialize();
                }
            }
            else if (autoExtract)
            {
                // Auto-extract owns the media info worker while Catch-up Mode is off.
                QueueManager.EnsureMediaInfoProcessTaskStarted();
                // The fingerprint / episode-refresh workers only serve Catch-up Mode; stop them so
                // they do not keep running after Catch-up Mode is turned off.
                QueueManager.StopFingerprintAndEpisodeRefreshWorkers();
            }
            else if (catchupChanged || autoExtractChanged)
            {
                QueueManager.Dispose();
            }

            UpdateCatchupScope();
            _currentEnableFavoriteCatchupPriority = options.GeneralOptions.EnableFavoriteCatchupPriority;

            if (suppress)
            {
                return;
            }

            LogOption("CatchupMode", options.GeneralOptions.CatchupMode);
            LogOption("EnableFavoriteCatchupPriority", options.GeneralOptions.EnableFavoriteCatchupPriority);

            var scope = GetSelectedCatchupTaskDescription();
            LogOption("CatchupTaskScope", string.IsNullOrEmpty(scope) ? "EMPTY" : scope);
        }

        private void ApplyNetworkOptions(PluginOptions options, bool suppress)
        {
            if (suppress) return;

            var network = options.NetworkOptions;
            LogOption("EnableProxyServer", network.EnableProxyServer);

            if (network.EnableProxyServer)
            {
                // The credentials are masked: the option log is written verbatim, so a proxy URL
                // carrying a user name and secret would otherwise put the secret in the log.
                LogOption("ProxyServer", CommonUtility.MaskProxyUrl(network.ProxyServer));
                LogOption("ProxyMode", network.ProxyMode);

                if (network.ProxyMode == ProxyModeOption.Whitelist)
                {
                    LogOption("ProxyWhitelist", string.IsNullOrWhiteSpace(network.ProxyWhitelist) ? "EMPTY" : network.ProxyWhitelist);
                }
            }

            LogOption("LocalDiscoveryAddress", string.IsNullOrWhiteSpace(network.LocalDiscoveryAddress)
                    ? "EMPTY"
                    : network.LocalDiscoveryAddress);

            if (!string.Equals(_currentLocalDiscoveryAddress, network.LocalDiscoveryAddress,
                    StringComparison.Ordinal))
            {
                _currentLocalDiscoveryAddress = network.LocalDiscoveryAddress;
                Logger.Info("LocalDiscoveryAddress changed. Restart Emby to apply it.");
            }

            var separation = options.ExperienceEnhanceOptions.VersionFavoriteOptions
                .EnableCrossLibraryFavoriteSeparation;
            LogOption("EnableCrossLibraryFavoriteSeparation", separation);

            if (_currentCrossLibraryFavoriteSeparation != separation)
            {
                _currentCrossLibraryFavoriteSeparation = separation;
                Logger.Info("EnableCrossLibraryFavoriteSeparation changed. Restart Emby to apply it.");
            }
        }

        private void ApplyExtractOptions(PluginOptions options, bool suppress)
        {
            var extract = options.MediaInfoExtractOptions;

            if (!suppress)
            {
                LogExtractSettings(extract, options);
            }

        }

        /// <summary>
        /// Re-reads the persist mode after the log block, so the cached values are only replaced
        /// once the saved options are known to be intact.
        /// </summary>
        private void RefreshPersistFlags(PluginOptions options)
        {
            var mode = options.MediaInfoExtractOptions.PersistMediaInfoMode;

            _currentPersistMediaInfo = mode != PersistMediaInfoOption.None.ToString();
            _currentMediaInfoRestoreMode = mode == PersistMediaInfoOption.Restore.ToString();
        }

        private void LogExtractSettings(MediaInfoExtractOptions extract, PluginOptions options)
        {
            LogOption("IncludeExtra", extract.IncludeExtra);
            LogOption("CustomFfprobeArguments", string.IsNullOrWhiteSpace(extract.CustomFfprobeArguments) ? "EMPTY" : extract.CustomFfprobeArguments);
            LogOption("CustomFfmpegArguments", string.IsNullOrWhiteSpace(extract.CustomFfmpegArguments) ? "EMPTY" : extract.CustomFfmpegArguments);
            LogOption("SubtitleBlacklistLanguages", string.IsNullOrWhiteSpace(extract.SubtitleBlacklistLanguages)
                    ? "EMPTY"
                    : extract.SubtitleBlacklistLanguages);
            LogOption("SubtitleBlacklistTitles", string.IsNullOrWhiteSpace(extract.SubtitleBlacklistTitles) ? "EMPTY" : extract.SubtitleBlacklistTitles);
            LogOption("SubtitleBlacklistCodecs", string.IsNullOrWhiteSpace(extract.SubtitleBlacklistCodecs) ? "EMPTY" : extract.SubtitleBlacklistCodecs);
            LogOption("CustomFfmpegPath", string.IsNullOrWhiteSpace(extract.CustomFfmpegPath) ? "EMPTY" : extract.CustomFfmpegPath);

            if (!string.IsNullOrWhiteSpace(extract.CustomFfmpegPath))
            {
                System.Threading.Tasks.Task.Run(() => FfmpegApi.CheckCustomFfmpeg(_ffmpegManager, true));
            }

            LogOption("CropUltraWideScreenshots", extract.CropUltraWideScreenshots);
            LogOption("CropPortraitScreenshots", extract.CropPortraitScreenshots);
            LogOption("DetectHdrVivid", extract.DetectHdrVivid);
            LogOption("EnableImageCapture", extract.EnableImageCapture);
            LogOption("AutoExtractOnItemAdded", extract.AutoExtractOnItemAdded);
            LogOption("EnableDvP7LayerBadge", extract.EnableDvP7LayerBadge);
            LogOption("ScreenshotQuality", extract.ScreenshotQuality);
            LogOption("ScreenshotMaxWidth", extract.ScreenshotMaxWidth);
            LogOption("ScreenshotMaxHeight", extract.ScreenshotMaxHeight);

            var general = options.GeneralOptions;
            LogOption("MaxConcurrentCount", general.MaxConcurrentCount);
            LogOption("IntroDetectionMaxConcurrentCount", general.IntroDetectionMaxConcurrentCount);
            LogOption("CooldownDurationSeconds", general.CooldownDurationSeconds);
            LogOption("Tier2 MaxConcurrentCount", general.Tier2MaxConcurrentCount);

            LogOption("MediaInfoExtract - LibraryScope", DescribeLibraryScope(extract));
        }

        private static string DescribeLibraryScope(MediaInfoExtractOptions extract)
        {
            var scope = extract.LibraryScope;

            if (string.IsNullOrEmpty(scope))
            {
                return "ALL";
            }

            var names = new List<string>();
            var ids = scope.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (var id in ids)
            {
                foreach (var option in extract.LibraryList)
                {
                    if (option.Value == id && !string.IsNullOrEmpty(option.Name))
                    {
                        names.Add(option.Name);
                        break;
                    }
                }
            }

            return names.Count == 0 ? "ALL" : string.Join(", ", names);
        }

        private void ApplyNotificationOptions(PluginOptions options, bool suppress)
        {
            if (suppress) return;

            var notify = options.NotificationOptions;
            LogOption("EnableCollectionNotification", notify.EnableCollectionNotification);
            LogOption("EnableMetadataNotification", notify.EnableMetadataNotification);
            LogOption("EnableImageNotification", notify.EnableImageNotification);

            var extract = options.MediaInfoExtractOptions;
            LogOption("PersistMediaInfoMode", extract.PersistMediaInfoMode);
            LogOption("MediaInfoJsonRootFolder",
                string.IsNullOrEmpty(extract.MediaInfoJsonRootFolder) ? "EMPTY" : extract.MediaInfoJsonRootFolder);
        }

        private void ApplyConcurrencyOptions(PluginOptions options)
        {
            var general = options.GeneralOptions;

            if (Changed(ref _currentMaxConcurrentCount, general.MaxConcurrentCount))
            {
                QueueManager.UpdateMasterSemaphore(_currentMaxConcurrentCount);
            }

            if (Changed(ref _currentIntroDetectionMaxConcurrentCount, general.IntroDetectionMaxConcurrentCount))
            {
                QueueManager.UpdateFingerprintSemaphore(_currentIntroDetectionMaxConcurrentCount);
                FingerprintApi.PatchTimeout(_currentIntroDetectionMaxConcurrentCount);
            }

            if (Changed(ref _currentTier2ConcurrentCount, general.Tier2MaxConcurrentCount))
            {
                QueueManager.UpdateTier2Semaphore(_currentTier2ConcurrentCount);
            }

            LibraryApi.UpdateLibraryPathsInScope();
        }

        private void ApplyIntroSkipOptions(PluginOptions options, bool suppress)
        {
            var introSkip = options.IntroSkipOptions;
            var experience = options.ExperienceEnhanceOptions;

            var enableIntroSkip = Changed(ref _currentEnableIntroSkip, introSkip.EnableIntroSkip);
            var autoMarkPrevious =
                Changed(ref _currentAutoMarkPreviousEpisodesPlayed, experience.AutoMarkPreviousEpisodesPlayed);

            if (enableIntroSkip || autoMarkPrevious)
            {
                var monitorWanted = _currentEnableIntroSkip || _currentAutoMarkPreviousEpisodesPlayed;

                if (monitorWanted)
                {
                    PlaySessionMonitor.Initialize();
                }
                else
                {
                    PlaySessionMonitor.Dispose();
                }
            }

            UpdateIntroSkipPreferences();

            if (!suppress)
            {
                LogIntroSkipSettings(introSkip);
                LogIntroSkipScopes(introSkip);
            }

            RefreshPlaySessionScopes();

            if (!suppress)
            {
                LogMarkerSettings(introSkip);
            }

            _currentUnlockIntroSkip = introSkip.UnlockIntroSkip;
            FingerprintApi.UpdateLibraryPathsInScope();
            FingerprintApi.UpdateLibraryIntroDetectionFingerprintLength();
        }

        /// <summary>
        /// Pushes the saved library, user and client scopes into the play session monitor.
        /// </summary>
        private static void RefreshPlaySessionScopes()
        {
            var monitor = PlaySessionMonitor;
            monitor.UpdateLibraryPathsInScope();
            monitor.UpdateUsersInScope();
            monitor.UpdateClientInScope();
        }

        private void LogIntroSkipSettings(IntroSkipOptions introSkip)
        {
            LogOption("EnableIntroSkip", introSkip.EnableIntroSkip);
            LogOption("MaxIntroDurationSeconds", introSkip.MaxIntroDurationSeconds);
            LogOption("MaxCreditsDurationSeconds", introSkip.MaxCreditsDurationSeconds);
            LogOption("MinOpeningPlotDurationSeconds", introSkip.MinOpeningPlotDurationSeconds);
            LogOption("IntroMarkerMinDurationSeconds", introSkip.IntroMarkerMinDurationSeconds);
            LogOption("IntroMarkerMaxDurationSeconds", introSkip.IntroMarkerMaxDurationSeconds);
            LogOption("IntroMarkerPaddingSeconds", introSkip.IntroMarkerPaddingSeconds);
        }

        /// <summary>
        /// Scope and preference lines for intro skip, in the order the settings page lists them.
        /// </summary>
        private void LogIntroSkipScopes(IntroSkipOptions introSkip)
        {
            LogOption("IntroSkip - LibraryScope", DescribeScope(introSkip.LibraryScope, introSkip.LibraryList));
            LogOption("IntroSkip - UserScope", DescribeScope(introSkip.UserScope, introSkip.UserList));
            LogOption("IntroSkip - ClientScope", introSkip.ClientScope);

            var preferences = GetSelectedIntroSkipPreferenceDescription();
            LogOption("IntroSkipPreferences", string.IsNullOrEmpty(preferences) ? "EMPTY" : preferences);
        }

        private void LogMarkerSettings(IntroSkipOptions introSkip)
        {
            LogOption("UnlockIntroSkip", introSkip.UnlockIntroSkip);

            var scope = DescribeScope(introSkip.MarkerEnabledLibraryScope, introSkip.MarkerEnabledLibraryList);
            var anyLibrary = introSkip.MarkerEnabledLibraryList.Any(o => o.Value != "-1");

            LogOption("MarkerEnabledLibraryScope", string.IsNullOrEmpty(scope) ? (anyLibrary ? "ALL" : "EMPTY") : scope);

            LogOption("IntroDetectionFingerprintMinutes", introSkip.IntroDetectionFingerprintMinutes);

            var overrides = introSkip.LibraryIntroDetectionFingerprintOptions?.Overrides().ToList();

            LogOption("LibraryIntroDetectionFingerprintOverrides", overrides?.Count > 0
                    ? string.Join(", ", overrides.Select(
                        o => (string.IsNullOrEmpty(o.LibraryName) ? o.LibraryId : o.LibraryName) + "=" +
                             o.IntroDetectionFingerprintMinutes))
                    : "NONE");
        }

        /// <summary>
        /// Renders a comma separated option value as the display names of the choices it selects;
        /// an empty selection renders as "ALL".
        /// </summary>
        private static string DescribeScope(string value,
            IEnumerable<Emby.Web.GenericEdit.Common.EditorSelectOption> choices)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "ALL";
            }

            var picked = new List<string>();

            foreach (var id in value.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var choice in choices)
                {
                    if (choice.Value == id && !string.IsNullOrEmpty(choice.Name))
                    {
                        picked.Add(choice.Name);
                        break;
                    }
                }
            }

            return picked.Count == 0 ? "ALL" : string.Join(", ", picked);
        }

        private void ApplyExperienceOptions(PluginOptions options, bool suppress)
        {
            var experience = options.ExperienceEnhanceOptions;

            if (!suppress)
            {
                LogExperienceSettings(experience, options);
            }

            if (Changed(ref _currentMergeMultiVersion, experience.MergeMultiVersion))
            {
                if (_currentMergeMultiVersion)
                {
                    PatchManager.UnlockMultiVersionLimit?.Patch();
                }
                else
                {
                    PatchManager.UnlockMultiVersionLimit?.Unpatch();
                }
            }
        }

        private void LogExperienceSettings(ExperienceEnhanceOptions experience, PluginOptions options)
        {
            LogOption("MergeMultiVersion", experience.MergeMultiVersion);
            LogOption("MergeMoviesPreference", EnumExtensions.GetDescription(experience.MergeMoviesPreference));
            LogOption("MergeSeriesPreference", EnumExtensions.GetDescription(experience.MergeSeriesPreference));
            LogOption("MaxMultiVersionMergeCount", options.GeneralOptions.MaxMultiVersionMergeCount);
            LogOption("AutoMarkPreviousEpisodesPlayed", experience.AutoMarkPreviousEpisodesPlayed);
            LogOption("EnhanceNotification", experience.EnhanceNotification);
            LogOption("NaturalSort", experience.NaturalSort);
            LogOption("EnforceLibraryOrder", experience.EnforceLibraryOrder);
            LogOption("LogNewestFirst", experience.LogNewestFirst);
            LogOption("MultiSelectActions", experience.MultiSelectActions);
            LogOption("HidePersonNoImage", experience.HidePersonNoImage);
            LogOption("HideSearchSuggestions", options.SearchOptions.HideSearchSuggestions);
            LogOption("SuppressPluginUpdates", experience.SuppressPluginUpdates);
            LogOption("DeepDelete", options.GeneralOptions.DeepDelete);
            LogOption("BeautifyMissingMetadata", experience.BeautifyMissingMetadata);
            LogOption("BeautifyMissingMetadataLibraryScope", string.IsNullOrEmpty(experience.BeautifyMissingMetadataLibraryScope)
                    ? "ALL"
                    : experience.BeautifyMissingMetadataLibraryScope);
            LogOption("EnhanceMissingEpisodes", experience.EnhanceMissingEpisodes);
            LogOption("NoBoxsetsAutoCreation", experience.NoBoxsetsAutoCreation);
        }

        private void ApplyMetadataOptions(PluginOptions options, bool suppress)
        {
            var metadata = options.MetadataEnhanceOptions;

            _currentNewLibraryMovieDb = metadata.NewLibraryMovieDb;

            if (!suppress)
            {
                LogMetadataSettings(options);
                LogMovieDbSettings(metadata, options);
            }

            if (MovieDbSettingsChanged(options))
            {
                SnapshotMovieDbSettings(options);
                MovieDbApi.Initialize();
            }

            LocalMetadataSource.ApplyOptions(options);
            UnifiedRatingService.ApplyOptions(options);
        }

        private void LogMetadataSettings(PluginOptions options)
        {
            var metadata = options.MetadataEnhanceOptions;
            LogOption("NewLibraryMovieDb", metadata.NewLibraryMovieDb);
            LogOption("ChineseMetadataOrder", metadata.ChineseMetadataOrder);
            LogOption("ConvertSimplifiedToTraditional", metadata.ConvertSimplifiedToTraditional);
            LogOption("PreferTraditionalChinese", metadata.PreferTraditionalChinese);
            LogOption("DistinguishChinesePosters", metadata.DistinguishChinesePosters);
            LogOption("PreferOriginalPoster", metadata.PreferOriginalPoster);
        }

        private void LogMovieDbSettings(MetadataEnhanceOptions metadata, PluginOptions options)
        {
            LogOption("EnableDoubanSupplement", metadata.EnableDoubanSupplement);
            LogOption("EnableDoubanRecommendations", metadata.EnableDoubanRecommendations);
            LogOption("DoubanRequestIntervalSeconds", metadata.DoubanRequestIntervalSeconds);
            LogOption("EnableDoubanCast", metadata.EnableDoubanCast);
            LogOption("EnableDoubanSeason", metadata.EnableDoubanSeason);
            LogOption("EnableLocalMovieDb", metadata.EnableLocalMovieDb);
            LogOption("LocalMovieDbUrl", string.IsNullOrWhiteSpace(metadata.LocalMovieDbUrl) ? "EMPTY" : metadata.LocalMovieDbUrl);
            LogOption("EnableAltMovieDbUrl", metadata.EnableAltMovieDbUrl);
            LogOption("AltMovieDbApiUrl", string.IsNullOrWhiteSpace(metadata.AltMovieDbApiUrl) ? "EMPTY" : metadata.AltMovieDbApiUrl);
            LogOption("AltMovieDbImageUrl", string.IsNullOrWhiteSpace(metadata.AltMovieDbImageUrl) ? "EMPTY" : metadata.AltMovieDbImageUrl);
            LogOption("EnableMovieDbCache", metadata.EnableMovieDbCache);
            LogOption("MovieDbCacheTtlDays", metadata.MovieDbCacheTtlDays);
            LogOption("MovieDbCacheMaxSizeMb", metadata.MovieDbCacheMaxSizeMb);
            LogOption("MovieDbEpisodeGroup", metadata.MovieDbEpisodeGroup);
            LogOption("EpisodeGroupLibraryScope", string.IsNullOrWhiteSpace(metadata.EpisodeGroupLibraryScope) ? "ALL" : metadata.EpisodeGroupLibraryScope);
            LogOption("EnableLocalMetadataSource", options.EnableLocalMetadataSource);
            LogOption("LocalMetadataRoot", string.IsNullOrWhiteSpace(options.LocalMetadataRoot) ? "EMPTY" : options.LocalMetadataRoot);
            LogOption("LocalMetadataMode", options.LocalMetadataMode);
            LogOption("LocalMetadataAutoRefreshImages", options.LocalMetadataAutoRefreshImages);
            LogOption("EnableLocalEpisodeGroup", options.EnableLocalEpisodeGroup);
            LogOption("UnifiedRatingMode", options.UnifiedRatingMode);
            LogOption("UnifiedRatingTarget", string.IsNullOrWhiteSpace(options.UnifiedRatingTarget) ? "EMPTY" : options.UnifiedRatingTarget);
            LogOption("EnableCustomSpecialsOrder", options.EnableCustomSpecialsOrder);
        }

        private bool MovieDbSettingsChanged(PluginOptions options)
        {
            var metadata = options.MetadataEnhanceOptions;

            var cached = new object[]
            {
                _currentPreferTraditionalChinese, _currentEnableAltMovieDbUrl, _currentEnableLocalMovieDb,
                _currentEnableMovieDbCache, _currentEnableLocalMetadataSource, _currentDistinguishChinesePosters,
                _currentPreferOriginalPoster, _currentChineseMetadataOrder, _currentConvertSimplifiedToTraditional
            };

            var saved = new object[]
            {
                metadata.PreferTraditionalChinese, metadata.EnableAltMovieDbUrl, metadata.EnableLocalMovieDb,
                metadata.EnableMovieDbCache, options.EnableLocalMetadataSource, metadata.DistinguishChinesePosters,
                metadata.PreferOriginalPoster, metadata.ChineseMetadataOrder, metadata.ConvertSimplifiedToTraditional
            };

            return !cached.SequenceEqual(saved);
        }

        private void SnapshotMovieDbSettings(PluginOptions options)
        {
            var metadata = options.MetadataEnhanceOptions;

            Take(ref _currentPreferTraditionalChinese, metadata.PreferTraditionalChinese);
            Take(ref _currentEnableAltMovieDbUrl, metadata.EnableAltMovieDbUrl);
            Take(ref _currentEnableLocalMovieDb, metadata.EnableLocalMovieDb);
            Take(ref _currentEnableMovieDbCache, metadata.EnableMovieDbCache);
            Take(ref _currentEnableLocalMetadataSource, options.EnableLocalMetadataSource);
            Take(ref _currentDistinguishChinesePosters, metadata.DistinguishChinesePosters);
            Take(ref _currentPreferOriginalPoster, metadata.PreferOriginalPoster);
            Take(ref _currentChineseMetadataOrder, metadata.ChineseMetadataOrder);
            Take(ref _currentConvertSimplifiedToTraditional, metadata.ConvertSimplifiedToTraditional);
        }

        private void ApplySearchLogging(PluginOptions options, bool suppress)
        {
            if (suppress) return;

            var search = options.SearchOptions;
            LogOption("ChineseSearch", search.EnableChineseSearch);
            LogOption("PinyinSearch", search.PinyinSearch);
            LogOption("ConversionSearch", search.ConversionSearch);
            LogOption("AliasSearch", search.AliasSearch);
            LogOption("SmartRanking", search.SmartRanking);
            LogOption("TmdbAliasSearch", search.TmdbAliasSearch);
        }

        private void ApplyExclusiveOptions(PluginOptions options, bool suppress)
        {
            var extract = options.MediaInfoExtractOptions;

            if (!IsExclusiveExtractSupported && extract.ExclusiveExtract)
            {
                // The ExclusiveExtract patch group itself is not running; never let the saved
                // options claim that it is. This only looks at this feature's own tracker, so a
                // different optional patch failing cannot turn it off here.
                extract.ExclusiveExtract = false;
                Logger.Warn("ExclusiveExtract is unavailable ({0}); the option was turned off",
                    ModAvailability.ResolveUnavailableReason(IsModSupported, PatchManager.ModFailureReason,
                        PatchManager.ExclusiveExtract?.PatchTracker.FailureReason));
            }

            UpdateExclusiveControlFeatures(extract);

            if (!suppress)
            {
                LogOption("ExclusiveExtract", extract.ExclusiveExtract);

                var features = GetSelectedExclusiveFeatureDescription();
                LogOption("ExclusiveExtract - ControlFeatures", string.IsNullOrEmpty(features) ? "EMPTY" : features);
            }

            if (Changed(ref _currentExclusiveExtract, extract.ExclusiveExtract))
            {
                if (_currentExclusiveExtract)
                {
                    PatchManager.ExclusiveExtract?.Patch();
                }
                else
                {
                    PatchManager.ExclusiveExtract?.Unpatch();
                }
            }
        }

        private void ApplyOptionalPatchOptions(PluginOptions options)
        {
            var experience = options.ExperienceEnhanceOptions;

            ToggleOptionalPatch(experience.BeautifyMissingMetadata, _currentBeautifyMissingMetadata,
                onChanged: value => _currentBeautifyMissingMetadata = value,
                apply: () =>
                {
                    if (BeautifyMissingMetadata.Instance is null)
                    {
                        _ = new BeautifyMissingMetadata();
                    }
                    else
                    {
                        BeautifyMissingMetadata.Instance.Patch();
                    }
                },
                revert: () => BeautifyMissingMetadata.Instance?.Unpatch());

            ToggleOptionalPatch(experience.EnhanceMissingEpisodes, _currentEnhanceMissingEpisodes,
                onChanged: value => _currentEnhanceMissingEpisodes = value,
                apply: () =>
                {
                    if (EnhanceMissingEpisodes.Instance is null)
                    {
                        _ = new EnhanceMissingEpisodes();
                    }
                    else
                    {
                        EnhanceMissingEpisodes.Instance.Patch();
                    }
                },
                revert: () => EnhanceMissingEpisodes.Instance?.Unpatch());

            ToggleOptionalPatch(experience.NoBoxsetsAutoCreation, _currentNoBoxsetsAutoCreation,
                onChanged: value => _currentNoBoxsetsAutoCreation = value,
                apply: () =>
                {
                    if (NoBoxsetsAutoCreation.Instance is null)
                    {
                        _ = new NoBoxsetsAutoCreation();
                    }
                    else
                    {
                        NoBoxsetsAutoCreation.Instance.Patch();
                    }
                },
                revert: () => NoBoxsetsAutoCreation.Instance?.Unpatch());

            ApplyDeepDeleteOptions(options);
        }

        private static void ToggleOptionalPatch(bool wanted, bool current, Action<bool> onChanged, Action apply,
            Action revert)
        {
            if (wanted == current)
            {
                return;
            }

            onChanged(wanted);

            if (wanted)
            {
                apply();
            }
            else
            {
                revert();
            }
        }

        private void ApplyDeepDeleteOptions(PluginOptions options)
        {
            var general = options.GeneralOptions;

            if (!IsDeepDeleteSupported && general.DeepDelete)
            {
                // Deep Delete's own hook could not be installed; do not leave it enabled. Only
                // this tracker's availability is consulted, so an unrelated patch failing does
                // not turn DeepDelete off and cannot rewrite the user's config.
                general.DeepDelete = false;
                Logger.Warn("DeepDelete is unavailable ({0}); the option was turned off",
                    ModAvailability.ResolveUnavailableReason(IsModSupported, PatchManager.ModFailureReason,
                        PatchManager.DeepDelete?.PatchTracker.FailureReason));
            }

            if (!Changed(ref _currentDeepDelete, general.DeepDelete))
            {
                return;
            }

            if (_currentDeepDelete)
            {
                PatchManager.DeepDelete?.Patch();
            }
            else
            {
                PatchManager.DeepDelete?.Unpatch();
            }
        }

        /// <summary>
        /// 探索发现频道：设置一保存就生效（频道每次请求都读选项），并清理改名后残留的频道实体。
        /// </summary>
        private void ApplyDiscoverOptions(PluginOptions options)
        {
            var channelName = options.DiscoverOptions?.ChannelName;

            DiscoverApi?.RemoveStaleChannel(_currentDiscoverChannelName);
            _currentDiscoverChannelName = channelName;
            DiscoverApi?.InvalidateCollections();
        }

        // ------------------------------------------------------------------------------------
        // Settings page
        // ------------------------------------------------------------------------------------

        protected override PluginOptions OnBeforeShowUI(PluginOptions options)
        {
            var ui = new SettingsPageBuilder(this, options, _libraryManager);
            ui.Build();

            return base.OnBeforeShowUI(options);
        }

        private static PluginPageInfo _pluginPageInfo;

        protected override void OnCreatePageInfo(PluginPageInfo pageInfo)
        {
            _pluginPageInfo = pageInfo;

            var title = TitleText();

            pageInfo.Name = Name;
            pageInfo.DisplayName = title;

            // Sidebar entry: a video icon that opens the settings page from the main menu.
            pageInfo.MenuIcon = "video_settings";
            pageInfo.EnableInMainMenu = true;

            base.OnCreatePageInfo(pageInfo);
        }

        /// <summary>
        /// The localized settings page title, resolved for the plugin's default UI culture (or the
        /// current thread culture before the plugin instance exists).
        /// </summary>
        private static string TitleText()
        {
            var culture = Instance?.DefaultUICulture ?? System.Globalization.CultureInfo.CurrentUICulture;
            return Properties.Resources.ResourceManager.GetString("PluginOptions_EditorTitle_Strm_Assistant",
                culture);
        }

        /// <summary>
        /// 插件加载瞬间卫星资源可能尚未就绪，侧栏显示名会被固定成中性资源（英文）。
        /// 启动后再按当前 UI 文化重算一次，Emby 缓存的是同一个 PluginPageInfo 对象，改属性即生效。
        /// </summary>
        internal static void RefreshPageInfoDisplayName()
        {
            var info = _pluginPageInfo;

            if (info == null)
            {
                return;
            }

            try
            {
                Properties.Resources.ResetCachedResources();

                var text = TitleText();

                if (!string.IsNullOrEmpty(text))
                {
                    info.DisplayName = text;
                }
            }
            catch (Exception e)
            {
                // expected: refreshing the display name must not affect plugin functionality.
                Instance?.Logger?.Debug("Plugin - Failed to refresh page info display name" +
                                        Environment.NewLine + e);
            }
        }

        /// <summary>
        /// 关于区显示的版本行。只展示干净的「版本 + 适配的 Emby 版本」，不再输出内部构建标记与提交哈希。
        /// </summary>
        internal static string VersionText()
        {
            return GetVersionHash();
        }

        private static string GetVersionHash()
        {
            var running = Assembly.GetExecutingAssembly().GetName().Version;
            var text = running == null ? "?" : running.ToString();

            var suffix = text.EndsWith(".0.0") ? 4 : text.EndsWith(".0") ? 2 : 0;

            if (suffix > 0)
            {
                text = text.Remove(text.Length - suffix);
            }

            return string.Concat("v", text);
        }
    }
}