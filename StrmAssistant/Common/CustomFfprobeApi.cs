using Emby.Media.Model.ProbeModel;
using MediaBrowser.Common.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Locates a static ffprobe build that can read disc images over a remote protocol.
    /// Emby's bundled ffprobe has no bluray protocol and therefore cannot probe an ISO, and it
    /// cannot follow an http/smb shortcut either. A suitable static ffprobe build (with libbluray
    /// and the bluray/http bridge) is resolved in this order:
    ///  1. the path configured in the plugin settings,
    ///  2. the plugin data folder (bin/ffprobe),
    ///  3. Emby's config/bin folder,
    ///  4. a first-use download into the plugin data folder for the current platform. The archive
    ///     is pinned to an immutable commit of the public release repository and verified against
    ///     a compiled-in SHA256 before it is unpacked; a mismatch fails the download.
    /// No candidate means the caller silently falls back to the regular probe path.
    /// </summary>
    internal static class CustomFfprobeApi
    {
        private const string StaticFfprobeVersion = "9.0.2";

        // Public third-party static ffprobe build, fetched only for a first-use runtime download;
        // the plugin does not redistribute it. The URL is pinned to the commit that uploaded the
        // 9.0.2 archives (2026-11-05) instead of the moving main branch, so the bytes behind it
        // can never change; the SHA256 values below were computed from that exact commit.
        private const string StaticFfprobeCommit = "4728021cb8e1adc1862829d8b4de960fe15474d4";

        internal const string StaticFfprobeUrl =
            "https://raw.githubusercontent.com/sjtuross/StrmAssistant.Releases/" + StaticFfprobeCommit +
            "/static-ffprobe/{0}/ffprobe_" + StaticFfprobeVersion + ".zip";

        /// <summary>
        /// SHA256 of the ffprobe archive each platform folder serves at the pinned commit. A
        /// download is unpacked only after its hash matches; there is no unverified fallback.
        /// </summary>
        internal static readonly IReadOnlyDictionary<string, string> StaticFfprobeSha256 =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["linux_x64"] = "a5cd7eb1f218d57e560cc568ddd3e4c40ba499e3c0000a3b43b29efb43a154af",
                ["linux_arm64"] = "25cea4d479bf10c9e274a3979485dd363959c97fead557e18dc86c7a0ecf8178",
                ["osx_x64"] = "7f7bc6aa0c2d031741fca24179725e2420e4fcb472dc9f213b56d469528e1d03",
                ["osx_arm64"] = "df8a53f5a541de7042525539e6f9e5f13b0a7d0979b0de09e9650f7f5a095053",
                ["win_x64"] = "a21a9341b52faec7b06d5418942c0ba7ef3845911e8f3236b2fa45dc0efa216c"
            };

        // A static ffprobe archive is a few megabytes; anything far beyond that is an abnormal
        // download and is discarded instead of being unpacked.
        internal const long MaxStaticFfprobeArchiveBytes = 100L * 1024 * 1024;

        private static readonly object DownloadLock = new object();
        private static readonly SemaphoreSlim DownloadGate = new SemaphoreSlim(1, 1);
        private static readonly ConcurrentDictionary<string, byte> Validated =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, byte> Invalid =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        private static Task<string> _downloadTask;
        private static DateTime _nextDownloadAttemptUtc = DateTime.MinValue;

        private static ILogger Logger => Plugin.Instance?.Logger;

        private static string ExecutableName =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ffprobe.exe" : "ffprobe";

        internal static bool IsHttpUrl(string path)
        {
            return path != null &&
                   (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        }

        internal static bool IsSmbUrl(string path)
        {
            return path != null && path.StartsWith("smb://", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsRemoteUrl(string path)
        {
            return IsHttpUrl(path) || IsSmbUrl(path);
        }

        internal static string NormalizeInput(string inputPath)
        {
            if (string.IsNullOrEmpty(inputPath)) return inputPath;

            const string blurayPrefix = "bluray:";

            return inputPath.StartsWith(blurayPrefix, StringComparison.OrdinalIgnoreCase)
                ? blurayPrefix + StrmUrlHelper.Normalize(inputPath.Substring(blurayPrefix.Length))
                : StrmUrlHelper.Normalize(inputPath);
        }

        /// <summary>
        /// Returns a validated ffprobe path, or null when no static build is available. The
        /// first call may start a background download; a short wait is used so a first-time
        /// remote extraction can still use it, while later scans pick it up without blocking.
        /// </summary>
        internal static async Task<string> GetPathAsync(CancellationToken cancellationToken)
        {
            try
            {
                var configured = Plugin.Instance?.GetPluginOptions().MediaInfoExtractOptions
                    .CustomFfprobePath?.Trim().Trim('"');

                if (!string.IsNullOrEmpty(configured) && File.Exists(configured))
                {
                    return await ValidateAsync(configured, cancellationToken).ConfigureAwait(false)
                        ? configured
                        : null;
                }

                foreach (var candidate in GetStandardPaths())
                {
                    if (!File.Exists(candidate)) continue;

                    if (await ValidateAsync(candidate, cancellationToken).ConfigureAwait(false))
                    {
                        return candidate;
                    }
                }

                var download = EnsureDownloadedAsync();

                if (download != null)
                {
                    var completed = await Task.WhenAny(download,
                            Task.Delay(TimeSpan.FromSeconds(20), cancellationToken))
                        .ConfigureAwait(false);

                    if (completed == download)
                    {
                        var path = await download.ConfigureAwait(false);

                        if (!string.IsNullOrEmpty(path) &&
                            await ValidateAsync(path, cancellationToken).ConfigureAwait(false))
                        {
                            return path;
                        }
                    }
                }
            }
            catch (OperationCanceledException e)
            {
                // expected: the caller cancelled the probe; the caller decides what to do next.
                Plugin.Instance?.Logger?.Debug("CustomFfprobeApi - Probe cancelled" +
                                               Environment.NewLine + e);
            }
            catch (Exception e)
            {
                Logger?.Debug("CustomFfprobe - Resolve failed: " + e.Message);
            }

            return null;
        }

        private static string[] GetStandardPaths()
        {
            var dataFolder = Plugin.Instance?.DataFolderPath;

            if (string.IsNullOrEmpty(dataFolder))
            {
                dataFolder = Path.Combine(Plugin.Instance.ApplicationPaths.PluginConfigurationsPath,
                    "StrmAssistant");
            }

            var programData = Plugin.Instance?.ApplicationPaths?.ProgramDataPath;

            return new[]
            {
                Path.Combine(dataFolder, "bin", ExecutableName),
                string.IsNullOrEmpty(programData)
                    ? null
                    : Path.Combine(programData, "config", "bin", ExecutableName)
            }.Where(p => !string.IsNullOrEmpty(p)).ToArray();
        }

        private static async Task<bool> ValidateAsync(string path, CancellationToken cancellationToken)
        {
            string key;

            try
            {
                var info = new FileInfo(path);

                if (!info.Exists || info.Length == 0) return false;

                key = path + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Debug("CustomFfprobeApi - Failed to validate probe: " + path +
                                               Environment.NewLine + e);
                return false;
            }

            if (Validated.ContainsKey(key)) return true;
            if (Invalid.ContainsKey(key)) return false;

            try
            {
                var output = await FfmpegApi.RunAndCaptureAsync(Plugin.Instance?.FfmpegManager, path, "-version",
                    "CustomFfprobeVersion", 15000, cancellationToken).ConfigureAwait(false);

                if (output != null &&
                    output.IndexOf("ffprobe version", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Validated[key] = 0;
                    Logger?.Info("CustomFfprobe - Using " + path);

                    return true;
                }
            }
            catch (Exception e)
            {
                Logger?.Debug("CustomFfprobe - Validation failed: " + e.Message);
            }

            Invalid[key] = 0;
            Logger?.Info("CustomFfprobe - Not a usable ffprobe binary: " + path);

            return false;
        }

        private static Task<string> EnsureDownloadedAsync()
        {
            lock (DownloadLock)
            {
                if (_downloadTask != null) return _downloadTask;

                // Do not retry a failed download for every item; a missing network or an
                // unsupported platform would otherwise stall each scan.
                if (DateTime.UtcNow < _nextDownloadAttemptUtc) return null;

                return _downloadTask = DownloadAsync();
            }
        }

        private static async Task<string> DownloadAsync()
        {
            await DownloadGate.WaitAsync().ConfigureAwait(false);

            var success = false;

            try
            {
                var platform = GetPlatformFolder();

                if (platform == null)
                {
                    Logger?.Info("CustomFfprobe - No static ffprobe build for this platform: " +
                                 RuntimeInformation.OSDescription + " / " +
                                 RuntimeInformation.ProcessArchitecture);

                    return null;
                }

                if (!StaticFfprobeSha256.TryGetValue(platform, out var expectedSha256))
                {
                    // Integrity is not optional: without a pinned checksum the archive is never
                    // downloaded, so no unverified binary can reach the probe path.
                    Logger?.Info("CustomFfprobe - No pinned SHA256 for the static ffprobe build of " +
                                 platform + "; download refused");

                    return null;
                }

                var destination = GetStandardPaths().First();
                var folder = Path.GetDirectoryName(destination);

                if (string.IsNullOrEmpty(folder)) return null;

                Directory.CreateDirectory(folder);

                if (File.Exists(destination) &&
                    await ValidateAsync(destination, CancellationToken.None).ConfigureAwait(false))
                {
                    success = true;
                    return destination;
                }

                var tempZip = Path.Combine(Path.GetTempPath(),
                    "strmassistant-ffprobe-" + Guid.NewGuid().ToString("N") + ".zip");

                try
                {
                    Logger?.Info("CustomFfprobe - Downloading static ffprobe for " + platform);

                    var httpClient = Plugin.Instance?.HttpClient;

                    if (httpClient is null) return null;

                    using (var response = await httpClient.SendAsync(new HttpRequestOptions
                           {
                               Url = string.Format(StaticFfprobeUrl, platform),
                               DownloadFilePath = tempZip,
                               BufferContent = false,
                               TimeoutMs = 600000,
                               ThrowOnErrorResponse = false,
                               LogRequest = false,
                               LogResponse = false,
                               LogErrors = false,
                               UserAgent = Plugin.Instance?.UserAgent
                           }, "GET").ConfigureAwait(false))
                    {
                        if (response.StatusCode != HttpStatusCode.OK &&
                            response.StatusCode != HttpStatusCode.PartialContent)
                        {
                            Logger?.Info("CustomFfprobe - Download failed: HTTP " +
                                         (int)response.StatusCode);

                            return null;
                        }
                    }

                    if (!File.Exists(tempZip)) return null;

                    var archiveLength = new FileInfo(tempZip).Length;

                    if (archiveLength > MaxStaticFfprobeArchiveBytes)
                    {
                        Logger?.Info("CustomFfprobe - Download failed: archive is " + archiveLength +
                                     " bytes, above the " + MaxStaticFfprobeArchiveBytes +
                                     " byte limit");

                        return null;
                    }

                    var archiveSha256 = ComputeSha256(tempZip);

                    if (!string.Equals(archiveSha256, expectedSha256,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        Logger?.Info("CustomFfprobe - Download failed: SHA256 mismatch for " +
                                     platform + " (expected " + expectedSha256 + ", got " +
                                     archiveSha256 + "); archive discarded");

                        return null;
                    }

                    using (var archive = ZipFile.OpenRead(tempZip))
                    {
                        var entry = archive.Entries.FirstOrDefault(e =>
                            string.Equals(e.Name, "ffprobe", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(e.Name, "ffprobe.exe", StringComparison.OrdinalIgnoreCase));

                        if (entry is null) return null;

                        entry.ExtractToFile(destination, true);
                    }

                    MakeExecutable(destination);

                    if (await ValidateAsync(destination, CancellationToken.None).ConfigureAwait(false))
                    {
                        Logger?.Info("CustomFfprobe - Downloaded to " + destination);
                        success = true;

                        return destination;
                    }

                    return null;
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempZip)) File.Delete(tempZip);
                    }
                    catch (Exception e)
                    {
                        Plugin.Instance?.Logger?.Debug("CustomFfprobeApi - Failed to delete temp archive: " +
                                                       tempZip + Environment.NewLine + e);
                    }
                }
            }
            catch (Exception e)
            {
                Logger?.Info("CustomFfprobe - Download failed: " + e.Message);

                return null;
            }
            finally
            {
                DownloadGate.Release();

                if (!success)
                {
                    _nextDownloadAttemptUtc = DateTime.UtcNow.AddHours(1);
                }

                lock (DownloadLock)
                {
                    _downloadTask = null;
                }
            }
        }

        /// <summary>SHA256 of a file as lowercase hex.</summary>
        internal static string ComputeSha256(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var sha256 = SHA256.Create())
            {
                return BitConverter.ToString(sha256.ComputeHash(stream))
                    .Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        private static string GetPlatformFolder()
        {
            var architecture = RuntimeInformation.ProcessArchitecture;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                if (architecture == Architecture.X64) return "linux_x64";
                if (architecture == Architecture.Arm64) return "linux_arm64";
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                if (architecture == Architecture.X64) return "osx_x64";
                if (architecture == Architecture.Arm64) return "osx_arm64";
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                     architecture == Architecture.X64)
            {
                return "win_x64";
            }

            return null;
        }

        private static void MakeExecutable(string path)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;

            try
            {
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "chmod",
                    Arguments = "+x \"" + path + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });

                process?.WaitForExit(5000);
            }
            catch (Exception e)
            {
                Logger?.Debug("CustomFfprobe - chmod failed: " + e.Message);
            }
        }

        /// <summary>
        /// Probes the given input (for example "bluray:http://host/movie.iso") with the static
        /// build and normalizes the result the same way Emby's probe manager does. Returns null
        /// on any failure so callers can fall back to their existing behaviour.
        /// </summary>
        internal static async Task<MediaInfo> ProbeAsync(string inputPath, bool isAudio,
            MediaProtocol protocol, CancellationToken cancellationToken)
        {
            inputPath = NormalizeInput(inputPath);

            var json = await RunProbeJsonAsync(inputPath,
                "-show_streams -show_chapters -show_format",
                cancellationToken).ConfigureAwait(false);

            return NormalizeProbeJson(json, isAudio, inputPath, protocol);
        }

        /// <summary>
        /// Deserializes raw ffprobe JSON and runs it through the same normalizer as an ordinary
        /// Emby probe. The distributed media-info endpoint returns the raw JSON so that the
        /// master, rather than the worker, owns the conversion into Emby's media model.
        /// </summary>
        internal static MediaInfo NormalizeProbeJson(string json, bool isAudio, string inputPath,
            MediaProtocol protocol)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;

            inputPath = NormalizeInput(inputPath);

            try
            {
                var probeResult = Plugin.Instance?.JsonSerializer
                    .DeserializeFromString<ProbeResult>(json);

                if (probeResult is null ||
                    (probeResult.streams is null && probeResult.format is null))
                {
                    return null;
                }

                return Normalize(probeResult, isAudio, inputPath, protocol);
            }
            catch (Exception e)
            {
                Logger?.Debug("CustomFfprobe - Probe failed: " + e.Message);

                return null;
            }
        }

        /// <summary>
        /// Runs the static ffprobe with the given output options and returns the raw JSON object.
        /// Some signals are not part of Emby's ProbeResult, notably `-show_stream_groups`, which
        /// is the only way a UHD Blu-ray Dolby Vision Profile 7 enhancement layer is visible.
        /// Returns null when the static build is unavailable or the probe fails, so callers can
        /// keep their existing behaviour.
        /// </summary>
        internal static Task<string> RunProbeJsonAsync(string inputPath, string outputArguments,
            CancellationToken cancellationToken)
        {
            return RunProbeJsonAsync(inputPath, outputArguments, 120000, cancellationToken);
        }

        internal static async Task<string> RunProbeJsonAsync(string inputPath, string outputArguments,
            int timeoutMs, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(inputPath)) return null;

            inputPath = NormalizeInput(inputPath);

            var exePath = await GetPathAsync(cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrEmpty(exePath)) return null;

            try
            {
                var arguments = "-v error -print_format json " + (outputArguments ?? string.Empty) +
                                " \"" + inputPath + "\"";

                var run = await FfmpegApi.RunAndCaptureWithExitCodeAsync(Plugin.Instance?.FfmpegManager,
                    exePath, arguments, "CustomFfprobe", timeoutMs > 0 ? timeoutMs : 120000,
                    cancellationToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(run.Output)) return null;

                var start = run.Output.IndexOf('{');
                var end = run.Output.LastIndexOf('}');
                var json = start < 0 || end <= start
                    ? null
                    : run.Output.Substring(start, end - start + 1);

                // ffprobe prints an empty JSON object even when it fails (missing/unreadable
                // input), so a non-zero exit code with no stream data must be a hard failure.
                // A non-zero exit code that still produced stream data is kept as-is: the probe
                // succeeded for our purposes and must not be discarded.
                if (run.ExitCode.GetValueOrDefault() != 0 &&
                    (json is null ||
                     (json.IndexOf("\"streams\"", StringComparison.Ordinal) < 0 &&
                      json.IndexOf("\"stream_groups\"", StringComparison.Ordinal) < 0)))
                {
                    Logger?.Debug(
                        $"CustomFfprobe - Probe failed: exitCode={run.ExitCode}, arguments={outputArguments}");

                    return null;
                }

                return json;
            }
            catch (OperationCanceledException e)
            {
                // expected: the caller cancelled the probe; no result is available.
                Plugin.Instance?.Logger?.Debug("CustomFfprobeApi - Probe cancelled" +
                                               Environment.NewLine + e);
                return null;
            }
            catch (Exception e)
            {
                Logger?.Debug("CustomFfprobe - Probe failed: " + e.Message);

                return null;
            }
        }

        /// <summary>
        /// Emby's ProbeResultNormalizer lives in Emby.Server.MediaEncoding, which is not one of
        /// the reference assemblies this plugin compiles against. Resolve it at runtime (the
        /// assembly is always loaded together with the probe manager) so a probe result goes
        /// through exactly the same normalization as an ordinary Emby probe.
        /// </summary>
        private static MediaInfo Normalize(ProbeResult probeResult, bool isAudio, string path,
            MediaProtocol protocol)
        {
            var type = Type.GetType(
                "Emby.Server.MediaEncoding.Probing.ProbeResultNormalizer, Emby.Server.MediaEncoding");

            if (type is null) return null;

            var constructor = type.GetConstructor(new[]
            {
                typeof(ILogger), typeof(IFileSystem), typeof(ILocalizationManager)
            });

            if (constructor is null) return null;

            var normalizer = constructor.Invoke(new object[]
            {
                Plugin.Instance?.Logger, Plugin.Instance?.FileSystem, Plugin.Instance?.LocalizationManager
            });

            var method = type.GetMethod("GetMediaInfo", new[]
            {
                typeof(ProbeResult), typeof(bool), typeof(string), typeof(MediaProtocol)
            });

            return method?.Invoke(normalizer, new object[] { probeResult, isAudio, path, protocol })
                as MediaInfo;
        }
    }
}
