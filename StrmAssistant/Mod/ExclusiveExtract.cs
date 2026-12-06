using Emby.Media.Model.ProbeModel;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Services;
using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static StrmAssistant.Mod.PatchManager;
using static StrmAssistant.Options.MediaInfoExtractOptions;
using static StrmAssistant.Options.Utility;

namespace StrmAssistant.Mod
{
    public class ExclusiveExtract : PatchBase<ExclusiveExtract>
    {
        internal class RefreshContext
        {
            public long InternalId { get; set; }
            public MetadataRefreshOptions MetadataRefreshOptions { get; set; }
            public bool IsNewItem { get; set; }
            public bool IsScanning { get; set; }
            public bool IsPlayback { get; set; }
            public bool IsFileChanged { get; set; }
            public bool IsExternalSubtitleChanged { get; set; }
            public bool IsPersistInScope { get; set; }
            public bool MediaInfoUpdated { get; set; }
            public bool HasMetadataFetchers { get; set; }
        }

        private static MethodInfo _canRefreshMetadata;
        private static MethodInfo _canRefreshImage;
        private static MethodInfo _clearImages;
        private static MethodInfo _isSaverEnabledForItem;
        private static MethodInfo _afterMetadataRefresh;
        private static MethodInfo _isProbingAllowed;
        private static MethodInfo _runFfProcess;
        private static MethodInfo _getInputArgument;
        private static MethodInfo _getMediaInfo;

        private static MethodInfo _addVirtualFolder;
        private static MethodInfo _removeVirtualFolder;
        private static MethodInfo _addMediaPath;
        private static MethodInfo _removeMediaPath;

        private static MethodInfo _saveChapters;
        private static MethodInfo _deleteChapters;

        private static MethodInfo _getRefreshOptions;

        private static readonly AsyncLocal<bool> ShouldCleanEmbeddedMetadata = new AsyncLocal<bool>();
        private static readonly AsyncLocal<long> ExclusiveItem = new AsyncLocal<long>();
        private static readonly AsyncLocal<long> ProtectIntroItem = new AsyncLocal<long>();
        private static readonly AsyncLocal<RefreshContext> CurrentRefreshContext = new AsyncLocal<RefreshContext>();

        public ExclusiveExtract()
        {
            Initialize();

            if (PatchTracker.FallbackPatchApproach != PatchApproach.Harmony)
            {
                PatchManager.MarkUnavailable("the Emby methods to patch could not be located" +
                                             (string.IsNullOrEmpty(PatchTracker.FailureReason)
                                                 ? string.Empty
                                                 : ": " + PatchTracker.FailureReason));
                Plugin.Instance.Logger.Warn("ExclusiveExtract - unavailable: " + PatchManager.ModFailureReason);

                return;
            }

            PatchFfProbeProcess();

            if (Plugin.Instance.GetPluginOptions().MediaInfoExtractOptions.ExclusiveExtract)
            {
                Patch();
            }
        }

        protected override void OnInitialize()
        {
            ResolveProviderMethods();
            ResolveMediaEncodingMethods();
            ResolveLibraryStructureMethods();
            ResolveChapterMethods();
            ResolveRefreshOptionsMethod();
        }

        /// <summary>The Emby provider methods the exclusive extract hooks into.</summary>
        private void ResolveProviderMethods()
        {
            var embyProviders = Assembly.Load("Emby.Providers");
            var providerManager = embyProviders.GetType("Emby.Providers.Manager.ProviderManager");

            _canRefreshMetadata = FindMethod(providerManager, "CanRefresh", BindingFlags.Static | BindingFlags.NonPublic);
            _canRefreshImage = FindMethod(providerManager, "CanRefresh", BindingFlags.Instance | BindingFlags.NonPublic);

            var itemImageProvider = embyProviders.GetType("Emby.Providers.Manager.ItemImageProvider");
            _clearImages = FindMethod(itemImageProvider, "ClearImages", BindingFlags.Instance | BindingFlags.NonPublic);

            _isSaverEnabledForItem =
                FindMethod(providerManager, "IsSaverEnabledForItem", BindingFlags.Instance | BindingFlags.NonPublic);

            _afterMetadataRefresh =
                FindMethod(typeof(BaseItem), "AfterMetadataRefresh", BindingFlags.Instance | BindingFlags.Public);

            var fFProbeProvider = embyProviders.GetType("Emby.Providers.MediaInfo.FFProbeProvider");
            _isProbingAllowed =
                FindMethod(fFProbeProvider, "IsProbingAllowed", BindingFlags.Static | BindingFlags.NonPublic);
        }

        /// <summary>The ffprobe helpers of the media encoding assembly.</summary>
        private void ResolveMediaEncodingMethods()
        {
            var mediaEncodingAssembly = Assembly.Load("Emby.Server.MediaEncoding");

            var mediaProbeManager =
                mediaEncodingAssembly.GetType("Emby.Server.MediaEncoding.Probing.MediaProbeManager");
            _runFfProcess =
                FindMethod(mediaProbeManager, "RunFfProcess", BindingFlags.Instance | BindingFlags.NonPublic);

            var encodingHelpers = mediaEncodingAssembly.GetType("Emby.Server.MediaEncoding.Encoder.EncodingHelpers");
            _getInputArgument =
                FindMethod(encodingHelpers, "GetInputArgument", BindingFlags.Static | BindingFlags.Public);

            var probeResultNormalizer =
                mediaEncodingAssembly.GetType("Emby.Server.MediaEncoding.Probing.ProbeResultNormalizer");
            _getMediaInfo =
                FindMethod(probeResultNormalizer, "GetMediaInfo", BindingFlags.Instance | BindingFlags.Public);
        }

        /// <summary>The library structure endpoints the refresh hooks suppress.</summary>
        private void ResolveLibraryStructureMethods()
        {
            var embyApi = Assembly.Load("Emby.Api");
            var libraryStructureService = embyApi.GetType("Emby.Api.Library.LibraryStructureService");

            _addVirtualFolder = libraryStructureService.GetMethod("Post",
                new[] { embyApi.GetType("Emby.Api.Library.AddVirtualFolder") });
            _removeVirtualFolder = libraryStructureService.GetMethod("Any",
                new[] { embyApi.GetType("Emby.Api.Library.RemoveVirtualFolder") });
            _addMediaPath = libraryStructureService.GetMethod("Post",
                new[] { embyApi.GetType("Emby.Api.Library.AddMediaPath") });
            _removeMediaPath = libraryStructureService.GetMethod("Any",
                new[] { embyApi.GetType("Emby.Api.Library.RemoveMediaPath") });
        }

        /// <summary>True when the probe task finished without being cancelled or faulted.</summary>
        private static bool TaskSucceeded(Task task)
        {
            return task != null && !task.IsCanceled && !task.IsFaulted;
        }

        /// <summary>The last non-empty line of the probe output.</summary>
        private static string LastLine(string[] lines)
        {
            return lines[lines.Length - 1].Trim();
        }

        /// <summary>Shortens a text for the error log so a huge blob never lands there.</summary>
        private static string Truncate(string text, int maxLength)
        {
            return text.Length > maxLength ? text.Substring(0, maxLength) : text;
        }

        /// <summary>The chapter repository methods the intro protection hooks into.</summary>
        private void ResolveChapterMethods()
        {
            var embyServerImplementationsAssembly = Assembly.Load("Emby.Server.Implementations");
            var sqliteItemRepository =
                embyServerImplementationsAssembly.GetType("Emby.Server.Implementations.Data.SqliteItemRepository");

            var chapterRepositoryFlags = BindingFlags.Instance | BindingFlags.Public;

            _saveChapters = FindMethod(sqliteItemRepository, "SaveChapters",
                chapterRepositoryFlags, null, ChapterSaveParameters, null);

            _deleteChapters = FindMethod(sqliteItemRepository, "DeleteChapters", chapterRepositoryFlags);
        }

        private void ResolveRefreshOptionsMethod()
        {
            var embyApi = Assembly.Load("Emby.Api");
            var itemRefreshService = embyApi.GetType("Emby.Api.ItemRefreshService");

            _getRefreshOptions =
                FindMethod(itemRefreshService, "GetRefreshOptions", BindingFlags.Instance | BindingFlags.NonPublic);
        }

        /// <summary>Looks a method of an Emby type up by name and visibility.</summary>
        private static MethodInfo FindMethod(Type type, string name, BindingFlags flags)
        {
            return type.GetMethod(name, flags);
        }

        /// <summary>Looks a method of an Emby type up by name, visibility and argument types.</summary>
        private static MethodInfo FindMethod(Type type, string name, BindingFlags flags, Binder binder,
            Type[] argumentTypes, ParameterModifier[] modifiers)
        {
            return type.GetMethod(name, flags, binder, argumentTypes, modifiers);
        }

        protected override void Prepare(bool apply)
        {
            var specs = GetExclusiveSpecs();

            if (apply)
            {
                PatchAll(PatchTracker, specs);
                return;
            }

            foreach (var spec in specs)
            {
                if (spec.Target is null) continue;

                PatchUnpatch(PatchTracker, false, spec.Target, spec.Prefix, spec.Postfix, spec.Transpiler,
                    spec.Finalizer, true);
            }
        }

        private static PatchSpec[] GetExclusiveSpecs()
        {
            return new[]
            {
                new PatchSpec("CanRefreshImage", _canRefreshImage, prefix: nameof(CanRefreshImagePrefix)),
                new PatchSpec("CanRefreshMetadata", _canRefreshMetadata,
                    prefix: nameof(CanRefreshMetadataPrefix), postfix: nameof(CanRefreshMetadataPostfix)),
                new PatchSpec("ClearImages", _clearImages, prefix: nameof(ClearImagesPrefix)),
                new PatchSpec("IsSaverEnabledForItem", _isSaverEnabledForItem,
                    prefix: nameof(IsSaverEnabledForItemPrefix)),
                new PatchSpec("AfterMetadataRefresh", _afterMetadataRefresh,
                    prefix: nameof(AfterMetadataRefreshPrefix)),
                new PatchSpec("AddVirtualFolder", _addVirtualFolder, prefix: nameof(RefreshLibraryPrefix)),
                new PatchSpec("RemoveVirtualFolder", _removeVirtualFolder, prefix: nameof(RefreshLibraryPrefix)),
                new PatchSpec("AddMediaPath", _addMediaPath, prefix: nameof(RefreshLibraryPrefix)),
                new PatchSpec("RemoveMediaPath", _removeMediaPath, prefix: nameof(RefreshLibraryPrefix)),
                new PatchSpec("SaveChapters", _saveChapters, prefix: nameof(SaveChaptersPrefix)),
                new PatchSpec("DeleteChapters", _deleteChapters, prefix: nameof(DeleteChaptersPrefix)),
                new PatchSpec("GetRefreshOptions", _getRefreshOptions, postfix: nameof(GetRefreshOptionsPostfix))
            };
        }

        /// <summary>
        /// The ffprobe hooks are the prerequisite for every exclusive feature. They are
        /// applied as one unit: if a single one of them cannot be installed, the whole mod
        /// is marked unavailable instead of leaving a partially patched Emby behind.
        /// </summary>
        private void PatchFfProbeProcess()
        {
            var specs = new[]
            {
                new PatchSpec("RunFfProcess", _runFfProcess, prefix: nameof(RunFfProcessPrefix),
                    finalizer: nameof(RunFfProcessFinalizer)),
                new PatchSpec("GetInputArgument", _getInputArgument, prefix: nameof(GetInputArgumentPrefix)),
                new PatchSpec("IsProbingAllowed", _isProbingAllowed, prefix: nameof(IsProbingAllowedPrefix)),
                new PatchSpec("GetMediaInfo", _getMediaInfo, postfix: nameof(GetMediaInfoPostfix))
            };

            if (PatchAll(PatchTracker, specs)) return;

            PatchTracker.FallbackPatchApproach = PatchApproach.None;
            PatchManager.MarkUnavailable("the ffprobe hooks could not be installed: " +
                                        PatchTracker.FailureReason);
            Plugin.Instance.Logger.Warn("ExclusiveExtract - unavailable: " + PatchManager.ModFailureReason);
        }

        public static void AllowExtractInstance(BaseItem item)
        {
            if (HasProtectedIntro(item))
            {
                ProtectIntroItem.Value = item.InternalId;
            }

            ExclusiveItem.Value = item.InternalId;
        }

        /// <summary>
        /// True when the episode already carries an intro marker that the protection has to keep.
        /// </summary>
        private static bool HasProtectedIntro(BaseItem item)
        {
            if (IsExclusiveFeatureSelected(ExclusiveControl.NoIntroProtect))
            {
                return false;
            }

            if (item.DateLastRefreshed == DateTimeOffset.MinValue)
            {
                return false;
            }

            return item is Episode && Plugin.ChapterApi.HasIntro(item);
        }

        /// <summary>Reads the result the ffmpeg task produced.</summary>
        private static object ReadResult(Task task)
        {
            return Traverse.Create(task).Property("Result").GetValue();
        }

        /// <summary>Asks the media info API to refresh the alternate versions of an item.</summary>
        private static void QueueAlternateVersionsRefresh(BaseItem item, MetadataRefreshOptions result)
        {
            Plugin.MediaInfoApi.QueueRefreshAlternateVersions(item, result, true);
        }

        /// <summary>The parameter types of Emby's chapter save method.</summary>
        private static readonly Type[] ChapterSaveParameters =
        {
            typeof(long), typeof(bool), typeof(List<ChapterInfo>)
        };

        /// <summary>Keeps the metadata download flag out of the update type.</summary>
        private static ItemUpdateType WithoutMetadataDownload(ItemUpdateType updateType)
        {
            return updateType & ~ItemUpdateType.MetadataDownload;
        }

        /// <summary>Reads back the media info that was stored with the item.</summary>
        private static void RestoreMediaInfo(BaseItem item, IDirectoryService directoryService, bool ignoreFileChange)
        {
            _ = Plugin.MediaInfoApi
                .DeserializeMediaInfo(item, directoryService, "Exclusive Restore",
                    ignoreFileChange).ConfigureAwait(false);
        }

        /// <summary>How long a single ffmpeg run may take before it is aborted.</summary>
        private static int FfProcessTimeoutMs()
        {
            var maxConcurrent = Plugin.Instance.GetPluginOptions().GeneralOptions.MaxConcurrentCount;

            return 60000 * maxConcurrent;
        }

        [HarmonyPrefix]
        private static void RunFfProcessPrefix(ref int timeoutMs)
        {
            if (ExclusiveItem.Value == 0) return;

            try
            {
                timeoutMs = FfProcessTimeoutMs();
            }
            catch (Exception e)
            {
                // This hook runs inside Emby's probe pipeline. A plugin-state read failure
                // (reload/initialization race) must not escape into it: keep Emby's native
                // timeout and let the probe proceed.
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - RunFfProcessPrefix failed: " +
                                               e.GetType().Name + ": " + e.Message);
            }
        }

        [HarmonyPrefix]
        private static bool GetInputArgumentPrefix(ref string input, MediaProtocol protocol,
            ref string __result)
        {
            // Every Emby ffmpeg/ffprobe invocation funnels through this hook, and it reads plugin
            // state and rewrites the input. Anything that can fail during a plugin reload or on
            // malformed input must never escape into Emby's GetInputArgument: log it and let the
            // native logic run with the original input.
            try
            {
                return RewriteInputArgument(ref input, protocol, ref __result);
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - GetInputArgument hook failed, " +
                                               "falling back to the original input: " +
                                               e.GetType().Name + ": " + e.Message);

                return true;
            }
        }

        /// <summary>The input rewrite the prefix applies, wrapped by the fail-safe above.</summary>
        private static bool RewriteInputArgument(ref string input, MediaProtocol protocol,
            ref string __result)
        {
            if (LibraryApi.IsFileShortcut(input))
            {
                var inputPath = input;
                // This hook runs on Emby's synchronous ffprobe path. The mount is resolved on this
                // thread (Task.Run(...).Result additionally occupied a second thread-pool thread per
                // probe) and a recent result for the same .strm is reused.
                // Resolving the mount can reach an unreachable backend and throw (or block until it
                // times out). This prefix runs for every ffmpeg/ffprobe call, so a failure here must
                // never escape into Emby's GetInputArgument: log it and fall back to the original
                // input so Emby's native probing still runs.
                string mountPath = null;
                try
                {
                    mountPath = Plugin.LibraryApi.GetStrmMountPathCached(inputPath);
                }
                catch (Exception e)
                {
                    Plugin.Instance?.Logger?.Warn("ExclusiveExtract - Resolve strm mount path failed, " +
                                                  "falling back to the original input: " +
                                                  e.GetType().Name + ": " + e.Message);
                }

                if (!string.IsNullOrEmpty(mountPath))
                {
                    input = mountPath;
                }
            }

            // Normalize here as well so a mounted .strm URL is encoded exactly once, and an HTTP
            // URL that reaches this method directly (media source path) is safe to pass as one
            // argv. On failure the input keeps its current value and Emby's native path runs.
            try
            {
                input = StrmUrlHelper.Normalize(input);
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - Normalize strm url failed, " +
                                               "falling back to the original input: " +
                                               e.GetType().Name + ": " + e.Message);
            }

            if (protocol == MediaProtocol.Http || CustomFfprobeApi.IsHttpUrl(input))
            {
                __result = string.Format(CultureInfo.InvariantCulture, "\"{0}\"", input);
                return false;
            }

            return true;
        }

        [HarmonyPrefix]
        private static void IsProbingAllowedPrefix(BaseItem item, MetadataRefreshOptions options)
        {
            if (item is Movie || item is Episode)
            {
                ShouldCleanEmbeddedMetadata.Value = true;
            }
        }

        [HarmonyPostfix]
        private static void GetMediaInfoPostfix(ProbeResult data, bool isAudio, string path, MediaProtocol protocol,
            MediaInfo __result)
        {
            try
            {
                if (isAudio) return;

                // GetMediaInfo is an external normalizer; a null result is not something this hook
                // can clean, and dereferencing it here would throw on every movie/episode probe.
                if (__result is null) return;

                if (!ShouldCleanEmbeddedMetadata.Value) return;

                ClearEmbeddedMetadata(__result);
            }
            catch (Exception e)
            {
                // The postfix runs on every probe; its own failure must leave Emby's result as-is.
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - GetMediaInfoPostfix failed: " +
                                               e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>Drops the metadata the ffprobe provider embedded into the result.</summary>
        private static void ClearEmbeddedMetadata(MediaInfo mediaInfo)
        {
            ClearEmbeddedText(mediaInfo);
            ClearEmbeddedCollections(mediaInfo);

            // Only filter when the provider actually produced a stream list. If it is null we
            // leave it null rather than fabricate an empty list, so the original value/semantics
            // are preserved and this hook never throws on it.
            if (mediaInfo.MediaStreams != null)
            {
                mediaInfo.MediaStreams = mediaInfo.MediaStreams
                    .Where(ms => ms.Type != MediaStreamType.EmbeddedImage)
                    .ToList();
            }
        }

        /// <summary>Drops the descriptive fields the provider filled in.</summary>
        private static void ClearEmbeddedText(MediaInfo mediaInfo)
        {
            mediaInfo.Name = null;
            mediaInfo.Overview = null;
            mediaInfo.PremiereDate = null;
            mediaInfo.ProductionYear = null;
            mediaInfo.Album = null;
        }

        /// <summary>Empties the name lists the provider filled in.</summary>
        private static void ClearEmbeddedCollections(MediaInfo mediaInfo)
        {
            var noNames = Array.Empty<string>();

            mediaInfo.Studios = noNames;
            mediaInfo.Tags = noNames;
            mediaInfo.AlbumArtists = noNames;
            mediaInfo.AlbumTags = noNames;
            mediaInfo.Artists = noNames;
            mediaInfo.Genres = noNames;
        }

        [HarmonyFinalizer]
        private static void RunFfProcessFinalizer(Task __result, Exception __exception)
        {
            try
            {
                LogSuspiciousProbeResult(__result);
            }
            catch (Exception e)
            {
                // The plugin diagnostics must never mask Emby's own outcome: log and carry on.
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - RunFfProcessFinalizer failed: " +
                                               e.GetType().Name + ": " + e.Message);
            }

            // J-17: a finalizer that returns normally SWALLOWS the original exception, and a
            // swallowed ffprobe failure leaves Emby with a null/default task instead of its own
            // error. Hand the native exception back so it keeps propagating.
            if (__exception != null) throw __exception;
        }

        /// <summary>
        /// Logs when an exclusive probe "succeeded" with an empty JSON payload while ffprobe
        /// wrote an error tail to stderr - the pattern of a probe run that failed silently.
        /// </summary>
        private static void LogSuspiciousProbeResult(Task __result)
        {
            if (!TaskSucceeded(__result)) return;

            if (ExclusiveItem.Value == 0) return;

            var result = ReadResult(__result);

            if (result == null) return;

            var traverseResult = Traverse.Create(result);
            var standardOutput = traverseResult.Property("StandardOutput").GetValue()?.ToString();
            var standardError = traverseResult.Property("StandardError").GetValue()?.ToString();

            if (standardOutput == null || standardError == null) return;

            var partialOutput = Truncate(standardOutput, 20);

            if (Regex.Replace(partialOutput, @"\s+", "") != "{}") return;

            var lines = standardError.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            if (lines.Length == 0) return;

            var errorMessage = LastLine(lines);

            Plugin.Instance?.Logger?.Error("MediaInfoExtract - FfProbe Error: " + errorMessage);
        }

        [HarmonyPrefix]
        private static bool CanRefreshImagePrefix(IImageProvider provider, BaseItem item, LibraryOptions libraryOptions,
            ImageRefreshOptions refreshOptions, bool ignoreMetadataLock, bool ignoreLibraryOptions, ref bool __result)
        {
            if (IsExclusiveItem(item))
            {
                return true;
            }

            if (!IsMediaItem(item))
            {
                return true;
            }

            if (!(refreshOptions is MetadataRefreshOptions options))
            {
                return true;
            }

            // The context build and the block decision read plugin state and the file system.
            // A reload race must not break Emby's refresh pipeline: fall back to the native
            // decision and leave __result untouched.
            try
            {
                var context = CurrentRefreshContext.Value;

                if (context is null)
                {
                    context = BuildRefreshContext(item, options, libraryOptions);
                    CurrentRefreshContext.Value = context;
                }

                if (context.IsNewItem)
                {
                    return true;
                }

                if (ShouldBlockImageRefresh(provider, item, options))
                {
                    __result = false;
                    return false;
                }

                return true;
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - CanRefreshImagePrefix failed: " +
                                               e.GetType().Name + ": " + e.Message);

                return true;
            }
        }

        /// <summary>Describes the item that is currently being refreshed.</summary>
        private static RefreshContext BuildRefreshContext(BaseItem item, MetadataRefreshOptions options,
            LibraryOptions libraryOptions)
        {
            var context = new RefreshContext
            {
                InternalId = item.InternalId,
                MetadataRefreshOptions = options,
                IsNewItem = item.DateLastRefreshed == DateTimeOffset.MinValue,
                IsScanning = options.MetadataRefreshMode <= MetadataRefreshMode.Default &&
                             options.ImageRefreshMode <= MetadataRefreshMode.Default,
                HasMetadataFetchers = libraryOptions.TypeOptions.Any(t =>
                    t.Type == item.GetType().Name && t.MetadataFetchers.Any())
            };

            if (!context.IsNewItem)
            {
                DescribeExistingItem(context, item, options);
            }

            return context;
        }

        /// <summary>Adds the state of an item that Emby already knows to the refresh context.</summary>
        private static void DescribeExistingItem(RefreshContext context, BaseItem item, MetadataRefreshOptions options)
        {
            if (options.MetadataRefreshMode == MetadataRefreshMode.FullRefresh &&
                options.ImageRefreshMode == MetadataRefreshMode.Default &&
                !options.ReplaceAllMetadata && !options.ReplaceAllImages)
            {
                context.IsPlayback = true;
            }

            if (Plugin.LibraryApi.HasFileChanged(item, options.DirectoryService))
            {
                context.IsFileChanged = true;
            }

            var subtitleChanged = false;

            if (!IsExclusiveFeatureSelected(item.InternalId, ExclusiveControl.IgnoreExtSubChange) &&
                item is Video)
            {
                subtitleChanged = Plugin.SubtitleApi.HasExternalSubtitleChanged(item, options.DirectoryService, false);
            }

            if (subtitleChanged)
            {
                context.IsExternalSubtitleChanged = true;
                options.EnableRemoteContentProbe = true;
            }

            var extractOnChange = !IsExclusiveFeatureSelected(ExclusiveControl.IgnoreFileChange) &&
                                  IsExclusiveFeatureSelected(ExclusiveControl.ExtractOnFileChange) &&
                                  context.IsFileChanged && Plugin.LibraryApi.HasMediaInfo(item);

            if (extractOnChange || IsExclusiveFeatureSelected(ExclusiveControl.CatchAllAllow))
            {
                options.EnableRemoteContentProbe = true;
            }
        }

        /// <summary>True when the poster of the item must survive the refresh.</summary>
        private static bool ShouldBlockImageRefresh(IImageProvider provider, BaseItem item, MetadataRefreshOptions options)
        {
            if (!(provider is IDynamicImageProviderWithLibraryOptions)) return false;

            if (!item.HasImage(ImageType.Primary)) return false;

            return IsExclusiveFeatureSelected(item.InternalId, ExclusiveControl.CatchAllBlock) ||
                   !IsExclusiveFeatureSelected(ExclusiveControl.CatchAllAllow) && !options.ReplaceAllImages;
        }

        [HarmonyPrefix]
        private static bool CanRefreshMetadataPrefix(IMetadataProvider provider, BaseItem item,
            LibraryOptions libraryOptions, bool includeDisabled, bool forceEnableInternetMetadata,
            bool ignoreMetadataLock, ref bool __result, out bool __state)
        {
            __state = false;

            if (IsExclusiveItem(item))
            {
                return true;
            }

            if (!IsFfprobeProvider(item, provider))
            {
                return true;
            }

            // The decision reads plugin options and media info files. A failure (plugin reload,
            // unreadable file) must leave the native refresh decision untouched: clear __state so
            // the postfix skips, and run the original method.
            try
            {
                var context = CurrentRefreshContext.Value;

                if (context is null || context.InternalId != item.InternalId)
                {
                    return true;
                }

                __state = true;

                if (context.IsNewItem)
                {
                    __result = false;
                    return false;
                }

                var refreshOptions = context.MetadataRefreshOptions;

                if (ShouldExtractMetadata(context))
                {
                    return true;
                }

                if (context.IsScanning ||
                    !IsExclusiveFeatureSelected(ExclusiveControl.CatchAllAllow) && refreshOptions.SearchResult != null)
                {
                    __result = false;
                    return false;
                }

                if (!IsExclusiveFeatureSelected(item.InternalId, ExclusiveControl.CatchAllBlock) && !item.IsShortcut &&
                    refreshOptions.ReplaceAllImages)
                {
                    return true;
                }

                if (!IsExclusiveFeatureSelected(ExclusiveControl.CatchAllAllow) && Plugin.LibraryApi.HasMediaInfo(item))
                {
                    __result = false;
                    return false;
                }

                if (IsExclusiveFeatureSelected(ExclusiveControl.CatchAllAllow) ||
                    !IsExclusiveFeatureSelected(item.InternalId, ExclusiveControl.CatchAllBlock) && !item.IsShortcut)
                {
                    return true;
                }

                if (IsExclusiveFeatureSelected(item.InternalId, ExclusiveControl.CatchAllBlock) && !context.IsPlayback)
                {
                    return false;
                }

                return true;
            }
            catch (Exception e)
            {
                __state = false;

                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - CanRefreshMetadataPrefix failed: " +
                                               e.GetType().Name + ": " + e.Message);

                return true;
            }
        }

        /// <summary>True while the plugin drives the refresh of this item itself.</summary>
        private static bool IsExclusiveItem(BaseItem item)
        {
            return ExclusiveItem.Value != 0 && ExclusiveItem.Value == item.InternalId;
        }

        /// <summary>True for the video and audio items the exclusive extract works on.</summary>
        private static bool IsMediaItem(BaseItem item)
        {
            if (item.Parent is null && item.ExtraType is null) return false;

            return item is Video || item is Audio;
        }

        /// <summary>True for the ffprobe provider of a media item.</summary>
        private static bool IsFfprobeProvider(BaseItem item, IMetadataProvider provider)
        {
            if (item.Parent is null && item.ExtraType is null) return false;

            return provider is IPreRefreshProvider && provider.Name == "ffprobe";
        }

        /// <summary>True when the ffprobe run of this item may replace the stored media info.</summary>
        private static bool ShouldExtractMetadata(RefreshContext context)
        {
            var fileChanged = !IsExclusiveFeatureSelected(ExclusiveControl.IgnoreFileChange) && context.IsFileChanged;

            return fileChanged || IsExclusiveFeatureSelected(ExclusiveControl.ExtractAlternative);
        }

        [HarmonyPostfix]
        private static void CanRefreshMetadataPostfix(IMetadataProvider provider, BaseItem item,
            LibraryOptions libraryOptions, bool includeDisabled, bool forceEnableInternetMetadata,
            bool ignoreMetadataLock, ref bool __result, bool __state)
        {
            if (!__state) return;

            try
            {
                var context = CurrentRefreshContext.Value;
                var isPersistInScope = !IsExclusiveFeatureSelected(ExclusiveControl.NoPersistIntegration) && item is Video;
                context.IsPersistInScope = isPersistInScope;

                if (__result)
                {
                    ProtectExistingIntro(context, item);

                    if (isPersistInScope)
                    {
                        context.MediaInfoUpdated = true;
                    }
                }
                else if (context.IsExternalSubtitleChanged)
                {
                    var refreshOptions = context.MetadataRefreshOptions;
                    _ = Plugin.SubtitleApi.UpdateExternalSubtitles(item, refreshOptions, false, isPersistInScope)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                // A patch exception must never escape into Emby's metadata refresh pipeline.
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - CanRefreshMetadataPostfix failed: " + e.Message);
            }
        }

        /// <summary>Keeps the poster of the item when the refresh would clear it.</summary>
        private static void ProtectExistingIntro(RefreshContext context, BaseItem item)
        {
            var keepExistingMarkers = IsExclusiveFeatureSelected(ExclusiveControl.IgnoreFileChange) ||
                                      !context.IsFileChanged;

            if (!IsExclusiveFeatureSelected(ExclusiveControl.NoIntroProtect) && keepExistingMarkers &&
                item is Episode && Plugin.ChapterApi.HasIntro(item))
            {
                ProtectIntroItem.Value = item.InternalId;
            }
        }

        [HarmonyPrefix]
        private static void ClearImagesPrefix(BaseItem item, ref ImageType[] imageTypesToClear, int numBackdropToKeep)
        {
            try
            {
                if (!item.HasImage(ImageType.Primary) || !imageTypesToClear.Contains(ImageType.Primary))
                {
                    return;
                }

                imageTypesToClear = imageTypesToClear.Where(i => i != ImageType.Primary).ToArray();
            }
            catch (Exception e)
            {
                // Keep the caller's array untouched; the native clear runs as-is.
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - ClearImagesPrefix failed: " +
                                               e.GetType().Name + ": " + e.Message);
            }
        }

        [HarmonyPrefix]
        private static void IsSaverEnabledForItemPrefix(IMetadataSaver saver, BaseItem item,
            LibraryOptions libraryOptions, ref ItemUpdateType updateType, bool includeDisabled, ref bool __result)
        {
            if ((updateType & ItemUpdateType.MetadataDownload) == 0) return;

            try
            {
                if (IsExclusiveItem(item))
                {
                    updateType &= ~ItemUpdateType.MetadataDownload;
                }

                var context = CurrentRefreshContext.Value;

                if (context is null || context.InternalId != item.InternalId)
                {
                    return;
                }

                if (!context.IsNewItem && context.IsScanning)
                {
                    updateType = WithoutMetadataDownload(updateType);
                }
                else if (!IsExclusiveFeatureSelected(ExclusiveControl.NoNfoSaverOptimization) &&
                         !context.HasMetadataFetchers)
                {
                    updateType &= ~ItemUpdateType.MetadataDownload;
                }
            }
            catch (Exception e)
            {
                // Leave the update type unchanged; the saver behaves natively.
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - IsSaverEnabledForItemPrefix failed: " +
                                               e.GetType().Name + ": " + e.Message);
            }
        }

        [HarmonyPrefix]
        private static void AfterMetadataRefreshPrefix(BaseItem __instance)
        {
            try
            {
                var context = CurrentRefreshContext.Value;

                if (context != null && context.InternalId == __instance.InternalId)
                {
                    SyncMediaInfoAfterRefresh(context, __instance);
                }
            }
            catch (Exception e)
            {
                // A patch exception must never escape into Emby's metadata refresh pipeline.
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - AfterMetadataRefreshPrefix failed: " + e.Message);
            }
            finally
            {
                // Always clear the per-refresh context so a patch failure cannot leak it into the
                // next item's refresh.
                CurrentRefreshContext.Value = null;
            }
        }

        /// <summary>Writes or removes the media info file after a refresh of the item.</summary>
        private static void SyncMediaInfoAfterRefresh(RefreshContext context, BaseItem item)
        {
            var refreshOptions = context.MetadataRefreshOptions;
            var directoryService = refreshOptions.DirectoryService;

            if (context.IsFileChanged)
            {
                Plugin.LibraryApi.UpdateDateModifiedLastSaved(item, directoryService);
            }

            if (!context.IsPersistInScope) return;

            var ignoreFileChange = IsExclusiveFeatureSelected(ExclusiveControl.IgnoreFileChange);

            if (context.MediaInfoUpdated)
            {
                WriteMediaInfoAfterUpdate(context, item, refreshOptions, directoryService, ignoreFileChange);
            }
            else if (!context.IsNewItem && context.IsScanning)
            {
                RestoreMediaInfoAfterScan(context, item, directoryService, ignoreFileChange);
            }
        }

        private static void WriteMediaInfoAfterUpdate(RefreshContext context, BaseItem item,
            MetadataRefreshOptions refreshOptions, IDirectoryService directoryService, bool ignoreFileChange)
        {
            if (item.IsShortcut && !refreshOptions.EnableRemoteContentProbe)
            {
                if (!context.IsFileChanged)
                {
                    _ = Plugin.MediaInfoApi.DeserializeMediaInfo(item, directoryService,
                        "Exclusive Restore", true).ConfigureAwait(false);
                }
                else if (!ignoreFileChange)
                {
                    Plugin.MediaInfoApi.DeleteMediaInfoJson(item, directoryService,
                        "Exclusive Delete on Change");
                }

                return;
            }

            _ = Plugin.MediaInfoApi.SerializeMediaInfo(item.InternalId, directoryService, true,
                "Exclusive Overwrite").ConfigureAwait(false);
        }

        private static void RestoreMediaInfoAfterScan(RefreshContext context, BaseItem item,
            IDirectoryService directoryService, bool ignoreFileChange)
        {
            if (!Plugin.LibraryApi.HasMediaInfo(item))
            {
                RestoreMediaInfo(item, directoryService, ignoreFileChange);
            }
            else if (!context.IsFileChanged)
            {
                _ = Plugin.MediaInfoApi.SerializeMediaInfo(item.InternalId, directoryService, false,
                    "Exclusive Non-existent").ConfigureAwait(false);
            }
        }

        [HarmonyPrefix]
        private static void RefreshLibraryPrefix(IReturnVoid request)
        {
            try
            {
                var property = request?.GetType()
                    .GetProperty("RefreshLibrary", BindingFlags.Instance | BindingFlags.Public);
                property?.SetValue(request, false);
            }
            catch (Exception e)
            {
                // A patch exception must never escape into Emby's refresh call.
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - RefreshLibraryPrefix failed: " + e.Message);
            }
        }

        [HarmonyPrefix]
        private static bool SaveChaptersPrefix(long itemId, bool clearExtractionFailureResult,
            List<ChapterInfo> chapters)
        {
            // A failure here must not block Emby's chapter write: fall back to letting it run.
            try
            {
                return !HasProtectedIntro(itemId);
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - SaveChaptersPrefix failed: " +
                                               e.GetType().Name + ": " + e.Message);

                return true;
            }
        }

        [HarmonyPrefix]
        private static bool DeleteChaptersPrefix(long itemId, MarkerType[] markerTypes)
        {
            // A failure here must not block Emby's chapter delete: fall back to letting it run.
            try
            {
                return !HasProtectedIntro(itemId);
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - DeleteChaptersPrefix failed: " +
                                               e.GetType().Name + ": " + e.Message);

                return true;
            }
        }

        /// <summary>True while the intro markers of the item must not be touched.</summary>
        private static bool HasProtectedIntro(long itemId)
        {
            return ProtectIntroItem.Value != 0 && ProtectIntroItem.Value == itemId;
        }

        [HarmonyPostfix]
        private static void GetRefreshOptionsPostfix(IReturnVoid request, MetadataRefreshOptions __result)
        {
            // Resolving the item and queueing the alternate-version refresh touches Emby's
            // library manager and plugin state. A failure must not break Emby's refresh
            // endpoint: the native result is already built and is returned unchanged.
            try
            {
                var id = Traverse.Create(request).Property("Id").GetValue<string>();
                if (string.IsNullOrEmpty(id)) return;

                var item = BaseItem.LibraryManager.GetItemById(id);

                QueueAlternateVersionsRefresh(item, __result);
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Debug("ExclusiveExtract - GetRefreshOptionsPostfix failed: " +
                                               e.GetType().Name + ": " + e.Message);
            }
        }
    }
}
