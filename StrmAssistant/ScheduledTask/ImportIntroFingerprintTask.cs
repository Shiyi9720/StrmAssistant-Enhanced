using StrmAssistant.Common;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.ScheduledTask
{
    /// <summary>
    /// Reads intro detection fingerprints back from the export file.
    /// </summary>
    public class ImportIntroFingerprintTask : ScheduledTaskBase
    {
        public override string Key => "ImportIntroFingerprintTask";

        public override string Name => LocalizedText.Get("ImportIntroFingerprintTask_Name_Import_Intro_Fingerprints");

        public override string Description => LocalizedText.Get(
            "ImportIntroFingerprintTask_Description_Import_intro_detection_fingerprints_from_a_JSON_file");

        public override bool IsHidden => !Plugin.Instance.GetPluginOptions().IntroSkipOptions.EnableIntroSkip;

        public override Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            Logger?.Info("IntroFingerprintImport - Scheduled Task Execute");

            var failed = 0;

            try
            {
                Plugin.FingerprintLibraryApi.Import(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Logger?.Info("IntroFingerprintImport - Scheduled Task Cancelled");
                return Task.CompletedTask;
            }
            catch (Exception e)
            {
                failed = 1;
                Logger?.ErrorException("IntroFingerprintImport - Failed", e);
            }

            progress.Report(100.0);
            Logger?.Info("IntroFingerprintImport - Outcome: " +
                         ScheduledTaskFailurePolicy.Summary(0, failed, 0));
            ScheduledTaskFailurePolicy.ThrowIfFailed("IntroFingerprintImport", 0, failed, 0);
            Logger?.Info("IntroFingerprintImport - Scheduled Task Complete");

            return Task.CompletedTask;
        }
    }
}
