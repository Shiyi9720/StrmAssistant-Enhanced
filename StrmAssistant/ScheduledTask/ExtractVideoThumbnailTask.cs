using System;
using MediaBrowser.Controller.Entities;
using System.Collections.Generic;
using MediaBrowser.Controller.Library;
using System.Threading;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.IO;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Logging;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;
using static StrmAssistant.Options.MediaInfoExtractOptions;
using StrmAssistant.Common;

namespace StrmAssistant.ScheduledTask
{
    public class ExtractVideoThumbnailTask : IScheduledTask
    {
        private readonly IItemRepository _itemRepository;
        private readonly ILibraryManager _libraryManager;
        private readonly IFileSystem _fileSystem;

        private ILogger Log => Plugin.Instance?.Logger;

        public ExtractVideoThumbnailTask(IFileSystem fileSystem, ILibraryManager libraryManager,
            IItemRepository itemRepository)
        {
            _itemRepository = itemRepository;
            _libraryManager = libraryManager;
            _fileSystem = fileSystem;
        }

        /// <summary>
        /// Restores the persisted chapter info of the item when the mode asks for it. Returns true
        /// when the stored info was found, so the thumbnail extraction can be skipped.
        /// </summary>
        private static async Task<bool> TryRestoreChapterInfoAsync(Video item, List<MediaBrowser.Model.Entities.ChapterInfo> chapters,
            IDirectoryService directoryService, bool persistMediaInfo)
        {
            if (!persistMediaInfo)
            {
                return false;
            }

            return await Plugin.MediaInfoApi
                .DeserializeChapterInfo(item, chapters, directoryService, "VideoThumbnailExtract Task")
                .ConfigureAwait(false);
        }

        /// <summary>Extracts the missing thumbnail images of one item.</summary>
        private async Task<bool> RefreshImagesAsync(Video item, List<MediaBrowser.Model.Entities.ChapterInfo> chapters,
            IDirectoryService directoryService, CancellationToken cancellationToken, ThumbnailRunState run)
        {
            var libraryOptions = _libraryManager.GetLibraryOptions(item);

            return await Plugin.VideoThumbnailApi
                .RefreshThumbnailImages(item, libraryOptions, directoryService, chapters, true, true,
                    cancellationToken, run.Distribution)
                .ConfigureAwait(false);
        }

        /// <summary>Runs one batch of items and returns once every worker finished.</summary>
        private static async Task AwaitWorkersAsync(List<Task> workers)
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            Log?.Info("VideoThumbnailExtract - Scheduled Task Execute");

            var concurrency = Plugin.Instance.GetPluginOptions().GeneralOptions.MaxConcurrentCount;
            Log?.Info("Master Max Concurrent Count: " + concurrency);
            var cooldownSeconds = CooldownSecondsFor(concurrency);
            if (cooldownSeconds.HasValue)
            {
                Log?.Info("Cooldown Duration Seconds: " + cooldownSeconds.Value);
            }

            var persistMode = Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.PersistMediaInfoMode;
            Log?.Info("Persist MediaInfo Mode: " + persistMode);
            var persistMediaInfo = PersistMediaInfoEnabled(persistMode);
            var mediaInfoRestoreMode = RestoreModeEnabled(persistMode);

            var items = Plugin.VideoThumbnailApi.FetchExtractTaskItems();
            Log?.Info($"VideoThumbnailExtract - Number of items: {items.Count}");

            var wasRunning = items.Count > 0;
            if (wasRunning) IsRunning = true;

            try
            {
                await RunAsync(items, persistMediaInfo, mediaInfoRestoreMode, cooldownSeconds,
                    cancellationToken, progress).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Log?.Info("VideoThumbnailExtract - Scheduled Task Cancelled");
            }
            catch (Exception ex)
            {
                Log?.ErrorException("VideoThumbnailExtract - Scheduled Task Failed", ex);
                throw;
            }
            finally
            {
                if (wasRunning) IsRunning = false;
            }
        }

        private async Task RunAsync(List<Video> items, bool persistMediaInfo, bool mediaInfoRestoreMode,
            int? cooldownSeconds, CancellationToken cancellationToken, IProgress<double> progress)
        {
            var directoryService = new DirectoryService(Log, _fileSystem);
            var run = new ThumbnailRunState(items.Count);
            var tasks = new List<Task>(items.Count);

            foreach (var item in items)
            {
                if (!await TryAcquireAsync(QueueManager.MasterSemaphore, cancellationToken).ConfigureAwait(false))
                {
                    Log?.Info("VideoThumbnailExtract - Scheduled Task Cancelled");
                    Log?.Info("VideoThumbnailExtract - Distribution Summary - " +
                              run.Distribution.ToLogMessage());
                    return;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    QueueManager.MasterSemaphore.Release();
                    Log?.Info("VideoThumbnailExtract - Scheduled Task Cancelled");
                    Log?.Info("VideoThumbnailExtract - Distribution Summary - " +
                              run.Distribution.ToLogMessage());
                    return;
                }

                var taskIndex = run.NextTaskIndex();
                tasks.Add(Task.Run(
                    () => ProcessItemAsync(item, taskIndex, persistMediaInfo, mediaInfoRestoreMode,
                        cooldownSeconds, directoryService, run, cancellationToken, progress),
                    cancellationToken));
            }

            await AwaitWorkersAsync(tasks).ConfigureAwait(false);

            progress.Report(100.0);

            var succeeded = run.Completed - run.Skipped - run.Failed;
            Log?.Info("VideoThumbnailExtract - Outcome: " +
                      ScheduledTaskFailurePolicy.Summary(succeeded, run.Failed, run.Skipped));
            Log?.Info($"VideoThumbnailExtract - Number of items skipped: {run.Skipped}");
            Log?.Info("VideoThumbnailExtract - Distribution Summary - " + run.Distribution.ToLogMessage());

            if (!cancellationToken.IsCancellationRequested)
            {
                ScheduledTaskFailurePolicy.ThrowIfFailed("VideoThumbnailExtract", succeeded, run.Failed,
                    run.Skipped);
            }

            Log?.Info("VideoThumbnailExtract - Scheduled Task Complete");
        }

        private async Task ProcessItemAsync(Video item, int taskIndex, bool persistMediaInfo,
            bool mediaInfoRestoreMode, int? cooldownSeconds, IDirectoryService directoryService,
            ThumbnailRunState run, CancellationToken cancellationToken, IProgress<double> progress)
        {
            var extracted = false;

            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    Log?.Info("VideoThumbnailExtract - Scheduled Task Cancelled");
                    return;
                }

                var chapters = _itemRepository.GetChapters(item);

                if (await TryRestoreChapterInfoAsync(item, chapters, directoryService, persistMediaInfo)
                        .ConfigureAwait(false))
                {
                    return;
                }

                if (mediaInfoRestoreMode)
                {
                    run.NoteSkipped();
                    return;
                }

                extracted = await RefreshImagesAsync(item, chapters, directoryService, cancellationToken,
                    run).ConfigureAwait(false);

                if (!extracted)
                {
                    run.NoteFailed();
                }
            }
            catch (OperationCanceledException)
            {
                if (ScheduledTaskFailurePolicy.IsTaskCancellation(cancellationToken))
                {
                    Log?.Info("VideoThumbnailExtract - Scheduled Task Cancelled");
                }
                else
                {
                    run.NoteFailed();
                    Log?.Warn($"VideoThumbnailExtract - Item timed out: {item.Name} - {item.Path}");
                }
            }
            catch (Exception e)
            {
                run.NoteFailed();
                Log?.ErrorException($"VideoThumbnailExtract - Item failed: {item.Name} - {item.Path}", e);
            }
            finally
            {
                if (extracted && cooldownSeconds.HasValue)
                {
                    await DelayQuietlyAsync(cooldownSeconds.Value, cancellationToken).ConfigureAwait(false);
                }

                QueueManager.MasterSemaphore.Release();

                var completed = run.NoteCompleted();
                progress.Report(completed / run.Total * 100);

                if (!mediaInfoRestoreMode)
                {
                    Log?.Info(
                        $"VideoThumbnailExtract - Progress {completed}/{run.Total} - Task {taskIndex}: {item.Path}");
                }
            }
        }

        private static async Task<bool> TryAcquireAsync(AsyncSemaphore semaphore,
            CancellationToken cancellationToken)
        {
            try
            {
                await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                // A cancelled wait means the run stopped accepting new items.
                return false;
            }
        }

        private static async Task DelayQuietlyAsync(int seconds, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(seconds * 1000, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A cancelled cooldown simply ends the run; the item itself already completed.
            }
        }

        private static int? CooldownSecondsFor(int concurrency)
        {
            if (concurrency != 1)
            {
                return null;
            }

            return Plugin.Instance.GetPluginOptions().GeneralOptions.CooldownDurationSeconds;
        }

        private static bool PersistMediaInfoEnabled(string persistMode)
        {
            return !string.Equals(persistMode, PersistMediaInfoOption.None.ToString(), StringComparison.Ordinal);
        }

        private static bool RestoreModeEnabled(string persistMode)
        {
            return string.Equals(persistMode, PersistMediaInfoOption.Restore.ToString(), StringComparison.Ordinal);
        }

        private sealed class ThumbnailRunState
        {
            private int _scheduled;
            private int _completed;
            private int _skipped;
            private int _failed;

            public ThumbnailRunState(int itemCount)
            {
                Total = itemCount;
            }

            public double Total { get; }

            public DistributionStats Distribution { get; } = new DistributionStats();

            public int Completed => _completed;

            public int Skipped => _skipped;

            public int Failed => _failed;

            public int NextTaskIndex()
            {
                return ++_scheduled;
            }

            public int NoteCompleted()
            {
                return Interlocked.Increment(ref _completed);
            }

            public void NoteSkipped()
            {
                Interlocked.Increment(ref _skipped);
            }

            public void NoteFailed()
            {
                Interlocked.Increment(ref _failed);
            }
        }

        public string Name => "Extract Video Thumbnail";

        public string Key => "VideoThumbnailExtractTask";

        public string Category => LocalizedText.Get("PluginOptions_EditorTitle_Strm_Assistant");

        public string Description => LocalizedText.Get(
            "ExtractVideoThumbnailTask_Description_Extract_video_thumbnail_preview");

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

        public static bool IsRunning { get; private set; }
    }
}
