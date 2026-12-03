using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.ScheduledTask
{
    /// <summary>
    /// Removes the behaviour based intro and credits markers from every episode that carries
    /// them. The chapters themselves are kept, only the marker flags are cleared.
    /// </summary>
    public class ClearChapterMarkersTask : IScheduledTask
    {
        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            LogInfo("IntroSkip - Clear Task Execute");
            await Task.Yield();
            progress.Report(0);

            var targets = await LoadClearTargets(cancellationToken);

            progress.Report(50.0);

            var failed = await ClearMarkersOf(targets, progress, cancellationToken);

            if (failed > 0)
            {
                LogInfo("IntroSkip - Clear Task finished with " + failed + " failed item(s)");
            }

            progress.Report(100.0);
            LogInfo("IntroSkip - Clear Task Complete");
        }

        /// <summary>Collects the episodes whose markers have to be dropped.</summary>
        private static async Task<List<BaseItem>> LoadClearTargets(CancellationToken cancellationToken)
        {
            var targets = new List<BaseItem>();

            await Task.Run(() => targets = Plugin.ChapterApi.FetchClearTaskItems(new List<BaseItem>()), cancellationToken);

            return targets;
        }

        /// <summary>Clears the markers of every target and returns the number of failures.</summary>
        private async Task<int> ClearMarkersOf(List<BaseItem> targets, IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            double total = targets.Count;
            var current = 0;
            var failed = 0;

            await Task.Run(async () =>
            {
                foreach (var target in targets)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        LogInfo("IntroSkip - Clear Task Cancelled");
                        break;
                    }

                    progress.Report(ProgressWithinSecondHalf(current, total));

                    if (!TryClearMarkers(target))
                    {
                        failed++;
                    }

                    current++;
                    LogInfo("IntroSkip - Clear Task " + current + "/" + total + " - " + target.Path);

                    // Blocking the worker thread for a "yield" was pure overhead.
                    await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                }
            }, cancellationToken);

            return failed;
        }

        private bool TryClearMarkers(BaseItem target)
        {
            try
            {
                Plugin.ChapterApi.RemoveIntroCreditsMarkers(target);
                return true;
            }
            catch (Exception ex)
            {
                // One bad item must not abort the run and skip the remaining set.
                LogError("IntroSkip - Clear Task failed on " + target.Path + ": " + ex.Message);
                return false;
            }
        }

        /// <summary>Maps the items already handled onto the upper half of the progress bar.</summary>
        private static double ProgressWithinSecondHalf(int handled, double total) => 50 + handled / total * 100 / 2;

        public string Key => "IntroSkipClearTask";

        public string Name => "Clear Episode Intros";
        //public string Name => Resources.ResourceManager.GetString("ClearChapterMarkersTask_Name_Clear_Episode_Intros",
        //    Plugin.Instance.DefaultUICulture);

        public string Description =>
            LocalizedText.Get("ClearChapterMarkersTask_Description_Clears_behavior_based_intro_and_credits_markers");

        public string Category => LocalizedText.Get("PluginOptions_EditorTitle_Strm_Assistant");

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

        /// <summary>Writes to the plugin log without naming the logger type.</summary>
        private static void LogInfo(string message) => Plugin.Instance?.Logger?.Info(message);

        /// <summary>Reports a failure to the plugin log without naming the logger type.</summary>
        private static void LogError(string message) => Plugin.Instance?.Logger?.Error(message);
    }
}
