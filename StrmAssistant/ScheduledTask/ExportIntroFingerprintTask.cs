using StrmAssistant.Common;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.ScheduledTask
{
    /// <summary>
    /// Writes the intro detection fingerprints of the whole library to the export file.
    /// </summary>
    public class ExportIntroFingerprintTask : ScheduledTaskBase
    {
        public override string Key => "ExportIntroFingerprintTask";

        public override string Name => LocalizedText.Get("ExportIntroFingerprintTask_Name_Export_Intro_Fingerprints");

        public override string Description => LocalizedText.Get(
            "ExportIntroFingerprintTask_Description_Export_intro_detection_fingerprints_to_a_JSON_file");

        public override bool IsHidden => !Plugin.Instance.GetPluginOptions().IntroSkipOptions.EnableIntroSkip;

        public override Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            Logger?.Info("IntroFingerprintExport - Scheduled Task Execute");

            var failed = 0;

            try
            {
                Plugin.FingerprintLibraryApi.Export(progress, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Logger?.Info("IntroFingerprintExport - Scheduled Task Cancelled");
                return Task.CompletedTask;
            }
            catch (Exception e)
            {
                failed = 1;
                Logger?.ErrorException("IntroFingerprintExport - Failed", e);
            }

            progress.Report(100.0);
            Logger?.Info("IntroFingerprintExport - Outcome: " +
                         ScheduledTaskFailurePolicy.Summary(0, failed, 0));
            ScheduledTaskFailurePolicy.ThrowIfFailed("IntroFingerprintExport", 0, failed, 0);
            Logger?.Info("IntroFingerprintExport - Scheduled Task Complete");

            return Task.CompletedTask;
        }
    }
}
