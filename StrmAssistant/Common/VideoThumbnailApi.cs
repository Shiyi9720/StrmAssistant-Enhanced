using MediaBrowser.Controller;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using StrmAssistant.Properties;
using StrmAssistant.Web.Api;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.Common
{
    public class VideoThumbnailApi
    {
        private readonly ILogger _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IFfmpegManager _ffmpegManager;
        private readonly IFileSystem _fileSystem;
        private readonly IImageProcessor _imageProcessor;
        private readonly IItemRepository _itemRepository;

        private readonly object _thumbnailGenerator;
        private readonly MethodInfo _refreshThumbnailImages;
        private readonly int _refreshThumbnailParameterCount;

        public VideoThumbnailApi(ILibraryManager libraryManager, IFileSystem fileSystem,
            IImageExtractionManager imageExtractionManager, IItemRepository itemRepository,
            IMediaMountManager mediaMountManager, IServerApplicationPaths applicationPaths,
            ILibraryMonitor libraryMonitor, IFfmpegManager ffmpegManager, IImageProcessor imageProcessor,
            IServerApplicationHost serverApplicationHost)
        {
            _logger = Plugin.Instance.Logger;
            _libraryManager = libraryManager;
            _ffmpegManager = ffmpegManager;
            _fileSystem = fileSystem;
            _imageProcessor = imageProcessor;
            _itemRepository = itemRepository;

            try
            {
                var embyProviders = Assembly.Load("Emby.Providers");
                var thumbnailGenerator = embyProviders.GetType("Emby.Providers.MediaInfo.ThumbnailGenerator");
                var thumbnailGeneratorConstructor = thumbnailGenerator.GetConstructor(
                    BindingFlags.Public | BindingFlags.Instance, null,
                    new[]
                    {
                        typeof(IFileSystem), typeof(ILogger), typeof(IImageExtractionManager),
                        typeof(IItemRepository), typeof(IMediaMountManager), typeof(IServerApplicationPaths),
                        typeof(ILibraryMonitor), typeof(IFfmpegManager)
                    }, null);
                _thumbnailGenerator = thumbnailGeneratorConstructor?.Invoke(new object[]
                {
                    fileSystem, _logger,
                    ImageExtractionTimeout.Wrap(imageExtractionManager, ffmpegManager, serverApplicationHost),
                    itemRepository, mediaMountManager, applicationPaths, libraryMonitor,
                    FfmpegApi.WrapFfmpegManager(ffmpegManager)
                });
                _refreshThumbnailImages = thumbnailGenerator.GetMethod("RefreshThumbnailImages",
                    BindingFlags.Public | BindingFlags.Instance);
                _refreshThumbnailParameterCount = _refreshThumbnailImages?.GetParameters().Length ?? 0;
            }
            catch (Exception e)
            {
                // Reflective init of Emby internals; a failure here degrades thumbnail generation.
                _logger?.Warn("VideoThumbnailApi - Init failed: " + e.Message + Environment.NewLine +
                              e.StackTrace);
            }

            if (_thumbnailGenerator is null || _refreshThumbnailImages is null)
            {
                _logger?.Warn($"{nameof(VideoThumbnailApi)} Init Failed");
            }
            else if (!ThumbnailRefreshSignature.IsSupported(_refreshThumbnailParameterCount))
            {
                _logger?.Warn("VideoThumbnailApi - Unsupported RefreshThumbnailImages signature: " +
                              _refreshThumbnailParameterCount + " parameter(s), thumbnail extraction disabled");
            }
            else
            {
                _logger?.Info("VideoThumbnailApi - RefreshThumbnailImages signature: " +
                              _refreshThumbnailParameterCount + " parameter(s)");
            }
        }

        public async Task<bool> RefreshThumbnailImages(Video item, LibraryOptions libraryOptions,
            IDirectoryService directoryService, List<ChapterInfo> chapters, bool extractImages, bool saveChapters,
            CancellationToken cancellationToken, DistributionStats distributionStats = null)
        {
            if (extractImages && VideoThumbnailBlacklist.FromOptions().IsExcluded(item))
            {
                _logger.Info("VideoThumbnailBlacklist - Skipped extraction: " + item.Name + " - " + item.Path);
                return false;
            }

            // The 8 parameter version has no mediaSource parameter at all.
            var mediaSource = ThumbnailRefreshSignature.ResolveMediaSource(_refreshThumbnailParameterCount,
                () => item.GetMediaSources(false, false, libraryOptions).FirstOrDefault());

            if (mediaSource != null)
            {
                mediaSource.Path = StrmUrlHelper.Normalize(mediaSource.Path);
            }

            // Distributed extraction only replaces the chapter image path. Libraries that use
            // BIF thumbnail sets, or items that already carry a local thumbnail set, keep using
            // Emby's generator. Any distributed failure silently falls through to it as well.
            if (extractImages && saveChapters && libraryOptions != null &&
                libraryOptions.EnableChapterImageExtraction &&
                libraryOptions.ThumbnailImagesIntervalSeconds == -1 &&
                Video.GetLocalThumbnailSetInfos(item.Path, item.Id, false, directoryService).Length == 0 &&
                Plugin.DistributedExtractApi != null &&
                DistributedExtractApi.IsThumbnailOptionEnabled)
            {
                var distributedMediaPath = mediaSource?.Path;

                if (string.IsNullOrEmpty(distributedMediaPath))
                {
                    distributedMediaPath = item.Path;

                    if (item.IsShortcut)
                    {
                        try
                        {
                            distributedMediaPath = await Plugin.LibraryApi
                                .GetStrmMountPath(distributedMediaPath, cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception e)
                        {
                            _logger?.Debug(
                                "VideoThumbnailDistributed - Failed to resolve shortcut: " + item.Path + " - " +
                                e.Message);
                            distributedMediaPath = null;
                        }
                    }
                }

                distributedMediaPath = StrmUrlHelper.Normalize(distributedMediaPath);

                if (!string.IsNullOrEmpty(distributedMediaPath) &&
                    await Plugin.DistributedExtractApi
                        .TryExtractChapterImagesAsync(item, distributedMediaPath, chapters, cancellationToken,
                            distributionStats)
                        .ConfigureAwait(false))
                {
                    await PostProcessChapterImages(item, mediaSource, chapters, cancellationToken)
                        .ConfigureAwait(false);

                    return true;
                }
            }

            if (_thumbnailGenerator is null || _refreshThumbnailImages is null)
            {
                if (LogLimiter.ShouldLog("VideoThumbnailApi unavailable", TimeSpan.FromMinutes(5)))
                {
                    _logger?.Warn("VideoThumbnailApi - Thumbnail generator is unavailable; skipped: " +
                                  item.Path);
                }

                return false;
            }

            var parameters = ThumbnailRefreshSignature.BuildCall(_refreshThumbnailParameterCount, item,
                mediaSource, null, libraryOptions, directoryService, chapters, extractImages,
                saveChapters, cancellationToken);

            if (parameters is null)
            {
                if (LogLimiter.ShouldLog("VideoThumbnailApi unsupported signature", TimeSpan.FromMinutes(5)))
                {
                    _logger?.Warn("VideoThumbnailApi - Unsupported RefreshThumbnailImages signature: " +
                                  _refreshThumbnailParameterCount + " parameter(s); skipped: " + item.Path);
                }

                return false;
            }

            var task = _refreshThumbnailImages.Invoke(_thumbnailGenerator, parameters) as Task;

            if (task is null)
            {
                _logger?.Debug("VideoThumbnailApi - RefreshThumbnailImages returned no task");
                return false;
            }

            var resultObject = await ReflectionTaskHelper.AwaitAsObject(task).ConfigureAwait(false);
            var result = resultObject is bool extracted && extracted;

            if (result)
            {
                await PostProcessChapterImages(item, mediaSource, chapters, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        private async Task PostProcessChapterImages(Video item, MediaSourceInfo mediaSource,
            List<ChapterInfo> chapters, CancellationToken cancellationToken)
        {
            var options = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;
            var quality = options.ScreenshotQuality;
            var maxWidth = options.ScreenshotMaxWidth;
            var maxHeight = options.ScreenshotMaxHeight;
            var cropUltraWide = options.CropUltraWideScreenshots;
            var cropPortrait = options.CropPortraitScreenshots;
            var cropBlackBars = options.CropBlackBars;

            await ReExtractDolbyVisionProfile5Async(item, mediaSource, chapters, cancellationToken)
                .ConfigureAwait(false);

            if (quality <= 0 && maxWidth <= 0 && maxHeight <= 0 && !cropUltraWide && !cropPortrait &&
                !cropBlackBars) return;

            if (_imageProcessor is null)
            {
                _logger?.Warn("ScreenshotPostProcess - Image processor is unavailable");
                return;
            }

            var chapterImages = item.GetImages(ImageType.Chapter).ToList();

            if (!chapterImages.Any()) return;

            _logger?.Info($"ScreenshotPostProcess - Processing {chapterImages.Count} image(s): {item.Name} - {item.Path}");

            var index = 0;

            foreach (var image in chapterImages)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var imagePath = image.Path;

                if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath))
                {
                    index++;
                    continue;
                }

                // ORDER: black bars are removed first, the aspect correction second.
                //
                // The two steps answer different questions. The bar crop removes letterbox and
                // pillarbox bars, i.e. rows and columns that carry no picture at all, so the
                // remaining rectangle is the real picture area. The 16:9 / 2:3 correction then
                // trims that picture area to the aspect ratio the web UI expects.
                //
                // Running them the other way round would be wrong: the aspect correction centres
                // its crop on the full frame, so it would measure an aspect ratio that still
                // includes the bars and could cut into the picture when the bars are removed
                // afterwards. With the bars gone first, the aspect correction sees the true
                // picture and trims only its sides (or top and bottom).
                if (cropBlackBars)
                {
                    await CropBlackBarsAsync(item, imagePath, image, cancellationToken).ConfigureAwait(false);
                }

                if (cropUltraWide || cropPortrait)
                {
                    CropImage(imagePath, image, cropUltraWide, cropPortrait);
                }

                if (quality <= 0 && maxWidth <= 0 && maxHeight <= 0)
                {
                    index++;
                    continue;
                }

                var tempPath = imagePath + ".tmp";

                try
                {
                    using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var processingOptions = new ImageProcessingOptions
                        {
                            ItemId = item.InternalId,
                            Item = item,
                            Image = image,
                            ImageIndex = index,
                            Quality = quality,
                            MaxWidth = maxWidth,
                            MaxHeight = maxHeight,
                            SupportedOutputFormats = new[] { ImageFormat.Jpg }
                        };

                        await _imageProcessor.ProcessImage(processingOptions, output, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    File.Copy(tempPath, imagePath, true);
                    image.Reset(_fileSystem.GetFileSystemInfo(imagePath));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    _logger?.ErrorException($"ScreenshotPostProcess - Failed: {imagePath}", e);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                    catch (Exception e)
                    {

                        _logger?.Debug("VideoThumbnailApi - Failed to delete temporary file" +

                                       Environment.NewLine + e);

                    }
                }

                index++;
            }
        }

        /// <summary>
        /// Emby extracts Dolby Vision Profile 5 chapter images with its own ffmpeg, which ignores
        /// the DOVI reshaping and produces a green cast. When a custom ffmpeg with Vulkan and
        /// libplacebo is configured, replace those images with frames extracted by that build.
        /// </summary>
        private async Task ReExtractDolbyVisionProfile5Async(Video item, MediaSourceInfo mediaSource,
            List<ChapterInfo> chapters, CancellationToken cancellationToken)
        {
            if (chapters is null || chapters.Count == 0) return;

            var videoStream = mediaSource?.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video) ??
                              item.GetMediaStreams().FirstOrDefault(s => s.Type == MediaStreamType.Video);

            if (!DvP5Screenshot.IsDolbyVisionProfile5(videoStream)) return;

            var distributedEnabled = Plugin.DistributedExtractApi != null &&
                                     DistributedExtractApi.IsDvP5DistributionEnabled;

            // Without distributed extraction the custom ffmpeg is required on this node, exactly
            // as before. With it enabled the worker may own the capability, so the local self
            // check is deferred until a remote attempt has failed.
            if (!distributedEnabled && !DvP5Screenshot.IsAvailable(_ffmpegManager)) return;

            var inputPath = StrmUrlHelper.Normalize(mediaSource?.Path);

            if (string.IsNullOrEmpty(inputPath) ||
                !File.Exists(inputPath) && !CustomFfprobeApi.IsHttpUrl(inputPath))
            {
                inputPath = item.Path;

                if (item.IsShortcut)
                {
                    try
                    {
                        var mountedPath = await Plugin.LibraryApi.GetStrmMountPath(inputPath, cancellationToken)
                            .ConfigureAwait(false);

                        if (!string.IsNullOrEmpty(mountedPath)) inputPath = mountedPath;
                    }
                    catch (Exception e)
                    {
                        _logger?.Debug("DvP5Screenshot - Failed to resolve shortcut: " + item.Path + " - " +
                                       e.Message);
                    }
                }
            }

            inputPath = StrmUrlHelper.Normalize(inputPath);

            if (string.IsNullOrEmpty(inputPath) ||
                !File.Exists(inputPath) && !CustomFfprobeApi.IsHttpUrl(inputPath))
            {
                _logger?.Warn("DvP5Screenshot - Media file not found: " + item.Path);
                return;
            }

            var targets = new List<(ChapterInfo Chapter, string ImagePath, TimeSpan Offset)>();

            foreach (var chapter in chapters)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var imagePath = chapter.ImagePath;

                if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath)) continue;

                // Emby extracts the first chapter at 15 seconds to avoid black frames.
                var offset = chapter.StartPositionTicks <= 0
                    ? TimeSpan.FromSeconds(15)
                    : TimeSpan.FromTicks(chapter.StartPositionTicks);

                targets.Add((chapter, imagePath, offset));
            }

            if (targets.Count == 0) return;

            if (distributedEnabled)
            {
                var points = targets.Select(t => new DistributedDvP5Point
                {
                    StartPositionTicks = t.Chapter.StartPositionTicks,
                    OffsetSeconds = t.Offset.TotalSeconds
                }).ToList();

                var frames = await Plugin.DistributedExtractApi
                    .TryExtractDvP5ChapterImagesAsync(inputPath, points, cancellationToken)
                    .ConfigureAwait(false);

                var applied = frames is null ? 0 : ApplyDvP5Frames(targets, frames);

                if (applied == targets.Count)
                {
                    _logger?.Info($"DvP5Screenshot - Replaced {targets.Count} chapter image(s) via worker: " +
                                  $"{item.Name} - {item.Path}");
                    SaveChapterImageChanges(item, chapters);
                    return;
                }

                // A partial write still needs its chapter records kept in sync; the local pass
                // below (when available) will overwrite every target again.
                if (applied > 0) SaveChapterImageChanges(item, chapters);
            }

            if (!DvP5Screenshot.IsAvailable(_ffmpegManager)) return;

            var processed = 0;

            foreach (var target in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var tempPath = await DvP5Screenshot
                    .ExtractSingleImageAsync(_ffmpegManager, inputPath, target.Offset, cancellationToken)
                    .ConfigureAwait(false);

                if (tempPath is null) continue;

                try
                {
                    File.Copy(tempPath, target.ImagePath, true);
                    target.Chapter.ImageDateModified = _fileSystem.GetLastWriteTimeUtc(target.ImagePath);
                    processed++;
                }
                catch (Exception e)
                {
                    _logger?.ErrorException("DvP5Screenshot - Failed to replace chapter image: " +
                                            target.ImagePath, e);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                    catch (Exception e)
                    {

                        _logger?.Debug("VideoThumbnailApi - Failed to delete temporary file" +

                                       Environment.NewLine + e);

                    }
                }
            }

            if (processed > 0)
            {
                _logger?.Info($"DvP5Screenshot - Replaced {processed} chapter image(s): {item.Name} - {item.Path}");
                SaveChapterImageChanges(item, chapters);
            }
        }

        private int ApplyDvP5Frames(
            List<(ChapterInfo Chapter, string ImagePath, TimeSpan Offset)> targets,
            Dictionary<long, byte[]> frames)
        {
            var applied = 0;

            foreach (var target in targets)
            {
                if (!frames.TryGetValue(target.Chapter.StartPositionTicks, out var bytes) ||
                    bytes is null || bytes.Length < 4)
                {
                    continue;
                }

                var tempPath = target.ImagePath + ".dvp5.tmp";

                try
                {
                    _fileSystem.WriteAllBytes(tempPath, bytes);
                    _fileSystem.MoveFile(tempPath, target.ImagePath, true);
                    target.Chapter.ImageDateModified = _fileSystem.GetLastWriteTimeUtc(target.ImagePath);
                    applied++;
                }
                catch (Exception e)
                {
                    _logger?.ErrorException("DvP5Screenshot - Failed to write worker image: " +
                                            target.ImagePath, e);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                    catch (Exception e)
                    {

                        _logger?.Debug("VideoThumbnailApi - Failed to delete temporary file" +

                                       Environment.NewLine + e);

                    }
                }
            }

            return applied;
        }

        private void SaveChapterImageChanges(Video item, List<ChapterInfo> chapters)
        {
            try
            {
                _itemRepository?.SaveChapters(item.InternalId, chapters);
            }
            catch (Exception e)
            {
                _logger?.Debug("DvP5Screenshot - Failed to save chapters: " + e.Message);
            }
        }

        /// <summary>
        /// Detects and removes letterbox and pillarbox bars from one chapter image.
        ///
        /// The detection itself is pure (<see cref="BlackBarDetector"/>); this method only obtains
        /// the pixels and applies the resulting crop. It runs BEFORE the 16:9 / 2:3 aspect
        /// correction, so that the aspect correction measures the real picture instead of a frame
        /// that still carries bars.
        ///
        /// The pixels come from a raw luminance frame produced by the encoder (see
        /// <see cref="ReadLuminanceAsync"/>). When no pixel data can be obtained, or when the crop
        /// cannot be applied, the image is left exactly as it was and a Chinese log line records
        /// why; the surrounding task never fails because of this step.
        /// </summary>
        private async Task CropBlackBarsAsync(Video item, string imagePath, ItemImageInfo image,
            CancellationToken cancellationToken)
        {
            if (_imageProcessor is null)
            {
                _logger?.Warn("ScreenshotBlackBar - 图像处理器不可用");
                return;
            }

            var options = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions;

            try
            {
                var pixels = await ReadLuminanceAsync(item, imagePath, image, cancellationToken)
                    .ConfigureAwait(false);

                if (pixels is null)
                {
                    _logger?.Debug("ScreenshotBlackBar - 没有可用的像素数据，已跳过: " + imagePath);
                    return;
                }

                var crop = BlackBarDetector.Detect(pixels, new BlackBarOptions
                {
                    MaxMeanLuminance = options.BlackBarMaxMeanLuminance,
                    MaxVariance = options.BlackBarMaxVariance,
                    MinDarkPixelPercent = options.BlackBarMinDarkPixelPercent,
                    MinContentPercent = options.BlackBarMinContentPercent,
                    DetectPillarbox = options.CropBlackBarsPillarbox
                });

                if (!crop.HasBars)
                {
                    _logger?.Debug("ScreenshotBlackBar - 未检测到黑边: " + imagePath);
                    return;
                }

                var encoderPath = FfmpegApi.GetEncoderPath(_ffmpegManager);

                if (string.IsNullOrEmpty(encoderPath))
                {
                    _logger?.Warn("ScreenshotBlackBar - 没有可用的编码器: " + imagePath);
                    return;
                }

                var tempPath = imagePath + ".blackbar.jpg";

                try
                {
                    var filter = crop.ToCropFilter();
                    var arguments = $"-hide_banner -loglevel error -nostdin -i \"{imagePath}\" " +
                                    $"-vf \"{filter}\" -q:v 2 -y \"{tempPath}\"";

                    var success = await FfmpegApi
                        .RunAsync(_ffmpegManager, encoderPath, arguments, "ScreenshotBlackBar", 60000,
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (!success || !File.Exists(tempPath))
                    {
                        _logger?.Warn("ScreenshotBlackBar - 裁剪失败，原图保持不变: " + imagePath);
                        return;
                    }

                    File.Copy(tempPath, imagePath, true);
                    image.Reset(_fileSystem.GetFileSystemInfo(imagePath));

                    _logger?.Info($"ScreenshotBlackBar - {filter} " +
                                  $"(上 {crop.Top}，下 {crop.Bottom}，左 {crop.Left}，右 {crop.Right}): {imagePath}");
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                    catch (Exception e)
                    {
                        _logger?.Debug("ScreenshotBlackBar - 删除临时文件失败" + Environment.NewLine + e);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                _logger?.ErrorException("ScreenshotBlackBar - 处理失败，原图保持不变: " + imagePath, e);
            }
        }

        /// <summary>
        /// Returns the luminance plane of an image, or null when no decoder could provide one.
        ///
        /// Emby exposes no API that hands out decoded pixels, so the pixels come from the encoder
        /// the server already uses for every other step of this pipeline. The server's own image
        /// processor cannot be asked for a format this plugin can decode in-process: its Skia
        /// encoder only declares Webp/Jpg/Png, so a BMP request is answered with another format,
        /// and a JPEG or PNG would need a full decompressor inside the plugin.
        ///
        /// ffmpeg is therefore asked for a raw single channel frame, which is exactly the luminance
        /// plane the detector works on and needs no decoder at all. The size comes from the image
        /// processor so the raw bytes can be validated against the frame it belongs to; a short or
        /// oversized buffer is refused rather than read as a picture.
        /// </summary>
        private async Task<LuminanceImage> ReadLuminanceAsync(Video item, string imagePath,
            ItemImageInfo image, CancellationToken cancellationToken)
        {
            var encoderPath = FfmpegApi.GetEncoderPath(_ffmpegManager);

            if (string.IsNullOrEmpty(encoderPath))
            {
                _logger?.Warn("ScreenshotBlackBar - 没有可用的编码器，无法读取像素: " + imagePath);
                return null;
            }

            var size = _imageProcessor.GetImageSize(imagePath);
            var width = (int)Math.Round(size.Width);
            var height = (int)Math.Round(size.Height);

            if (width <= 0 || height <= 0)
            {
                _logger?.Warn("ScreenshotBlackBar - 无法取得图片尺寸: " + imagePath);
                return null;
            }

            var expected = (long)width * height;

            // A single raw frame in one temporary file; the arguments carry no user data beyond the
            // image path, which is already logged.
            var rawPath = imagePath + ".blackbar.gray";

            try
            {
                var arguments = $"-hide_banner -loglevel error -nostdin -i \"{imagePath}\" " +
                                $"-frames:v 1 -vf \"format=gray\" -f rawvideo -pix_fmt gray -y \"{rawPath}\"";

                var success = await FfmpegApi
                    .RunAsync(_ffmpegManager, encoderPath, arguments, "ScreenshotBlackBarPixels", 60000,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!success || !File.Exists(rawPath))
                {
                    _logger?.Warn("ScreenshotBlackBar - 读取像素失败: " + imagePath);
                    return null;
                }

                var bytes = File.ReadAllBytes(rawPath);

                if (bytes.Length != expected)
                {
                    _logger?.Warn($"ScreenshotBlackBar - 像素数量不符（期望 {expected}，实际 {bytes.Length}）: " +
                                  imagePath);
                    return null;
                }

                return new LuminanceImage(bytes, width, height, width);
            }
            finally
            {
                try
                {
                    if (File.Exists(rawPath)) File.Delete(rawPath);
                }
                catch (Exception e)
                {
                    _logger?.Debug("ScreenshotBlackBar - 删除临时像素文件失败" + Environment.NewLine + e);
                }
            }
        }

        /// <summary>
        /// Crops ultra wide screenshots to 16:9 and vertical screenshots to 2:3 so that the
        /// chapter images follow the poster frame used by the web UI.
        ///
        /// This runs AFTER <see cref="CropBlackBarsAsync"/>, so the size it reads is the picture
        /// area with the bars already removed.
        /// </summary>
        private void CropImage(string imagePath, ItemImageInfo image, bool cropUltraWide, bool cropPortrait)
        {
            var tempPath = imagePath + ".crop.jpg";

            try
            {
                var size = _imageProcessor.GetImageSize(imagePath);
                var crop = GetCropFilter(size, cropUltraWide, cropPortrait);

                if (crop is null) return;

                var encoderPath = FfmpegApi.GetEncoderPath(_ffmpegManager);

                if (string.IsNullOrEmpty(encoderPath)) return;

                var arguments = $"-hide_banner -loglevel error -nostdin -i \"{imagePath}\" -vf \"{crop}\" -q:v 2 -y \"{tempPath}\"";

                var success = FfmpegApi.RunAsync(_ffmpegManager, encoderPath, arguments, "ScreenshotCrop",
                        60000, CancellationToken.None)
                    .GetAwaiter().GetResult();

                if (!success || !File.Exists(tempPath))
                {
                    _logger?.Warn("ScreenshotCrop - Failed: " + imagePath);
                    return;
                }

                File.Copy(tempPath, imagePath, true);
                image.Reset(_fileSystem.GetFileSystemInfo(imagePath));

                _logger?.Info($"ScreenshotCrop - {crop}: {imagePath}");
            }
            catch (Exception e)
            {
                _logger?.ErrorException("ScreenshotCrop - Failed: " + imagePath, e);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception e)
                {

                    _logger?.Debug("VideoThumbnailApi - Failed to delete temporary file" +

                                   Environment.NewLine + e);

                }
            }
        }

        private static string GetCropFilter(ImageSize size, bool cropUltraWide, bool cropPortrait)
        {
            var width = (int)Math.Round(size.Width);
            var height = (int)Math.Round(size.Height);

            if (width <= 0 || height <= 0) return null;

            var aspectRatio = (double)width / height;

            if (cropUltraWide && aspectRatio > 16.0 / 9 + 0.01)
            {
                var newWidth = Math.Min(width, (int)Math.Round(height * 16.0 / 9)) & ~1;

                if (newWidth < width)
                {
                    return $"crop={newWidth}:{height}:{(width - newWidth) / 2}:0";
                }
            }

            if (cropPortrait && aspectRatio < 2.0 / 3 - 0.01)
            {
                var newHeight = Math.Min(height, (int)Math.Round(width * 3.0 / 2)) & ~1;

                if (newHeight < height)
                {
                    return $"crop={width}:{newHeight}:0:{(height - newHeight) / 2}";
                }
            }

            return null;
        }

        public List<Video> FetchExtractTaskItems()
        {
            var libraryIds = LibraryScopeResolver.ParseScopeIds(Plugin.Instance.GetPluginOptions()
                .MediaInfoExtractOptions.LibraryScope);

            var librariesWithVideoThumbnail = new List<VirtualFolderInfo>();
            var librariesSelected = new List<VirtualFolderInfo>();

            foreach (var folder in _libraryManager.GetVirtualFolders())
            {
                if (!folder.LibraryOptions.EnableChapterImageExtraction) continue;

                librariesWithVideoThumbnail.Add(folder);
                if (libraryIds.Contains(folder.Id)) librariesSelected.Add(folder);
            }

            var scopeNames = new List<string>();

            if (LibraryScopeResolver.IncludesFavorites(libraryIds)) scopeNames.Add(Resources.Favorites);

            foreach (var library in librariesSelected) scopeNames.Add(library.Name);

            var scopeText = librariesWithVideoThumbnail.Count == 0
                ? "NONE"
                : string.Join(", ", scopeNames.DefaultIfEmpty("ALL"));
            _logger?.Info("VideoThumbnailExtract - LibraryScope: " + scopeText);

            var includeExtra = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.IncludeExtra;
            _logger?.Info("Include Extra: " + includeExtra);

            var librariesWithVideoThumbnailPaths = LibraryScopeResolver
                .ToScopePaths(librariesWithVideoThumbnail).ToArray();
            var librariesSelectedPaths = LibraryScopeResolver.ToScopePaths(librariesSelected).ToArray();

            var candidates = new List<BaseItem>();

            if (LibraryScopeResolver.IncludesFavorites(libraryIds) && librariesWithVideoThumbnailPaths.Length > 0)
            {
                var favorites = FetchFavoriteItems(librariesWithVideoThumbnailPaths);
                var expanded = Plugin.LibraryApi.ExpandFavorites(favorites, false, false, false);

                var favoritesWithExtra = new List<BaseItem>(expanded);

                if (includeExtra)
                {
                    foreach (var favorite in expanded)
                    {
                        favoritesWithExtra.AddRange(favorite.GetExtras(LibraryApi.IncludeExtraTypes));
                    }
                }

                foreach (var favorite in favoritesWithExtra)
                {
                    if (Plugin.LibraryApi.HasMediaInfo(favorite) && !favorite.HasImage(ImageType.Chapter))
                    {
                        candidates.Add(favorite);
                    }
                }
            }

            var wantsQuery = !libraryIds.Any()
                ? librariesWithVideoThumbnailPaths.Length > 0
                : LibraryScopeResolver.SelectsLibraries(libraryIds) && librariesSelectedPaths.Length > 0;

            if (wantsQuery)
            {
                var videoThumbnailQuery = new InternalItemsQuery();
                videoThumbnailQuery.MediaTypes = new[] { MediaType.Video };
                videoThumbnailQuery.HasAudioStream = true;
                videoThumbnailQuery.HasChapterImages = false;
                videoThumbnailQuery.PathStartsWithAny =
                    !libraryIds.Any() ? librariesWithVideoThumbnailPaths : librariesSelectedPaths;

                QueryLibraryItems(videoThumbnailQuery, includeExtra, out var items, out var extras);
                foreach (var item in items) candidates.Add(item);
                foreach (var extra in extras) candidates.Add(extra);
            }

            var isModSupported = Plugin.Instance.IsModSupported;
            var blacklist = VideoThumbnailBlacklist.FromOptions();
            var seenIds = new HashSet<long>();
            var videos = new List<Video>();
            var excludedCount = 0;

            foreach (var candidate in candidates)
            {
                // First occurrence wins, matching the previous GroupBy(...).First() semantics.
                if (!seenIds.Add(candidate.InternalId)) continue;
                if (!isModSupported && candidate.IsShortcut) continue;
                if (!(candidate is Video video)) continue;

                if (blacklist.IsExcluded(video))
                {
                    excludedCount++;
                    continue;
                }

                videos.Add(video);
            }

            if (excludedCount > 0)
            {
                _logger.Info($"VideoThumbnailBlacklist - Number of items excluded: {excludedCount}");
            }

            return videos;
        }

        /// <summary>
        /// Collects the favorite items of every user for the given library paths, keeping the
        /// first occurrence of each item id (the order is the one the users were iterated in).
        /// </summary>
        private List<BaseItem> FetchFavoriteItems(string[] scopePaths)
        {
            var favorites = new List<BaseItem>();
            var favoriteIds = new HashSet<long>();

            foreach (var user in LibraryApi.AllUsers.Select(e => e.Key))
            {
                var query = new InternalItemsQuery
                {
                    User = user,
                    IsFavorite = true,
                    PathStartsWithAny = scopePaths
                };

                foreach (var favorite in _libraryManager.GetItemList(query))
                {
                    if (favoriteIds.Add(favorite.InternalId)) favorites.Add(favorite);
                }
            }

            return favorites;
        }

        /// <summary>
        /// Runs the video query once and, when extras are requested, a second time with the
        /// extra types enabled (the same query object is reused on purpose).
        /// </summary>
        private void QueryLibraryItems(InternalItemsQuery query, bool includeExtra, out BaseItem[] items,
            out BaseItem[] extras)
        {
            items = _libraryManager.GetItemList(query);
            extras = Array.Empty<BaseItem>();

            if (!includeExtra) return;

            query.ExtraTypes = LibraryApi.IncludeExtraTypes;
            extras = _libraryManager.GetItemList(query);
        }
    }
}
