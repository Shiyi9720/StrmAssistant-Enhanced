using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Threading;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;

namespace StrmAssistant.Common
{
    public class MediaInfoApi
    {
        private const string MediaInfoFileExtension = "-mediainfo.json";

        private readonly ILogger _logger;
        private readonly IFileSystem _fileSystem;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly IMediaSourceManager _mediaSourceManager;
        private readonly IItemRepository _itemRepository;
        private readonly IProviderManager _providerManager;
        private readonly ILibraryManager _libraryManager;

        private readonly bool _fallbackApproach;
        private readonly bool _getStaticMediaSourcesWithCancellationToken;
        private readonly MethodInfo _getStaticMediaSources;
        private Dictionary<string, bool> _alwaysIgnoreFiles;

        public MediaInfoApi(ILibraryManager libraryManager, IFileSystem fileSystem, IProviderManager providerManager,
            IMediaSourceManager mediaSourceManager, IItemRepository itemRepository, IJsonSerializer jsonSerializer,
            ILibraryMonitor libraryMonitor)
        {
            var plugin = Plugin.Instance;
            _logger = plugin.Logger;
            _fileSystem = fileSystem;
            _jsonSerializer = jsonSerializer;
            _mediaSourceManager = mediaSourceManager;
            _itemRepository = itemRepository;
            _providerManager = providerManager;
            _libraryManager = libraryManager;

            try
            {
                _getStaticMediaSources = FindStaticMediaSourcesMethod(mediaSourceManager);
                _getStaticMediaSourcesWithCancellationToken = _getStaticMediaSources?.GetParameters().Length == 10;
                _fallbackApproach = _getStaticMediaSources != null;
            }
            catch (Exception e)
            {
                LogDebugException(e);
            }

            if (_getStaticMediaSources is null)
            {
                _logger?.Warn($"{nameof(MediaInfoApi)} Init Failed");
            }

            try
            {
                ApplyLibraryMonitorIgnoreRules(libraryMonitor);
            }
            catch (Exception e)
            {
                LogDebugException(e);
                _logger?.Warn($"{nameof(MediaInfoApi)} Init Failed");
            }
        }

        internal sealed class MediaSourceWithChapters
        {
            public MediaSourceWithChapters()
            {
                Chapters = new List<ChapterInfo>();
            }

            public string EmbeddedImage { get; set; }
            public List<ChapterInfo> Chapters { get; set; }
            public MediaSourceInfo MediaSourceInfo { get; set; }
            public bool? ZeroFingerprintConfidence { get; set; }
            public string Album { get; set; }
            public string[] AlbumArtists { get; set; }
            public string[] Artists { get; set; }
        }

        private void LogDebugException(Exception e)
        {
            if (!Plugin.Instance.DebugMode) return;

            _logger?.Debug(e.Message + Environment.NewLine + e.StackTrace);
        }

        private void LogSerializationSuccess(string source, string path)
        {
            _logger?.Info("MediaInfoPersist - Serialization Success (" + source + "): " + path);
        }

        private void LogSerializationFailure(Exception e, string source, string path)
        {
            _logger?.ErrorException("MediaInfoPersist - Serialization Failed (" + source + "): " + path, e);
        }

        private void LogDeserializationSuccess(string source, string path)
        {
            _logger?.Info("MediaInfoPersist - Deserialization Success (" + source + "): " + path);
        }

        private void LogDeserializationSkipped(string source, string path)
        {
            _logger?.Info("MediaInfoPersist - Deserialization Skipped (" + source + "): " + path);
        }

        private void LogDeserializationFailure(Exception e, string source, string path)
        {
            _logger?.ErrorException("MediaInfoPersist - Deserialization Failed (" + source + "): " + path, e);
        }

        private void LogIntroMarkerFailure(Exception e, string source, string path)
        {
            _logger?.ErrorException("ChapterInfoPersist - Deserialization Failed (" + source + "): " + path, e);
        }

        private void LogIntroMarkerSuccess(string source, string path)
        {
            _logger?.Info("ChapterInfoPersist - Deserialization Success (" + source + "): " + path);
        }

        private void LogZeroFingerprintConfidence(string source, string path)
        {
            _logger?.Info("ChapterInfoPersist - Log Zero Fingerprint Confidence (" + source + "): " + path);
        }

        private void LogThumbnailRestoreSuccess(string source, string path)
        {
            _logger?.Info("ChapterInfoPersist - Video Thumbnail Restore Success (" + source + "): " + path);
        }

        private static MethodInfo FindStaticMediaSourcesMethod(IMediaSourceManager mediaSourceManager)
        {
            var managerType = mediaSourceManager.GetType();
            const string methodName = "GetStaticMediaSources";

            return managerType.GetMethod(methodName, BuildStaticMediaSourcesSignature(true))
                   ?? managerType.GetMethod(methodName, BuildStaticMediaSourcesSignature(false));
        }

        private static Type[] BuildStaticMediaSourcesSignature(bool withCancellationToken)
        {
            var signature = new List<Type>();
            signature.Add(typeof(BaseItem));
            signature.Add(typeof(bool));
            signature.Add(typeof(bool));
            signature.Add(typeof(bool));

            if (withCancellationToken)
            {
                signature.Add(typeof(bool));
            }

            signature.Add(typeof(BaseItem[]));
            signature.Add(typeof(LibraryOptions));
            signature.Add(typeof(DeviceProfile));
            signature.Add(typeof(User));

            if (withCancellationToken)
            {
                signature.Add(typeof(CancellationToken));
            }

            return signature.ToArray();
        }

        private void ApplyLibraryMonitorIgnoreRules(ILibraryMonitor libraryMonitor)
        {
            var serverAssembly = Assembly.Load("Emby.Server.Implementations");
            var monitorType = serverAssembly.GetType("Emby.Server.Implementations.IO.LibraryMonitor");

            var ignoreExtensionsField = monitorType?.GetField("_alwaysIgnoreExtensions",
                BindingFlags.Instance | BindingFlags.NonPublic);

            if (TryAppendJsonExtension(ignoreExtensionsField, libraryMonitor)) return;

            var ignoreFilesField = monitorType?.GetField("AlwaysIgnoreFiles",
                BindingFlags.Static | BindingFlags.NonPublic);
            _alwaysIgnoreFiles = ignoreFilesField?.GetValue(null) as Dictionary<string, bool>;
        }

        private static bool TryAppendJsonExtension(FieldInfo ignoreExtensionsField, ILibraryMonitor libraryMonitor)
        {
            if (!(ignoreExtensionsField?.GetValue(libraryMonitor) is string[] extensions)) return false;

            var extended = extensions.Concat(new[] { ".json" }).ToArray();
            ignoreExtensionsField.SetValue(libraryMonitor, extended);

            return true;
        }

        /// <summary>
        /// The direct manager call. The three false arguments pin the optional behaviour flags
        /// (full Blury/VFSS probing and live stream support) to the same values the reflection
        /// variant passes by name.
        /// </summary>
        private List<MediaSourceInfo> GetStaticMediaSourcesByApi(BaseItem entry, bool includeAlternateSources,
            LibraryOptions libraryOptions)
        {
            var probeFullChain = false;
            var enableVfssProbe = false;
            var supportsLiveStream = false;

            return _mediaSourceManager.GetStaticMediaSources(entry, includeAlternateSources, probeFullChain,
                enableVfssProbe, supportsLiveStream, null, libraryOptions, null, null, CancellationToken.None);
        }

        private List<MediaSourceInfo> GetStaticMediaSourcesByRef(BaseItem entry, bool includeAlternateSources,
            LibraryOptions libraryOptions)
        {
            var arguments = BuildStaticMediaSourceArguments(entry, includeAlternateSources, libraryOptions);

            return (List<MediaSourceInfo>)_getStaticMediaSources.Invoke(_mediaSourceManager, arguments);
        }

        private object[] BuildStaticMediaSourceArguments(BaseItem entry, bool includeAlternateSources,
            LibraryOptions libraryOptions)
        {
            var includeCancellationToken = _getStaticMediaSourcesWithCancellationToken;
            var arguments = new List<object> { entry, includeAlternateSources, false, false };

            if (includeCancellationToken) arguments.Add(false);

            arguments.AddRange(new object[] { null, libraryOptions, null, null });

            if (includeCancellationToken) arguments.Add(CancellationToken.None);

            return arguments.ToArray();
        }

        public List<MediaSourceInfo> GetStaticMediaSources(BaseItem item, bool enableAlternateMediaSources)
        {
            var libraryOptions = _libraryManager.GetLibraryOptions(item);

            var mediaSources = _fallbackApproach
                ? GetStaticMediaSourcesByRef(item, enableAlternateMediaSources, libraryOptions)
                : GetStaticMediaSourcesByApi(item, enableAlternateMediaSources, libraryOptions);

            NormalizeMediaSourcePaths(mediaSources);

            if (SubtitleBlacklist.IsConfigured)
            {
                RemoveBlacklistedSubtitleStreamsFromSources(mediaSources, "GetStaticMediaSources");
            }

            return mediaSources;
        }

        private static void NormalizeMediaSourcePaths(List<MediaSourceInfo> mediaSources)
        {
            if (mediaSources is null) return;

            foreach (var mediaSource in mediaSources)
            {
                mediaSource.Path = StrmUrlHelper.Normalize(mediaSource.Path);
            }
        }

        private void RemoveBlacklistedSubtitleStreamsFromSources(List<MediaSourceInfo> mediaSources, string source)
        {
            if (mediaSources is null) return;

            foreach (var mediaSource in mediaSources)
            {
                RemoveBlacklistedSubtitleStreams(mediaSource, source);
            }
        }

        public int RemoveBlacklistedSubtitleStreams(BaseItem item, string source)
        {
            if (!SubtitleBlacklist.IsConfigured || item is null) return 0;

            var mediaStreams = item.GetMediaStreams();

            if (mediaStreams is null || mediaStreams.Count == 0) return 0;

            var filter = SubtitleBlacklist.FromOptions();
            var removed = new List<MediaStream>();
            var remaining = new List<MediaStream>();

            foreach (var stream in mediaStreams)
            {
                if (filter.IsBlacklisted(stream))
                {
                    removed.Add(stream);
                }
                else
                {
                    remaining.Add(stream);
                }
            }

            if (removed.Count == 0) return 0;

            _itemRepository.SaveMediaStreams(item.InternalId, remaining, CancellationToken.None);
            item.MediaStreams = remaining;

            foreach (var stream in removed)
            {
                LogRemovedSubtitleStream(stream, source);
            }

            return removed.Count;
        }

        private int RemoveBlacklistedSubtitleStreams(MediaSourceInfo mediaSource, string source)
        {
            if (!SubtitleBlacklist.IsConfigured || mediaSource?.MediaStreams is null) return 0;

            var filter = SubtitleBlacklist.FromOptions();
            var removed = new List<MediaStream>();

            mediaSource.MediaStreams.RemoveAll(stream =>
            {
                if (!filter.IsBlacklisted(stream)) return false;

                removed.Add(stream);

                return true;
            });

            foreach (var stream in removed)
            {
                LogRemovedSubtitleStream(stream, source);
            }

            return removed.Count;
        }

        private void LogRemovedSubtitleStream(MediaStream stream, string source)
        {
            _logger?.Info("SubtitleBlacklist - Removed subtitle stream (" + source + "): language=" +
                         (stream.Language ?? "EMPTY") + ", title=" + (stream.Title ?? "EMPTY") + ", codec=" +
                         (stream.Codec ?? "EMPTY") + ", external=" + stream.IsExternal);
        }

        private const string HdrVividTag = "HDR Vivid";

        /// <summary>
        /// Emby has no first class HDR Vivid (CUVA 2094-10) support, so the only reliable way to
        /// identify it is reading the dynamic metadata side data of the first video frame with
        /// ffprobe. Matching videos get an "HDR Vivid" tag so they can be filtered and searched.
        /// </summary>
        public async Task<bool> DetectHdrVividAsync(Video video, CancellationToken cancellationToken)
        {
            if (video is null) return false;

            var options = Plugin.Instance?.GetPluginOptions().MediaInfoExtractOptions;

            if (options?.DetectHdrVivid != true) return false;

            if (video.Tags != null &&
                video.Tags.Any(t => string.Equals(t, HdrVividTag, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            var videoStream = video.GetMediaStreams().FirstOrDefault(s => s.Type == MediaStreamType.Video);

            // HDR Vivid always uses the PQ transfer function. Skip obvious SDR files, but still
            // probe when the transfer function is unknown.
            if (videoStream != null && !string.IsNullOrEmpty(videoStream.ColorTransfer) &&
                !string.Equals(videoStream.ColorTransfer, "smpte2084", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var inputPath = GetStaticMediaSources(video, false).FirstOrDefault()?.Path;

            if (string.IsNullOrEmpty(inputPath)) inputPath = video.Path;

            if (string.IsNullOrEmpty(inputPath)) return false;

            if (LibraryApi.IsFileShortcut(inputPath) && video.IsShortcut)
            {
                var mountedPath = await Plugin.LibraryApi.GetStrmMountPath(inputPath, cancellationToken)
                    .ConfigureAwait(false);

                if (!string.IsNullOrEmpty(mountedPath)) inputPath = mountedPath;
            }

            inputPath = StrmUrlHelper.Normalize(inputPath);

            if (string.IsNullOrEmpty(inputPath)) return false;

            var detected = await DetectHdrVividCoreAsync(inputPath, cancellationToken).ConfigureAwait(false);

            if (!detected) return false;

            _logger?.Info($"HdrVividDetect - HDR Vivid detected: {video.Name} - {video.Path}");

            video.SetTags((video.Tags ?? Array.Empty<string>())
                .Concat(new[] { HdrVividTag }).Distinct(StringComparer.OrdinalIgnoreCase));

            UpdateSingleItem(video, ItemUpdateType.MetadataEdit);

            return true;
        }

        internal static string BuildHdrVividProbeArguments(string inputPath)
        {
            inputPath = StrmUrlHelper.Normalize(inputPath);

            return "-hide_banner -loglevel error -select_streams v:0 -read_intervals %+#1 " +
                   "-show_entries frame=side_data_list -of default=noprint_wrappers=1 " +
                   $"\"{inputPath}\"";
        }

        internal static bool IsHdrVividProbeOutput(string output)
        {
            return !string.IsNullOrEmpty(output) &&
                   (output.IndexOf("CUVA", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    output.IndexOf("HDR Vivid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    output.IndexOf("2094-10", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private async Task<bool> DetectHdrVividCoreAsync(string inputPath, CancellationToken cancellationToken)
        {
            inputPath = StrmUrlHelper.Normalize(inputPath);

            // Optional distributed detection: the worker only answers whether the first video
            // frame carries HDR Vivid metadata. A null result means it could not handle the
            // request, so the local ffprobe below stays the fallback.
            if (Plugin.DistributedExtractApi != null &&
                DistributedExtractApi.IsHdrVividDistributionEnabled)
            {
                var distributed = await Plugin.DistributedExtractApi
                    .TryDetectHdrVividAsync(inputPath, cancellationToken).ConfigureAwait(false);

                if (distributed.HasValue) return distributed.Value;
            }

            var ffmpegManager = Plugin.Instance?.FfmpegManager;

            if (ffmpegManager?.FfmpegConfiguration?.ProbePath is null) return false;

            var output = await FfmpegApi.RunAndCaptureAsync(ffmpegManager,
                    ffmpegManager.FfmpegConfiguration.ProbePath,
                    BuildHdrVividProbeArguments(inputPath), "HdrVividDetect", 60000,
                    cancellationToken)
                .ConfigureAwait(false);

            return IsHdrVividProbeOutput(output);
        }

        public MetadataRefreshOptions GetMediaInfoRefreshOptions()
        {
            var refreshDirectoryService = new DirectoryService(_logger, _fileSystem);
            var refreshOptions = new MetadataRefreshOptions(refreshDirectoryService);
            refreshOptions.EnableRemoteContentProbe = true;
            refreshOptions.MetadataRefreshMode = MetadataRefreshMode.FullRefresh;
            refreshOptions.ReplaceAllMetadata = false;
            refreshOptions.ImageRefreshMode = MetadataRefreshMode.ValidationOnly;
            refreshOptions.ReplaceAllImages = false;
            refreshOptions.EnableThumbnailImageExtraction = false;
            refreshOptions.EnableSubtitleDownloading = false;

            return refreshOptions;
        }

        public static string GetMediaInfoJsonPath(BaseItem item)
        {
            // Channel entries (Discover / Douban Top250) carry no file path. There is no sidecar to
            // locate for them, and Path.Combine would throw ArgumentNullException(path1) on the
            // empty folder, which surfaced as "Plugin event handler failed" on every channel refresh.
            var containingFolderPath = item?.ContainingFolderPath;
            if (string.IsNullOrWhiteSpace(containingFolderPath)) return null;

            var extractOptions = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var jsonRootFolder = extractOptions.MediaInfoJsonRootFolder;
            var sidecarFileName = item.FileNameWithoutExtension + MediaInfoFileExtension;

            if (string.IsNullOrEmpty(jsonRootFolder))
            {
                return Path.Combine(containingFolderPath, sidecarFileName);
            }

            var relativeFolder = Path.IsPathRooted(containingFolderPath)
                ? Path.GetRelativePath(Path.GetPathRoot(containingFolderPath)!, containingFolderPath)
                : containingFolderPath;

            return Path.Combine(jsonRootFolder, relativeFolder, sidecarFileName);
        }

        /// <summary>Resolves the sidecar path of the item; false when the item has none.</summary>
        private bool TryResolveSidecarPath(BaseItem entry, out string jsonPath)
        {
            jsonPath = GetMediaInfoJsonPath(entry);

            return !string.IsNullOrEmpty(jsonPath);
        }

        /// <summary>
        /// False when an existing sidecar must be preserved: the caller asked for overwrite to be
        /// honoured and the file is already there.
        /// </summary>
        private static bool ShouldWriteSidecarFile(IDirectoryService directoryService, string jsonPath,
            bool overwrite)
        {
            if (overwrite) return true;

            var existingFile = directoryService.GetFile(jsonPath);

            return existingFile?.Exists != true;
        }

        /// <summary>Creates the folder the sidecar json is about to be written into.</summary>
        private static void EnsureSidecarDirectoryExists(string jsonPath)
        {
            var sidecarDirectory = Path.GetDirectoryName(jsonPath);

            if (!string.IsNullOrEmpty(sidecarDirectory))
            {
                Directory.CreateDirectory(sidecarDirectory);
            }
        }

        private void IgnoreMediaInfoJsonFile(string mediaInfoJsonPath)
        {
            if (_alwaysIgnoreFiles is null || string.IsNullOrEmpty(mediaInfoJsonPath)) return;

            try
            {
                _alwaysIgnoreFiles[Path.GetFileName(mediaInfoJsonPath)] = true;
            }
            catch (Exception e)
            {
                LogDebugException(e);
            }
        }

        private static bool IsLocalExternalSubtitle(MediaStream stream)
        {
            if (!stream.IsExternal) return false;
            if (stream.Type != MediaStreamType.Subtitle) return false;
            return stream.Protocol == MediaProtocol.File;
        }

        private void FlattenExternalSubtitlePaths(MediaSourceInfo mediaSource)
        {
            foreach (var stream in mediaSource.MediaStreams)
            {
                if (!IsLocalExternalSubtitle(stream)) continue;

                stream.Path = _fileSystem.GetFileInfo(stream.Path).Name;
            }
        }

        private async Task<string> ReadPrimaryImageBase64Async(BaseItem owner)
        {
            var primaryImage = owner.GetImageInfo(ImageType.Primary, 0);

            if (primaryImage is null || !_fileSystem.FileExists(primaryImage.Path)) return null;

            var imageBytes = await _fileSystem.ReadAllBytesAsync(primaryImage.Path, CancellationToken.None)
                .ConfigureAwait(false);

            return Convert.ToBase64String(imageBytes);
        }

        private async Task<MediaSourceWithChapters> CreateSerializedMediaSourceAsync(BaseItem owner,
            MediaSourceInfo mediaSource, List<ChapterInfo> chapterList)
        {
            var record = new MediaSourceWithChapters
            {
                MediaSourceInfo = mediaSource,
                Chapters = chapterList
            };

            mediaSource.Id = null;
            mediaSource.ItemId = null;
            mediaSource.Path = null;

            FlattenExternalSubtitlePaths(mediaSource);

            foreach (var chapter in chapterList)
            {
                chapter.ImageTag = null;
            }

            if (owner is Episode)
            {
                var failure = _itemRepository.GetIntroDetectionFailureResult(owner.InternalId);
                record.ZeroFingerprintConfidence = !string.IsNullOrEmpty(failure);
            }

            if (owner is Audio audio)
            {
                record.Album = audio.Album;
                record.AlbumArtists = audio.AlbumArtists;
                record.Artists = audio.Artists;
                record.EmbeddedImage = await ReadPrimaryImageBase64Async(owner).ConfigureAwait(false);
            }

            return record;
        }

        private async Task<bool> SerializeItemMediaInfo(BaseItem entry, IDirectoryService directoryService, bool overwrite,
            string origin)
        {
            string jsonPath;

            if (!TryResolveSidecarPath(entry, out jsonPath)) return false;

            if (!ShouldWriteSidecarFile(directoryService, jsonPath, overwrite)) return false;

            try
            {
                var libraryOptions = _libraryManager.GetLibraryOptions(entry);
                var sources = entry.GetMediaSources(false, false, libraryOptions);
                var chapters = _itemRepository.GetChapters(entry);

                var payload = new List<MediaSourceWithChapters>();
                foreach (var mediaSource in sources)
                {
                    payload.Add(await CreateSerializedMediaSourceAsync(entry, mediaSource, chapters)
                        .ConfigureAwait(false));
                }

                EnsureSidecarDirectoryExists(jsonPath);

                IgnoreMediaInfoJsonFile(jsonPath);

                _jsonSerializer.SerializeToFile(payload, jsonPath);

                LogSerializationSuccess(origin, jsonPath);

                return true;
            }
            catch (Exception e)
            {
                LogSerializationFailure(e, origin, jsonPath);
            }

            return false;
        }

        public async Task<bool> SerializeMediaInfo(long itemId, IDirectoryService directoryService, bool overwrite,
            string source)
        {
            BaseItem entry = _libraryManager.GetItemById(itemId);

            // The item can be gone between the caller's check and this lookup.
            if (entry is null) return false;

            if (!MeetsSerializationPreconditions(entry, source)) return false;

            var effectiveDirectoryService = directoryService ?? new DirectoryService(_logger, _fileSystem);

            return await SerializeItemMediaInfo(entry, effectiveDirectoryService, overwrite, source)
                .ConfigureAwait(false);
        }

        private bool MeetsSerializationPreconditions(BaseItem target, string source)
        {
            if (MediaInfoBlacklist.FromOptions().IsExcluded(target))
            {
                _logger.Info("MediaInfoBlacklist - Serialization Skipped (" + source + "): " + target?.Name);
                return false;
            }

            bool hasMediaInfo = Plugin.LibraryApi.HasMediaInfo(target);
            if (!hasMediaInfo)
            {
                _logger?.Info("MediaInfoPersist - Serialization Skipped - No MediaInfo (" + source + ")");
                return false;
            }

            bool inScope = Plugin.LibraryApi.IsLibraryInScope(target);
            if (!inScope)
            {
                _logger?.Info("MediaInfoPersist - Serialization Skipped - Out of scope (" + source + "): " +
                              target?.Path);
                return false;
            }

            return true;
        }

        private async Task<List<MediaSourceWithChapters>> LoadMediaSourcePayloadAsync(string mediaInfoJsonPath)
        {
            var readTask = _jsonSerializer
                .DeserializeFromFileAsync<List<MediaSourceWithChapters>>(mediaInfoJsonPath);

            return await readTask.ConfigureAwait(false);
        }

        private void RestoreExternalSubtitlePaths(MediaSourceInfo mediaSource, BaseItem target)
        {
            foreach (var stream in mediaSource.MediaStreams)
            {
                if (!IsLocalExternalSubtitle(stream)) continue;

                var fileName = _fileSystem.GetFileInfo(stream.Path).Name;
                stream.Path = Path.Combine(target.ContainingFolderPath, fileName);
            }
        }

        private async Task RestoreAudioMetadataAsync(Audio audio, MediaSourceWithChapters payload,
            IDirectoryService directoryService)
        {
            if (!string.IsNullOrWhiteSpace(payload.Album))
            {
                audio.Album = payload.Album;
            }

            if (payload.AlbumArtists?.Length > 0)
            {
                audio.AlbumArtists = payload.AlbumArtists;
            }

            if (payload.Artists?.Length > 0)
            {
                audio.Artists = payload.Artists;
            }

            if (string.IsNullOrEmpty(payload.EmbeddedImage)) return;

            var imageBytes = Convert.FromBase64String(payload.EmbeddedImage);
            var tempDirectory = Plugin.Instance.ApplicationPaths.TempDirectory;
            var tempPath = Path.Combine(tempDirectory, Guid.NewGuid() + ".jpg");

            var writeTask = _fileSystem.WriteAllBytesAsync(tempPath, imageBytes, CancellationToken.None);
            await writeTask.ConfigureAwait(false);

            var libraryOptions = _libraryManager.GetLibraryOptions(audio);
            var noParentIds = Array.Empty<long>();
            var saveTask = _providerManager.SaveImage(audio, libraryOptions, tempPath, ImageType.Primary,
                null, noParentIds, directoryService, false, CancellationToken.None);
            await saveTask.ConfigureAwait(false);

            try
            {
                _fileSystem.DeleteFile(tempPath);
            }
            catch (Exception e)
            {
                _logger?.Debug("MediaInfoPersist - Failed to delete temporary file: " +
                               tempPath + Environment.NewLine + e);
            }
        }

        private static MediaStream SelectLargestVideoStream(List<MediaStream> streams)
        {
            MediaStream largest = null;
            long? largestArea = null;

            foreach (var stream in streams)
            {
                if (stream.Type != MediaStreamType.Video) continue;
                if (!stream.Width.HasValue || !stream.Height.HasValue) continue;

                var area = (long)stream.Width.Value * stream.Height.Value;

                if (largestArea.HasValue && area <= largestArea.Value) continue;

                largestArea = area;
                largest = stream;
            }

            return largest;
        }

        private void ApplyMediaSourceProperties(BaseItem target, MediaSourceInfo mediaSource)
        {
            target.Size = mediaSource.Size.GetValueOrDefault();
            target.RunTimeTicks = mediaSource.RunTimeTicks;
            target.Container = mediaSource.Container;
            target.TotalBitrate = mediaSource.Bitrate.GetValueOrDefault();

            var videoStream = SelectLargestVideoStream(mediaSource.MediaStreams);

            if (videoStream is null) return;

            target.Width = videoStream.Width.GetValueOrDefault();
            target.Height = videoStream.Height.GetValueOrDefault();
        }

        private void RecordIntroDetectionFailure(BaseItem item, DateTimeOffset dateModified)
        {
            _itemRepository.LogIntroDetectionFailureFailure(item.InternalId, dateModified.ToUnixTimeSeconds());
        }

        private void UpdateSingleItem(BaseItem item, ItemUpdateType updateType)
        {
            var updatedItems = new List<BaseItem> { item };
            _libraryManager.UpdateItems(updatedItems, null, updateType, false, false, null, CancellationToken.None);
        }

        public async Task<bool> DeserializeMediaInfo(BaseItem item, IDirectoryService directoryService, string source,
            bool ignoreFileChange)
        {
            var target = _libraryManager.GetItemById(item.InternalId);

            if (MediaInfoBlacklist.FromOptions().IsExcluded(target))
            {
                _logger.Info("MediaInfoBlacklist - Deserialization Skipped (" + source + "): " + target?.Name);
                return false;
            }

            // A music item always has an audio stream, so HasMediaInfo cannot stand in for
            // "already restored": the sidecar is the real present/missing signal. Without this
            // exception the music extraction would be skipped before it ever writes a sidecar.
            var extractOptions = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var musicSidecarMode = target is Audio && extractOptions.EnableMusicMediaInfo &&
                                   extractOptions.PersistMediaInfoMode !=
                                   StrmAssistant.Options.MediaInfoExtractOptions.PersistMediaInfoOption.None
                                       .ToString();

            if (!musicSidecarMode)
            {
                var alreadyRestored = Plugin.LibraryApi.HasMediaInfo(target);
                if (alreadyRestored) return true;
            }

            var jsonPath = GetMediaInfoJsonPath(item);
            if (string.IsNullOrEmpty(jsonPath)) return false;

            if (directoryService.GetFile(jsonPath)?.Exists != true) return false;

            try
            {
                var payloads = await LoadMediaSourcePayloadAsync(jsonPath).ConfigureAwait(false);

                // An empty or malformed sidecar has no media source to restore from.
                if (payloads is null || payloads.Count == 0) return false;

                var stored = payloads[0];
                var mediaSource = stored?.MediaSourceInfo;
                var hasRunTime = mediaSource?.RunTimeTicks.HasValue is true;
                var restoreAllowed = false;

                if (hasRunTime)
                {
                    restoreAllowed = ignoreFileChange ||
                                     !Plugin.LibraryApi.HasFileChanged(item, directoryService);
                }

                if (!restoreAllowed)
                {
                    LogDeserializationSkipped(source, jsonPath);
                    return false;
                }

                RemoveBlacklistedSubtitleStreams(mediaSource, "Deserialize");
                RestoreExternalSubtitlePaths(mediaSource, target);

                _itemRepository.SaveMediaStreams(item.InternalId, mediaSource.MediaStreams, CancellationToken.None);

                if (target is Audio audio)
                {
                    await RestoreAudioMetadataAsync(audio, stored, directoryService).ConfigureAwait(false);
                }

                ApplyMediaSourceProperties(target, mediaSource);

                UpdateSingleItem(target, ItemUpdateType.MetadataImport);

                if (target is Video video)
                {
                    var storedChapters = stored.Chapters;
                    await DeserializeChapterInfo(video, storedChapters, directoryService, source)
                        .ConfigureAwait(false);

                    var isEpisode = video is Episode;
                    if (isEpisode && stored.ZeroFingerprintConfidence is true)
                    {
                        RecordIntroDetectionFailure(video, item.DateModified);
                    }
                }

                LogDeserializationSuccess(source, jsonPath);

                return true;
            }
            catch (Exception e)
            {
                LogDeserializationFailure(e, source, jsonPath);
            }

            return false;
        }

        public void DeleteMediaInfoJson(BaseItem item, IDirectoryService directoryService, string source)
        {
            DeleteMediaInfoJsonCore(item, directoryService, source);
        }

        private void DeleteMediaInfoJsonCore(BaseItem item, IDirectoryService directoryService, string source)
        {
            var jsonPath = GetMediaInfoJsonPath(item);
            if (string.IsNullOrEmpty(jsonPath)) return;

            var jsonFile = directoryService.GetFile(jsonPath);
            if (jsonFile?.Exists != true) return;

            try
            {
                _logger?.Info($"MediaInfoPersist - Attempting to delete ({source}): {jsonPath}");
                IgnoreMediaInfoJsonFile(jsonPath);
                _fileSystem.DeleteFile(jsonPath);

                DeleteEmptyJsonRootFolders(jsonPath, source);
            }
            catch (Exception e)
            {
                _logger?.Error("MediaInfoPersist - Cleanup failed: " + e.Message +
                               Environment.NewLine + e.StackTrace);
            }
        }

        private void DeleteEmptyJsonRootFolders(string jsonPath, string source)
        {
            var extractOptions = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var jsonRoot = extractOptions.MediaInfoJsonRootFolder;
            if (string.IsNullOrWhiteSpace(jsonRoot)) return;

            var rootPath = _fileSystem.GetFullPath(jsonRoot);
            var normalizedRoot = rootPath.TrimEnd(Path.DirectorySeparatorChar);

            var jsonDirectory = _fileSystem.GetDirectoryName(jsonPath) ?? string.Empty;
            var directory = _fileSystem.GetFullPath(jsonDirectory);

            while (true)
            {
                if (string.IsNullOrEmpty(directory)) break;
                if (string.Equals(directory, normalizedRoot, StringComparison.OrdinalIgnoreCase)) break;
                if (!CommonUtility.IsDirectoryEmpty(directory)) break;

                var nextDirectory = Path.GetDirectoryName(directory);

                _logger?.Info(
                    $"MediaInfoPersist - Attempting to delete empty folder ({source}): {directory}");
                _fileSystem.DeleteDirectory(directory, false);
                directory = nextDirectory;
            }
        }

        public async Task<bool> DeserializeIntroMarker(Episode item, IDirectoryService directoryService, string source)
        {
            var jsonPath = GetMediaInfoJsonPath(item);
            if (string.IsNullOrEmpty(jsonPath)) return false;

            var jsonFile = directoryService.GetFile(jsonPath);
            if (jsonFile?.Exists != true) return false;

            try
            {
                var payloads = await LoadMediaSourcePayloadAsync(jsonPath).ConfigureAwait(false);

                // An empty or malformed sidecar has no intro marker to restore.
                if (payloads is null || payloads.Count == 0) return false;

                var stored = payloads[0];

                if (stored.ZeroFingerprintConfidence is true)
                {
                    RecordIntroDetectionFailure(item, item.DateModified);
                    LogZeroFingerprintConfidence(source, jsonPath);

                    return true;
                }

                return TryMergeIntroMarkers(item, stored.Chapters, source, jsonPath);
            }
            catch (Exception e)
            {
                LogIntroMarkerFailure(e, source, jsonPath);
            }

            return false;
        }

        private bool TryMergeIntroMarkers(Episode item, List<ChapterInfo> storedChapters, string source,
            string jsonPath)
        {
            var introStart = FindMarker(storedChapters, MarkerType.IntroStart);
            var introEnd = FindMarker(storedChapters, MarkerType.IntroEnd);

            if (!IsUsableMarkerPair(introStart, introEnd)) return false;

            MergeIntroMarkersIntoChapterList(item, introStart, introEnd);

            LogIntroMarkerSuccess(source, jsonPath);

            return true;
        }

        /// <summary>
        /// Both markers must exist and run forward in time; an inverted or truncated pair is
        /// treated as "no intro stored" rather than written to the chapter list.
        /// </summary>
        private static bool IsUsableMarkerPair(ChapterInfo introStart, ChapterInfo introEnd)
        {
            if (introStart is null) return false;
            if (introEnd is null) return false;

            var startTicks = introStart.StartPositionTicks;

            return introEnd.StartPositionTicks > startTicks;
        }

        /// <summary>
        /// Replaces the intro markers of the item's chapter list with the stored pair, keeping
        /// every non-intro chapter and the playback order intact.
        /// </summary>
        private void MergeIntroMarkersIntoChapterList(Episode item, ChapterInfo introStart, ChapterInfo introEnd)
        {
            var mergedChapters = _itemRepository.GetChapters(item);

            mergedChapters.RemoveAll(chapter => ChapterApi.IntroMarkerTypes.Contains(chapter.MarkerType));

            mergedChapters.Add(introStart);
            mergedChapters.Add(introEnd);

            ChapterApi.SortByPosition(mergedChapters);

            _itemRepository.SaveChapters(item.InternalId, mergedChapters);
        }

        private static ChapterInfo FindMarker(IEnumerable<ChapterInfo> chapters, MarkerType markerType)
        {
            return chapters.FirstOrDefault(chapter => chapter.MarkerType == markerType);
        }

        public async Task<bool> DeserializeChapterInfo(Video item, List<ChapterInfo> chapters,
            IDirectoryService directoryService, string source)
        {
            var restored = await TryRestoreThumbnailsAsync(item, chapters, directoryService, source)
                .ConfigureAwait(false);

            _itemRepository.SaveChapters(item.InternalId, true, chapters);

            return restored;
        }

        private async Task<bool> TryRestoreThumbnailsAsync(Video video, List<ChapterInfo> chapterList,
            IDirectoryService ds, string origin)
        {
            // No file path means no local thumbnail set to restore (channel entries). The chapters
            // themselves are still saved by the caller, so only the thumbnail step is skipped.
            var canRestoreThumbnails = Plugin.Instance.IsModSupported || !video.IsShortcut;

            if (!canRestoreThumbnails || string.IsNullOrWhiteSpace(video.Path)) return false;

            var thumbnailSets = Video.GetLocalThumbnailSetInfos(video.Path, video.Id, false, ds);

            if (thumbnailSets.Length == 0) return false;

            var libraryOptions = _libraryManager.GetLibraryOptions(video);
            var probeOptions = new LibraryOptions
            {
                ThumbnailImagesIntervalSeconds = 10,
                CacheImages = libraryOptions.CacheImages
            };

            var restored = await Plugin.VideoThumbnailApi.RefreshThumbnailImages(video,
                probeOptions, ds, chapterList, false, false,
                CancellationToken.None).ConfigureAwait(false);

            if (restored)
            {
                LogThumbnailRestoreSuccess(origin, thumbnailSets[0].Path);
            }

            return restored;
        }

        public void QueueRefreshAlternateVersions(BaseItem item, MetadataRefreshOptions options, bool force)
        {
            Video video = item as Video;
            if (video is null) return;

            var alternateIds = video.GetAlternateVersionIds();

            if (!alternateIds.Any()) return;

            IEnumerable<long> itemsToRefresh;
            if (force)
            {
                itemsToRefresh = alternateIds;
            }
            else
            {
                itemsToRefresh = FindAlternateVersionItemIds(alternateIds);
            }

            foreach (var alternateId in itemsToRefresh)
            {
                _providerManager.QueueRefresh(alternateId, options, RefreshPriority.Normal);
            }
        }

        private IEnumerable<long> FindAlternateVersionItemIds(IEnumerable<long> alternateIds)
        {
            var query = new InternalItemsQuery
            {
                ItemIds = alternateIds.ToArray()
            };
            query.HasPath = true;
            query.HasAudioStream = false;
            var videoMediaTypes = new[] { MediaType.Video };
            query.MediaTypes = videoMediaTypes;

            return _libraryManager.GetItemList(query).Select(candidate => candidate.InternalId);
        }

        public BaseItem GetItemByMediaSourceId(BaseItem item, string mediaSourceId)
        {
            var hasMediaSourceId = !string.IsNullOrEmpty(mediaSourceId);
            if (!hasMediaSourceId) return null;

            if (item.GetDefaultMediaSourceId() == mediaSourceId) return item;

            var match = item.GetMediaSources(true, false, null)
                .FirstOrDefault(source => source.Id == mediaSourceId);

            return match is null ? null : _libraryManager.GetItemById(match.ItemId);
        }
    }
}
