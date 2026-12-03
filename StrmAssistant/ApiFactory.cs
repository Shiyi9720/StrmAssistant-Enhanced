using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Notifications;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

using StrmAssistant.Common;
using StrmAssistant.IntroSkip;
using StrmAssistant.ScheduledTask;
using StrmAssistant.Web.Helper;

namespace StrmAssistant
{
    /// <summary>
    /// Builds and publishes the plugin's service objects. Kept out of <see cref="Plugin"/> so the
    /// constructor reads as a list of stages instead of a wall of <c>new</c> expressions.
    /// <para>
    /// Every assignment publishes through the plugin's static property, which is the same object
    /// the rest of the plugin (and its Harmony patches) read, so the order below is also the order
    /// in which those statics become usable: library and media info first, then the metadata and
    /// artwork services, then the catalog helpers.
    /// </para>
    /// <para>
    /// Constructor arguments are passed by name. Several Emby services share a parameter type
    /// (two different "manager" interfaces, three path-like strings), and a positional call would
    /// still compile if two of them were swapped.
    /// </para>
    /// </summary>
    internal sealed class ApiFactory
    {
        private readonly Plugin _plugin;

        // Server objects the services below need; each is used by one or two services only.
        private readonly IApplicationPaths _applicationPaths;
        private readonly IServerApplicationPaths _serverApplicationPaths;
        private readonly IServerApplicationHost _serverApplicationHost;

        // Image processing (thumbnails and disc artwork).
        private readonly IImageProcessor _imageProcessor;

        // Configuration and persistence.
        private readonly IServerConfigurationManager _configurationManager;
        private readonly IItemRepository _itemRepository;
        private readonly ILibraryMonitor _libraryMonitor;

        // Media pipeline.
        private readonly IMediaSourceManager _mediaSourceManager;
        private readonly IMediaMountManager _mediaMountManager;
        private readonly IMediaProbeManager _mediaProbeManager;
        private readonly IMediaEncoder _mediaEncoder;
        private readonly IImageExtractionManager _imageExtractionManager;

        // Notifications.
        private readonly INotificationManager _notificationManager;

        public ApiFactory(Plugin plugin, IApplicationPaths applicationPaths,
            IServerApplicationPaths serverApplicationPaths, IServerApplicationHost serverApplicationHost,
            IServerConfigurationManager configurationManager, IItemRepository itemRepository,
            INotificationManager notificationManager, ILibraryMonitor libraryMonitor,
            IMediaSourceManager mediaSourceManager, IMediaMountManager mediaMountManager,
            IMediaProbeManager mediaProbeManager, IMediaEncoder mediaEncoder,
            IImageExtractionManager imageExtractionManager, IImageProcessor imageProcessor)
        {
            _plugin = plugin;
            _applicationPaths = applicationPaths;
            _serverApplicationPaths = serverApplicationPaths;
            _serverApplicationHost = serverApplicationHost;
            _configurationManager = configurationManager;
            _itemRepository = itemRepository;
            _notificationManager = notificationManager;
            _libraryMonitor = libraryMonitor;
            _mediaSourceManager = mediaSourceManager;
            _mediaMountManager = mediaMountManager;
            _mediaProbeManager = mediaProbeManager;
            _mediaEncoder = mediaEncoder;
            _imageExtractionManager = imageExtractionManager;
            _imageProcessor = imageProcessor;
        }

        /// <summary>
        /// First phase: the library, media info and per-media-type services. The plugin runs its
        /// static service initialisers between the two phases, exactly as it did when the whole
        /// construction sat in the Plugin constructor.
        /// </summary>
        public void BuildCore()
        {
            BuildScannerServices(new CoreServices(_plugin));
        }

        /// <summary>
        /// Second phase: metadata, artwork, playback, notification and catalog services.
        /// </summary>
        public void BuildRest()
        {
            BuildContentServices(new CoreServices(_plugin));
        }

        /// <summary>
        /// The library, media info and per-media-type services that exist for every install.
        /// </summary>
        private void BuildScannerServices(CoreServices core)
        {
            var ffmpeg = FfmpegApi.WrapFfmpegManager(core.Ffmpeg);

            Plugin.LibraryApi = new LibraryApi(
                libraryManager: core.LibraryManager,
                providerManager: core.ProviderManager,
                fileSystem: core.FileSystem,
                mediaMountManager: _mediaMountManager,
                userManager: core.UserManager);

            Plugin.MediaInfoApi = new MediaInfoApi(
                libraryManager: core.LibraryManager,
                fileSystem: core.FileSystem,
                providerManager: core.ProviderManager,
                mediaSourceManager: _mediaSourceManager,
                itemRepository: _itemRepository,
                jsonSerializer: core.JsonSerializer,
                libraryMonitor: _libraryMonitor);

            Plugin.DiscMediaInfoApi = new DiscMediaInfoApi(
                mediaProbeManager: _mediaProbeManager,
                libraryManager: core.LibraryManager,
                itemRepository: _itemRepository);

            Plugin.DistributedExtractApi = new DistributedExtractApi(
                httpClient: core.HttpClient,
                jsonSerializer: core.JsonSerializer,
                mediaProbeManager: _mediaProbeManager,
                libraryManager: core.LibraryManager,
                itemRepository: _itemRepository,
                imageExtractionManager: _imageExtractionManager,
                ffmpegManager: ffmpeg,
                mediaEncoder: _mediaEncoder,
                applicationPaths: _applicationPaths,
                fileSystem: core.FileSystem,
                serverApplicationHost: _serverApplicationHost);

            Plugin.ChapterApi = new ChapterApi(
                libraryManager: core.LibraryManager,
                itemRepository: _itemRepository);

            Plugin.FingerprintApi = new FingerprintApi(
                libraryManager: core.LibraryManager,
                fileSystem: core.FileSystem,
                applicationPaths: _applicationPaths,
                ffmpegManager: ffmpeg,
                mediaEncoder: _mediaEncoder,
                mediaMountManager: _mediaMountManager,
                jsonSerializer: core.JsonSerializer,
                itemRepository: _itemRepository,
                serverApplicationHost: _serverApplicationHost);

            Plugin.PlaySessionMonitor = new PlaySessionMonitor(
                libraryManager: core.LibraryManager,
                userManager: core.UserManager,
                userDataManager: core.UserDataManager,
                sessionManager: core.SessionManager);

            Plugin.NotificationApi = new NotificationApi(
                notificationManager: _notificationManager,
                userManager: core.UserManager,
                sessionManager: core.SessionManager,
                libraryManager: core.LibraryManager);

            Plugin.SubtitleApi = new SubtitleApi(
                libraryManager: core.LibraryManager,
                fileSystem: core.FileSystem,
                mediaProbeManager: _mediaProbeManager,
                localizationManager: core.LocalizationManager,
                itemRepository: _itemRepository);
        }

        /// <summary>
        /// Metadata, artwork, playback and notification services.
        /// </summary>
        private void BuildContentServices(CoreServices core)
        {
            Plugin.MovieDbApi = new MovieDbApi(
                libraryManager: core.LibraryManager,
                providerManager: core.ProviderManager);

            Plugin.MetadataApi = new MetadataApi(
                libraryManager: core.LibraryManager,
                fileSystem: core.FileSystem,
                configurationManager: _configurationManager,
                localizationManager: core.LocalizationManager,
                jsonSerializer: core.JsonSerializer,
                httpClient: core.HttpClient);

            Plugin.VideoThumbnailApi = new VideoThumbnailApi(
                libraryManager: core.LibraryManager,
                fileSystem: core.FileSystem,
                imageExtractionManager: _imageExtractionManager,
                itemRepository: _itemRepository,
                mediaMountManager: _mediaMountManager,
                applicationPaths: _serverApplicationPaths,
                libraryMonitor: _libraryMonitor,
                ffmpegManager: core.Ffmpeg,
                imageProcessor: _imageProcessor,
                serverApplicationHost: _serverApplicationHost);

            Plugin.VersionPlaybackApi = new VersionPlaybackApi(
                sessionManager: core.SessionManager,
                jsonSerializer: core.JsonSerializer);
            Plugin.VersionPlaybackApi.Initialize();

            Plugin.VersionFavoriteApi = new VersionFavoriteApi(jsonSerializer: core.JsonSerializer);
            Plugin.BoxSetHomeVisibilityStore = new BoxSetHomeVisibilityStore(jsonSerializer: core.JsonSerializer);

            Plugin.DoubanApi = new DoubanApi(
                providerManager: core.ProviderManager,
                fileSystem: core.FileSystem,
                libraryManager: core.LibraryManager,
                jsonSerializer: core.JsonSerializer,
                httpClient: core.HttpClient);

            Plugin.DoubanCacheApi = new DoubanCacheApi(
                jsonSerializer: core.JsonSerializer,
                httpClient: core.HttpClient);

            Plugin.DiscoverApi = new DiscoverApi(
                libraryManager: core.LibraryManager,
                userDataManager: core.UserDataManager,
                taskManager: core.TaskManager,
                appHost: _serverApplicationHost);

            Plugin.IntroDbApi = new IntroDbApi(
                libraryManager: core.LibraryManager,
                itemRepository: _itemRepository,
                jsonSerializer: core.JsonSerializer,
                httpClient: core.HttpClient);

            Plugin.FingerprintLibraryApi = new FingerprintLibraryApi(
                libraryManager: core.LibraryManager,
                jsonSerializer: core.JsonSerializer);

            Plugin.SearchIndexService = new SearchIndexService(
                libraryManager: core.LibraryManager,
                jsonSerializer: core.JsonSerializer,
                httpClient: core.HttpClient);

            ShortcutMenuHelper.Initialize(_configurationManager);
        }

        /// <summary>
        /// The constructor arguments every service above needs, kept in one place.
        /// </summary>
        private sealed class CoreServices
        {
            public CoreServices(Plugin plugin)
            {
                LibraryManager = plugin.LibraryManager;
                ProviderManager = plugin.ProviderManager;
                FileSystem = plugin.FileSystem;
                UserManager = plugin.UserManager;
                UserDataManager = plugin.UserDataManager;
                SessionManager = plugin.SessionManager;
                LocalizationManager = plugin.LocalizationManager;
                JsonSerializer = plugin.JsonSerializer;
                HttpClient = plugin.HttpClient;
                Ffmpeg = plugin.FfmpegManager;
                TaskManager = plugin.TaskManager;
            }

            public ILibraryManager LibraryManager { get; }

            public IProviderManager ProviderManager { get; }

            public IFileSystem FileSystem { get; }

            public IUserManager UserManager { get; }

            public IUserDataManager UserDataManager { get; }

            public ISessionManager SessionManager { get; }

            public ILocalizationManager LocalizationManager { get; }

            public IJsonSerializer JsonSerializer { get; }

            public IHttpClient HttpClient { get; }

            public IFfmpegManager Ffmpeg { get; }

            public ITaskManager TaskManager { get; }
        }
    }
}