using HarmonyLib;
using MediaBrowser.Model.Logging;
using StrmAssistant.Common;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace StrmAssistant.Mod
{
    /// <summary>
    /// One patch point: the Emby method plus the names of the patch methods to attach to it.
    /// </summary>
    public class PatchSpec
    {
        public PatchSpec(string name, MethodBase target, string prefix = null, string postfix = null,
            string transpiler = null, string finalizer = null)
        {
            Name = name;
            Target = target;
            Prefix = prefix;
            Postfix = postfix;
            Transpiler = transpiler;
            Finalizer = finalizer;
        }

        public string Name { get; }

        public MethodBase Target { get; }

        public string Prefix { get; }

        public string Postfix { get; }

        public string Transpiler { get; }

        public string Finalizer { get; }
    }

    public static class PatchManager
    {
        public static Harmony HarmonyMod;

        // Trackers are added from the constructor of each patch group (which can run on an
        // options-save thread) and enumerated by IsModSuccess()/GetPatchFailureSummary() while
        // the settings page renders. A ConcurrentBag keeps that Add-vs-enumerate race safe.
        public static readonly ConcurrentBag<PatchTracker> PatchTrackerList = new ConcurrentBag<PatchTracker>();

        public static ExclusiveExtract ExclusiveExtract;
        public static DeepDelete DeepDelete;
        public static UnlockMultiVersionLimit UnlockMultiVersionLimit;

        /// <summary>
        /// Lets Emby's marker pipeline treat .strm episodes inside the IntroSkip scope as intro
        /// detection candidates; independent of the exclusive-extract ffprobe hooks.
        /// </summary>
        public static IntroDetectionForShortcut IntroDetectionForShortcut;

        /// <summary>
        /// False when Harmony is loaded but cannot actually install detours on this runtime
        /// (or when the mandatory ffprobe patches could not be applied). Every exclusive
        /// feature is then reported as unavailable instead of silently doing nothing.
        /// </summary>
        public static bool IsModOperational { get; private set; } = true;

        /// <summary>
        /// Human readable reason why <see cref="IsModOperational"/> is false.
        /// </summary>
        public static string ModFailureReason { get; private set; } = string.Empty;

        private static readonly ConcurrentDictionary<Tuple<Type, string>, HarmonyMethod> HarmonyMethodCache =
            new ConcurrentDictionary<Tuple<Type, string>, HarmonyMethod>();
        private static readonly ConcurrentDictionary<Tuple<Type, string>, MethodInfo> MethodInfoCache =
            new ConcurrentDictionary<Tuple<Type, string>, MethodInfo>();

        private static ILogger Logger => Plugin.Instance?.Logger;

        public static void Initialize()
        {
            try
            {
                HarmonyMod = new Harmony("emby.mod");
            }
            catch (Exception e)
            {
                HarmonyMod = null;
                MarkUnavailable("Harmony initialisation failed: " + e.Message);
                Logger?.Warn("Harmony Init Failed: " + Describe(e));
                LoggerDebug(e);
            }

            if (HarmonyMod is null) return;

            LogHarmonyIdentity();

            // HarmonySelfTest() records the precise failure reason (engine unavailable vs. the
            // detour silently having no effect) before returning false.
            if (!HarmonySelfTest()) return;

            // Applied before ExclusiveExtract on purpose: this hook does not depend on the
            // exclusive-extract ffprobe patches, so it must survive their failure.
            IntroDetectionForShortcut = new IntroDetectionForShortcut();
            ExclusiveExtract = new ExclusiveExtract();

            Logger?.Debug("Optional patches prepared");

            DeepDelete = new DeepDelete();
            UnlockMultiVersionLimit = new UnlockMultiVersionLimit();
        }

        public static bool IsPatched(MethodBase methodInfo, Type type)
        {
            if (methodInfo is null || HarmonyMod is null) return false;

            var patchedMethods = Harmony.GetAllPatchedMethods();
            if (!patchedMethods.Contains(methodInfo)) return false;
            var patchInfo = Harmony.GetPatchInfo(methodInfo);

            if (patchInfo is null) return false;

            var ownedByThisMod = patchInfo.Prefixes
                .Concat(patchInfo.Postfixes)
                .Concat(patchInfo.Transpilers)
                .Concat(patchInfo.Finalizers);

            return ownedByThisMod.Any(p => p.owner == HarmonyMod.Id && p.PatchMethod.DeclaringType == type);
        }

        /// <summary>
        /// Removes every patch of this mod from the target method, whichever kind it is.
        /// </summary>
        private static void UnpatchAll(MethodBase targetMethod, Type patchType, string prefix, string postfix,
            string transpiler, string finalizer)
        {
            var prefixInfo = GetMethodInfo(patchType, prefix);
            var postfixInfo = GetMethodInfo(patchType, postfix);
            var transpilerInfo = GetMethodInfo(patchType, transpiler);
            var finalizerInfo = GetMethodInfo(patchType, finalizer);

            if (prefixInfo != null) HarmonyMod.Unpatch(targetMethod, prefixInfo);
            if (postfixInfo != null) HarmonyMod.Unpatch(targetMethod, postfixInfo);
            if (transpilerInfo != null) HarmonyMod.Unpatch(targetMethod, transpilerInfo);
            if (finalizerInfo != null) HarmonyMod.Unpatch(targetMethod, finalizerInfo);
        }

        /// <summary>The four patch methods a single patch group consists of.</summary>
        private readonly struct PatchMethods
        {
            internal PatchMethods(HarmonyMethod prefix, HarmonyMethod postfix, HarmonyMethod transpiler,
                HarmonyMethod finalizer)
            {
                Prefix = prefix;
                Postfix = postfix;
                Transpiler = transpiler;
                Finalizer = finalizer;
            }

            internal HarmonyMethod Prefix { get; }

            internal HarmonyMethod Postfix { get; }

            internal HarmonyMethod Transpiler { get; }

            internal HarmonyMethod Finalizer { get; }
        }

        private static PatchMethods GetPatchMethods(Type patchType, string prefix, string postfix,
            string transpiler, string finalizer)
        {
            return new PatchMethods(
                GetHarmonyMethod(patchType, prefix),
                GetHarmonyMethod(patchType, postfix),
                GetHarmonyMethod(patchType, transpiler),
                GetHarmonyMethod(patchType, finalizer));
        }

        public static bool IsModSuccess()
        {
            return ModAvailability.IsModSuccess(IsModOperational, GetPatchGroupStatuses());
        }

        /// <summary>
        /// Names and reasons of the patch groups that are not running on their default approach,
        /// so the settings page can show exactly which patch failed (J-10). Empty when healthy.
        /// </summary>
        public static string GetPatchFailureSummary()
        {
            return ModAvailability.SummarizeFailures(GetPatchGroupStatuses());
        }

        private static IEnumerable<PatchGroupStatus> GetPatchGroupStatuses()
        {
            return PatchTrackerList.Select(p =>
                new PatchGroupStatus(p.PatchType.Name, p.IsSupported, p.IsAvailable, p.FailureReason));
        }

        public static void MarkUnavailable(string reason)
        {
            IsModOperational = false;
            ModFailureReason = reason;
        }

        /// <summary>
        /// Applies a set of patches atomically. If one of them fails, the ones that were
        /// already installed in this call are removed again and the tracker is marked as
        /// unsupported, so Emby keeps its own implementation instead of running half a mod.
        /// </summary>
        public static bool PatchAll(PatchTracker tracker, IReadOnlyList<PatchSpec> specs)
        {
            var applied = new List<PatchSpec>();
            var failed = new List<string>();

            foreach (var spec in specs)
            {
                if (spec.Target is null)
                {
                    failed.Add(spec.Name);
                    continue;
                }

                var patched = PatchUnpatch(tracker, true, spec.Target, spec.Prefix, spec.Postfix, spec.Transpiler,
                    spec.Finalizer, true);

                if (patched && !IsPatched(spec.Target, tracker.PatchType))
                {
                    // Harmony accepted the patch but does not list it as applied: treat it as
                    // failed instead of assuming the exclusive feature is running.
                    Logger?.Warn($"{tracker.PatchType.Name} Patch Failed: {spec.Name} is not registered as patched");
                    patched = false;
                }

                if (patched)
                {
                    applied.Add(spec);
                }
                else
                {
                    failed.Add(spec.Name);
                }
            }

            if (failed.Count == 0) return true;

            var appliedCount = applied.Count;

            for (var index = appliedCount; index > 0; index--)
            {
                var spec = applied[index - 1];

                PatchUnpatch(tracker, false, spec.Target, spec.Prefix, spec.Postfix, spec.Transpiler, spec.Finalizer,
                    true);
            }

            tracker.FallbackPatchApproach = PatchApproach.None;
            tracker.FailureReason = string.Join(", ", failed);

            Logger?.Warn(string.Format(
                "{0} Patch Failed: {1}/{2} target(s) failed ({3}); rolled back {4} applied patch(es)",
                tracker.PatchType.Name, failed.Count, specs.Count, string.Join(", ", failed), applied.Count));

            return false;
        }

        public static bool PatchUnpatch(PatchTracker tracker, bool apply, MethodBase targetMethod, string prefix = null,
            string postfix = null, string transpiler = null, string finalizer = null, bool suppress = false)
        {
            if (targetMethod is null)
            {
                Logger?.Warn($"{tracker.PatchType.Name} Init Failed: Unknown");
                tracker.FallbackPatchApproach = PatchApproach.None;
                return false;
            }

            if (HarmonyMod is null)
            {
                tracker.FallbackPatchApproach = PatchApproach.None;
                return false;
            }

            var action = apply ? "Patch" : "Unpatch";

            try
            {
                var methods = GetPatchMethods(tracker.PatchType, prefix, postfix, transpiler, finalizer);
                var prefixMethod = methods.Prefix;
                var postfixMethod = methods.Postfix;
                var transpilerMethod = methods.Transpiler;
                var finalizerMethod = methods.Finalizer;


                if (apply)
                {
                    if (prefixMethod is null && postfixMethod is null && transpilerMethod is null &&
                        finalizerMethod is null)
                    {
                        Logger?.Warn(
                            $"{tracker.PatchType.Name} Init Failed: no patch method found for {targetMethod.Name}");
                        tracker.FallbackPatchApproach = PatchApproach.None;
                        tracker.FailureReason = targetMethod.Name + ": patch method not found";

                        return false;
                    }

                    if (!IsPatched(targetMethod, tracker.PatchType))
                    {
                        // HarmonyX 2.16 marks the legacy four-HarmonyMethod overload obsolete;
                        // the current overload takes an extra ILManipulator (null here).
                        HarmonyMod.Patch(targetMethod, prefixMethod, postfixMethod, transpilerMethod,
                            finalizerMethod, null);
                    }
                }
                else
                {
                    UnpatchAll(targetMethod, tracker.PatchType, prefix, postfix, transpiler, finalizer);
                }

                if (!suppress && Plugin.Instance.DebugMode)
                {
                    Logger?.Debug(
                        $"{action} {(targetMethod.DeclaringType != null ? targetMethod.DeclaringType.Name + "." : string.Empty)}{targetMethod.Name} for {tracker.PatchType.Name} Success");
                }

                return true;
            }
            catch (Exception he)
            {
                // Always log why a patch failed: a swallowed exception is what makes a
                // half-working mod look like a working one in the field.
                Logger?.Warn(
                    $"{action} {targetMethod.Name} for {tracker.PatchType.Name} Failed: {Describe(he)}");
                LoggerDebug(he);
                tracker.FallbackPatchApproach = PatchApproach.Reflection;
                tracker.FailureReason = targetMethod.Name + ": " + Describe(he);
            }

            return false;
        }

        private static void LogHarmonyIdentity()
        {
            try
            {
                var harmonyAssembly = typeof(Harmony).Assembly;
                var location = string.IsNullOrEmpty(harmonyAssembly.Location)
                    ? "<loaded from bytes>"
                    : harmonyAssembly.Location;

                Logger?.Info(string.Format("Harmony {0} loaded from {1} (runtime {2}, {3})",
                    harmonyAssembly.GetName().FullName, location,
                    RuntimeInformation.FrameworkDescription, RuntimeInformation.ProcessArchitecture));

                // A duplicate 0Harmony or MonoMod assembly is the root cause of the
                // "CecilILGenerator violates ILGeneratorProxy[TTarget]" type-identity error.
                // Log every related assembly that is already loaded so a production log shows
                // immediately whether more than one copy is in play.
                var relatedNames = new[]
                {
                    "0Harmony", "MonoMod.Core", "MonoMod.Utils", "MonoMod.RuntimeDetour",
                    "MonoMod.Backports", "MonoMod.ILHelpers", "MonoMod.Iced", "Mono.Cecil"
                };

                var loaded = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => relatedNames.Contains(a.GetName().Name, StringComparer.OrdinalIgnoreCase))
                    .ToList();

                foreach (var group in loaded.GroupBy(a => a.GetName().Name, StringComparer.OrdinalIgnoreCase))
                {
                    var copies = group.Select(a => string.IsNullOrEmpty(a.Location) ? "<loaded from bytes>" : a.Location)
                        .ToList();

                    Logger?.Info(string.Format("{0}: {1} -> {2}", group.Key,
                        string.Join(", ", group.Select(a => a.GetName().FullName)),
                        string.Join("; ", copies)));

                    if (group.Count() > 1)
                    {
                        Logger?.Warn(string.Format("Multiple {0} assemblies are loaded: {1}",
                            group.Key, string.Join("; ", copies)));
                    }
                }
            }
            catch (Exception e)
            {
                LoggerDebug(e);
            }
        }

        /// <summary>
        /// Patches a private method of this class and verifies that the detour is effective.
        /// Harmony can load fine and still be unable to install detours (for example on an
        /// architecture its bundled MonoMod does not support); without this check every
        /// single patch would fail later with a much less obvious message.
        /// </summary>
        private static bool HarmonySelfTest()
        {
            var target = AccessTools.Method(typeof(PatchManager), nameof(SelfTestTarget));
            var postfix = AccessTools.Method(typeof(PatchManager), nameof(SelfTestPostfix));

            if (target is null || postfix is null)
            {
                // This is a coding error, not a runtime limitation; still fail closed.
                MarkUnavailable("the Harmony self-test target methods could not be found");
                Logger?.Warn("Harmony self-test failed: target or postfix method not found");

                return false;
            }

            try
            {
                HarmonyMod.Patch(target, null, new HarmonyMethod(postfix), null, null, null);
            }
            catch (Exception e)
            {
                // The detour engine itself refused to build/install the trampoline. This is the
                // "engine unavailable" case (unsupported architecture, hardened runtime, a
                // MonoMod type-identity conflict, ...), not a single Emby target failing.
                var reason = "the Harmony detour engine could not install a patch on this runtime (" +
                             Describe(e) + ")";
                MarkUnavailable(reason);
                Logger?.Warn("Harmony self-test failed: detour engine unavailable - " + Describe(e));
                LoggerDebug(e);

                return false;
            }

            var effect = SelfTestTarget();

            bool registered;
            try
            {
                registered = IsPatched(target, typeof(PatchManager));
            }
            catch
            {
                // expected: diagnostics only; the detour effect above is what decides.
                registered = false;
            }

            try
            {
                HarmonyMod.Unpatch(target, postfix);
            }
            catch (Exception e)
            {
                var reason = "the Harmony detour engine could not remove its self-test patch (" +
                             Describe(e) + ")";
                MarkUnavailable(reason);
                Logger?.Warn("Harmony self-test failed: detour engine cannot unpatch - " + Describe(e));
                LoggerDebug(e);

                return false;
            }

            var restored = SelfTestTarget();

            if (effect != 2)
            {
                // Harmony accepted the patch (and may even list it) but the detour is a no-op.
                // The classic causes are a MonoMod type-identity conflict or a runtime the
                // engine does not really support.
                var reason = "the Harmony detour engine installed a patch but it had no effect " +
                             $"(registered={registered}, expected 2, got {effect})";
                MarkUnavailable(reason);
                Logger?.Warn("Harmony self-test failed: patch installed but had no effect " +
                             $"(registered={registered}, expected 2, got {effect})");

                return false;
            }

            if (restored != 1)
            {
                var reason = "the Harmony detour engine could not restore the original method " +
                             $"(expected 1, got {restored})";
                MarkUnavailable(reason);
                Logger?.Warn("Harmony self-test failed: unpatch had no effect " +
                             $"(expected 1, got {restored})");

                return false;
            }

            Logger?.Info("Harmony self-test passed: detour was applied, observed and removed");

            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SelfTestTarget()
        {
            return 1;
        }

        // Must be a postfix: a void prefix that only assigns __result does not change the
        // result, because the original method still runs and overwrites __result. That made
        // the old self-test report "installed but had no effect" on every platform.
        private static void SelfTestPostfix(ref int __result)
        {
            __result = 2;
        }

        private static string Describe(Exception e)
        {
            var inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
            var message = inner.Message ?? string.Empty;

            return inner.GetType().Name + (message.Length > 0 ? ": " + message : string.Empty);
        }

        private static void LoggerDebug(Exception e)
        {
            if (Plugin.Instance == null) return;

            Logger?.Debug(e.Message + Environment.NewLine + e.StackTrace);

            if (e.InnerException != null)
            {
                Logger?.Debug(e.InnerException.Message + Environment.NewLine +
                              e.InnerException.StackTrace);
            }
        }

        private static HarmonyMethod GetHarmonyMethod(Type patchType, string patchMethod)
        {
            if (string.IsNullOrEmpty(patchMethod)) return null;

            var key = Tuple.Create(patchType, patchMethod);

            if (HarmonyMethodCache.TryGetValue(key, out var cached)) return cached;

            var methodInfo = GetMethodInfo(patchType, patchMethod);

            if (methodInfo is null)
            {
                // A missing patch method used to surface as an ArgumentNullException from
                // ConcurrentDictionary.GetOrAdd, which hid the real problem.
                Logger?.Warn($"Patch method not found: {patchType.Name}.{patchMethod}");

                return null;
            }

            var harmonyMethod = new HarmonyMethod(methodInfo);
            HarmonyMethodCache[key] = harmonyMethod;

            return harmonyMethod;
        }

        private static MethodInfo GetMethodInfo(Type patchType, string patchMethod)
        {
            if (string.IsNullOrEmpty(patchMethod)) return null;

            var key = Tuple.Create(patchType, patchMethod);

            if (MethodInfoCache.TryGetValue(key, out var cached)) return cached;

            var methodInfo = AccessTools.Method(patchType, patchMethod);

            if (methodInfo is null)
            {
                Logger?.Warn($"Patch method not found: {patchType.Name}.{patchMethod}");

                return null;
            }

            MethodInfoCache[key] = methodInfo;

            return methodInfo;
        }
    }
}
