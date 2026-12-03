using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using StrmAssistant.Properties;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.ScheduledTask
{
    public class UpdatePluginTask : IScheduledTask
    {
        private ILogger _logger => Plugin.Instance?.Logger;
        private readonly IApplicationHost _applicationHost;
        private readonly IApplicationPaths _applicationPaths;
        private readonly IHttpClient _httpClient;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly IActivityManager _activityManager;
        private readonly ILocalizationManager _localizationManager;
        private readonly IServerApplicationHost _serverApplicationHost;

        public UpdatePluginTask(IApplicationHost applicationHost, IApplicationPaths applicationPaths,
            IHttpClient httpClient, IJsonSerializer jsonSerializer, IActivityManager activityManager,
            ILocalizationManager localizationManager, IServerApplicationHost serverApplicationHost)
        {
            _applicationHost = applicationHost;
            _applicationPaths = applicationPaths;
            _httpClient = StrmAssistant.Common.ProxyApi.Wrap(httpClient);
            _jsonSerializer = jsonSerializer;
            _activityManager = activityManager;
            _localizationManager = localizationManager;
            _serverApplicationHost = serverApplicationHost;
        }

        private static string PluginAssemblyFilename => Assembly.GetExecutingAssembly().GetName().Name + ".dll";
        private static string RepoReleaseUrl => "https://api.github.com/repos/Shiyi9720/StrmAssistant-Enhanced/releases/latest";

        public string Key => "UpdatePluginTask";

        public string Name => "Update Plugin";
        //public string Name =>
        //    Resources.ResourceManager.GetString("UpdatePluginTask_Name_Update_Plugin",
        //        Plugin.Instance.DefaultUICulture);

        public string Description => Resources.ResourceManager.GetString(
            "UpdatePluginTask_Description_Updates_plugin_to_the_latest_version", Plugin.Instance.DefaultUICulture);

        public string Category => Resources.ResourceManager.GetString("PluginOptions_EditorTitle_Strm_Assistant",
            Plugin.Instance.DefaultUICulture);

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            var dayOfWeek = (DayOfWeek)new Random().Next(7);
            var minutesIntoDay = new Random().Next(24 * 4) * 15;

            return new[]
            {
                new TaskTriggerInfo
                {
                    Type = TaskTriggerInfo.TriggerWeekly,
                    DayOfWeek = dayOfWeek,
                    TimeOfDayTicks = TimeSpan.FromMinutes(minutesIntoDay).Ticks
                }
            };
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            await Task.Yield();
            progress.Report(0);

            var failed = 0;

            try
            {
                var githubToken = Plugin.Instance.GetPluginOptions().AboutOptions.GitHubToken;
                var release = await FetchLatestReleaseAsync(githubToken, cancellationToken).ConfigureAwait(false);

                if (!TryParseVersions(Plugin.Instance.CurrentVersion, release?.tag_name,
                        out var currentVersion, out var remoteVersion))
                {
                    // A missing tag_name (empty body, rate-limit or error payload) or an
                    // uncomparable assembly version used to be logged and skipped, so the task
                    // still reported Completed without downloading anything and the caller could
                    // not tell "nothing to do" from "the check did not work". Fail the run.
                    throw new InvalidDataException(
                        $"Cannot compare plugin versions: current '{Plugin.Instance.CurrentVersion}', " +
                        $"remote '{release?.tag_name}'");
                }

                if (currentVersion.CompareTo(remoteVersion) < 0)
                {
                    _logger?.Info("Found new plugin version: {0}", remoteVersion);

                    var asset = FindAsset(release);
                    var url = asset?.browser_download_url;

                    if (url is null || !Uri.IsWellFormedUriString(url, UriKind.Absolute))
                    {
                        throw new Exception("Invalid download url");
                    }

                    // GitHub computes this digest over the uploaded asset, so it covers exactly
                    // the bytes we are about to install. No digest means the download cannot be
                    // proven intact; an unverified self-update is worse than skipping the update.
                    var expectedHash = PluginUpdateInstaller.NormalizeSha256Digest(asset.digest);
                    if (expectedHash == null)
                    {
                        throw new InvalidDataException(
                            $"Release asset {PluginAssemblyFilename} has no usable sha256 digest; refusing to install {remoteVersion}");
                    }

                    var dllFilePath = Path.Combine(_applicationPaths.PluginsPath, PluginAssemblyFilename);
                    var tempFilePath = Path.Combine(_applicationPaths.PluginsPath,
                        PluginAssemblyFilename + "." + Guid.NewGuid().ToString("N") + ".download");
                    var backupFilePath = Path.Combine(_applicationPaths.PluginsPath,
                        PluginUpdateInstaller.BuildBackupFileName(PluginAssemblyFilename,
                            Plugin.Instance.CurrentVersion, DateTimeOffset.UtcNow));

                    await DownloadAndInstallAsync(url, expectedHash, githubToken, tempFilePath, dllFilePath,
                        backupFilePath, remoteVersion, progress, cancellationToken).ConfigureAwait(false);

                    _logger?.Info("Plugin update complete");

                    ReportInstalled(remoteVersion);

                    _applicationHost.NotifyPendingRestart();
                }
                else
                {
                    // The weekly trigger used to page the admins even when there was nothing to
                    // do. "Already current" is the normal outcome, so log it instead.
                    _logger?.Info("No need to update: current {0}, remote {1}",
                        Plugin.Instance.CurrentVersion, remoteVersion);
                }
            }
            catch (OperationCanceledException)
            {
                // expected: the server is shutting down; not an update failure.
                _logger?.Info("UpdatePlugin - Scheduled Task Cancelled");
                return;
            }
            catch (Exception e)
            {
                failed = 1;

                ReportInstallFailed(e);

                _ = Plugin.NotificationApi.SendMessageToAdmins(
                    $"[{Resources.PluginOptions_EditorTitle_Strm_Assistant}] {Resources.Update_Failed_Message}", 1000);
                _logger?.Error("Update failed: {0}", e.Message + Environment.NewLine + e.StackTrace);
            }

            progress.Report(100);
            _logger?.Info("UpdatePlugin - Outcome: " + ScheduledTaskFailurePolicy.Summary(0, failed, 0));
            ScheduledTaskFailurePolicy.ThrowIfFailed("UpdatePlugin", 0, failed, 0);
        }

        /// <summary>
        /// The release check and the download use the same request shape; only the URL and the
        /// progress callback differ, so the options are filled in field by field here.
        /// </summary>
        private static HttpRequestOptions CreateRequest(string url, CancellationToken cancellationToken)
        {
            var request = new HttpRequestOptions();
            request.Url = url;
            request.CancellationToken = cancellationToken;
            request.UserAgent = Plugin.Instance.UserAgent;
            request.EnableDefaultUserAgent = false;

            return request;
        }

        private static string BuildAuthorizationHeader(string githubToken)
        {
            return string.IsNullOrWhiteSpace(githubToken) ? string.Empty : $"token {githubToken}";
        }

        private async Task<ApiResponseInfo> FetchLatestReleaseAsync(string githubToken,
            CancellationToken cancellationToken)
        {
            var request = CreateRequest(RepoReleaseUrl, cancellationToken);
            request.AcceptHeader = "application/json";
            request.RequestHeaders["Authorization"] = BuildAuthorizationHeader(githubToken);

            using (var response = await _httpClient.SendAsync(request, "GET").ConfigureAwait(false))
            await using (var contentStream = response.Content)
            {
                return _jsonSerializer.DeserializeFromStream<ApiResponseInfo>(contentStream);
            }
        }

        /// <summary>
        /// Downloads the release asset to a temporary file, verifies its digest, installs it over
        /// the plugin assembly (leaving a backup) and prunes old backups. The temporary file is
        /// removed on every exit path.
        /// </summary>
        private async Task DownloadAndInstallAsync(string url, string expectedHash, string githubToken,
            string tempFilePath, string dllFilePath, string backupFilePath, Version remoteVersion,
            IProgress<double> progress, CancellationToken cancellationToken)
        {
            try
            {
                var githubProxy = Plugin.Instance.GetPluginOptions().AboutOptions.GitHubProxy;
                var downloadUrl = string.IsNullOrWhiteSpace(githubProxy)
                    ? url
                    : $"{githubProxy.TrimEnd('/')}/{url.TrimStart('/')}";

                var request = CreateRequest(downloadUrl, cancellationToken);
                request.Progress = progress;
                request.RequestHeaders["Authorization"] = BuildAuthorizationHeader(githubToken);

                await using (var responseStream = await _httpClient.Get(request).ConfigureAwait(false))
                await using (var fileStream = new FileStream(tempFilePath, FileMode.CreateNew,
                                 FileAccess.Write, FileShare.None))
                {
                    await responseStream.CopyToAsync(fileStream, 81920, cancellationToken)
                        .ConfigureAwait(false);
                    await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                var actualHash = PluginUpdateInstaller.ComputeSha256(tempFilePath);
                if (!PluginUpdateInstaller.MatchesSha256(expectedHash, actualHash))
                {
                    throw new InvalidDataException(
                        $"Checksum mismatch for {PluginAssemblyFilename}: expected sha256:{expectedHash}, got sha256:{actualHash}");
                }

                // The verified file is still a separate file at this point; only the final
                // rename makes it live, and the old assembly is backed up first.
                if (!PluginUpdateInstaller.TryInstall(tempFilePath, dllFilePath, backupFilePath,
                        out var installError))
                {
                    throw new IOException("Install failed: " + installError);
                }

                _logger?.Info("Plugin update installed: {0} -> {1} (sha256 {2}, backup {3})",
                    Plugin.Instance.CurrentVersion, remoteVersion, actualHash,
                    Path.GetFileName(backupFilePath));

                var pruned = PluginUpdateInstaller.PruneBackups(_applicationPaths.PluginsPath,
                    PluginAssemblyFilename, PluginUpdateInstaller.DefaultBackupRetention,
                    out var pruneError);
                if (pruneError != null)
                {
                    _logger?.Warn("UpdatePlugin - Failed to prune old backups: {0}", pruneError);
                }
                else if (pruned > 0)
                {
                    _logger?.Info("UpdatePlugin - Removed {0} old backup(s)", pruned);
                }
            }
            finally
            {
                if (File.Exists(tempFilePath))
                {
                    try
                    {
                        File.Delete(tempFilePath);
                    }
                    catch (Exception cleanupError)
                    {
                        _logger?.Warn("UpdatePlugin - Failed to delete temporary download {0}: {1}",
                            tempFilePath, cleanupError.Message);
                    }
                }
            }
        }

        private static ApiAssetInfo FindAsset(ApiResponseInfo release)
        {
            if (release?.assets is null) return null;

            foreach (var asset in release.assets)
            {
                if (asset.name == PluginAssemblyFilename) return asset;
            }

            return null;
        }

        private static bool TryParseVersions(string currentText, string remoteText, out Version current,
            out Version remote)
        {
            current = ParseVersion(currentText);
            remote = ParseVersion(remoteText);

            return current != null && remote != null;
        }

        private void ReportInstalled(Version remoteVersion)
        {
            var localizedTitle = _localizationManager.GetLocalizedString("XUpdatedOnTo");
            var entryName = string.Format(localizedTitle, Category, remoteVersion,
                _serverApplicationHost.FriendlyName);

            var entry = new ActivityLogEntry();
            entry.Name = entryName;
            entry.Type = "PluginUpdateInstalled";
            entry.Severity = LogSeverity.Info;

            _activityManager.Create(entry);
        }

        private void ReportInstallFailed(Exception error)
        {
            var localizedTitle = _localizationManager.GetLocalizedString("NameInstallFailedOn");
            var entryName = string.Format(localizedTitle, Category, _serverApplicationHost.FriendlyName);

            var entry = new ActivityLogEntry();
            entry.Name = entryName;
            entry.Type = "PluginUpdateFailed";
            entry.Overview = error.Message;
            entry.Severity = LogSeverity.Error;

            _activityManager.Create(entry);
        }

        private static Version ParseVersion(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return null;
            var text = v.StartsWith("v") ? v.Substring(1) : v;
            // 版本标记形如 public-ip-xxxx 时无法比较，返回 null 由调用方跳过自动更新
            return Version.TryParse(text, out var parsed) ? parsed : null;
        }

        internal class ApiResponseInfo
        {
            public string tag_name { get; set; } = string.Empty;

            public List<ApiAssetInfo> assets { get; set; } = new List<ApiAssetInfo>();
        }

        internal class ApiAssetInfo
        {
            public string name { get; set; } = string.Empty;

            public string browser_download_url { get; set; } = string.Empty;

            // "sha256:<hex>" computed by GitHub for the uploaded asset.
            public string digest { get; set; } = string.Empty;
        }
    }
}
