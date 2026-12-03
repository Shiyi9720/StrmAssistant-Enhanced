using StrmAssistant.Common;
using System.Collections.Generic;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// P1-3: an optional patch rolling back must only disable that one feature, never the whole
    /// mod, and must never make an enabled feature look unavailable (which would rewrite the
    /// user's config to "off"). The verification project cannot link Mod/ (it depends on
    /// HarmonyLib + Emby), so the fix routes every gating decision through the pure
    /// ModAvailability policy in Common/ — the same source the plugin compiles. These cases pin
    /// that policy against exactly the required behaviours.
    /// </summary>
    internal static class ModAvailabilityTests
    {
        // The consumer decision used by Plugin.OnOptionsSaved: turn a feature off only when the
        // feature is enabled AND it is (engine-aware) unavailable. Mirrors the production guard
        // `if (!IsXxxSupported && options...Xxx) options...Xxx = false;`.
        private static bool ShouldTurnOff(bool featureEnabled, bool engineOperational, bool groupAvailable)
        {
            return featureEnabled && !ModAvailability.IsFeatureAvailable(engineOperational, groupAvailable);
        }

        public static void Run(TestRunner runner)
        {
            FeatureAvailability(runner);
            CosmeticPatchFailureIsIsolated(runner);
            EngineFailureAffectsEverything(runner);
            SuccessPathIsUnchanged(runner);
            ReasonResolution(runner);
            ModSuccessAndSummary(runner);
        }

        private static void FeatureAvailability(TestRunner runner)
        {
            runner.Section("P1-3. Feature availability = engine operational AND own group available");

            runner.Check("engine up + group available -> available",
                ModAvailability.IsFeatureAvailable(true, true));
            runner.Check("engine up + group rolled back -> unavailable",
                !ModAvailability.IsFeatureAvailable(true, false));
            runner.Check("engine down + group available -> unavailable",
                !ModAvailability.IsFeatureAvailable(false, true));
            runner.Check("engine down + group rolled back -> unavailable",
                !ModAvailability.IsFeatureAvailable(false, false));
        }

        private static void CosmeticPatchFailureIsIsolated(TestRunner runner)
        {
            runner.Section("P1-3. One optional (cosmetic) patch fails: only it is unavailable");

            // BeautifyMissingMetadata rolled back; ExclusiveExtract / DeepDelete still on their
            // default approach; engine operational.
            var groups = new List<PatchGroupStatus>
            {
                new PatchGroupStatus("ExclusiveExtract", true, true, ""),
                new PatchGroupStatus("DeepDelete", true, true, ""),
                new PatchGroupStatus("BeautifyMissingMetadata", true, false,
                    "GetMainExpression could not be located")
            };

            const bool engineOperational = true;

            var exclusiveAvailable = groups.Find(g => g.Name == "ExclusiveExtract").IsAvailable;
            var deepDeleteAvailable = groups.Find(g => g.Name == "DeepDelete").IsAvailable;

            runner.Check("ExclusiveExtract feature still available",
                ModAvailability.IsFeatureAvailable(engineOperational, exclusiveAvailable));
            runner.Check("DeepDelete feature still available",
                ModAvailability.IsFeatureAvailable(engineOperational, deepDeleteAvailable));

            // Config is NOT silently rewritten to off for either feature.
            runner.Check("ExclusiveExtract enabled state is preserved (not turned off)",
                !ShouldTurnOff(true, engineOperational, exclusiveAvailable));
            runner.Check("DeepDelete enabled state is preserved (not turned off)",
                !ShouldTurnOff(true, engineOperational, deepDeleteAvailable));

            // But the failed cosmetic group itself is correctly reported unavailable.
            runner.Check("the failed cosmetic group is unavailable",
                !groups.Find(g => g.Name == "BeautifyMissingMetadata").IsAvailable);

            // Overall mod success is false (a patch did fail) — the observability signal.
            runner.Check("IsModSuccess reports the failure",
                !ModAvailability.IsModSuccess(engineOperational, groups));

            // ...and the summary names exactly the failing group and its reason.
            runner.EqualString("failure summary names only the cosmetic patch",
                "BeautifyMissingMetadata: GetMainExpression could not be located",
                ModAvailability.SummarizeFailures(groups));
        }

        private static void EngineFailureAffectsEverything(TestRunner runner)
        {
            runner.Section("P1-3. Engine unavailable: every feature is unavailable");

            var groups = new List<PatchGroupStatus>
            {
                new PatchGroupStatus("ExclusiveExtract", true, true, ""),
                new PatchGroupStatus("DeepDelete", true, true, "")
            };

            const bool engineOperational = false;

            runner.Check("ExclusiveExtract unavailable when engine down",
                !ModAvailability.IsFeatureAvailable(engineOperational, true));
            runner.Check("DeepDelete unavailable when engine down",
                !ModAvailability.IsFeatureAvailable(engineOperational, true));

            // The consumers DO turn the features off in this case (correct).
            runner.Check("ExclusiveExtract turned off when engine down",
                ShouldTurnOff(true, engineOperational, true));
            runner.Check("DeepDelete turned off when engine down",
                ShouldTurnOff(true, engineOperational, true));

            runner.Check("IsModSuccess is false when engine down even if all groups look ok",
                !ModAvailability.IsModSuccess(engineOperational, groups));
        }

        private static void SuccessPathIsUnchanged(TestRunner runner)
        {
            runner.Section("P1-3. Success path: everything available, nothing changes");

            var groups = new List<PatchGroupStatus>
            {
                new PatchGroupStatus("ExclusiveExtract", true, true, ""),
                new PatchGroupStatus("DeepDelete", true, true, ""),
                new PatchGroupStatus("BeautifyMissingMetadata", true, true, "")
            };

            runner.Check("all features available",
                ModAvailability.IsFeatureAvailable(true, groups.Find(g => g.Name == "ExclusiveExtract").IsAvailable));
            runner.Check("no feature turned off",
                !ShouldTurnOff(true, true, true));
            runner.Check("IsModSuccess is true",
                ModAvailability.IsModSuccess(true, groups));
            runner.EqualString("failure summary is empty", string.Empty,
                ModAvailability.SummarizeFailures(groups));

            // A disabled feature stays disabled regardless (no accidental enable).
            runner.Check("disabled feature is never force-turned-off logic triggered",
                !ShouldTurnOff(false, true, false));
        }

        private static void ReasonResolution(TestRunner runner)
        {
            runner.Section("P1-3. Unavailable reason: engine fault wins over per-patch detail");

            runner.EqualString("engine down -> engine reason",
                "Harmony detour engine unavailable",
                ModAvailability.ResolveUnavailableReason(false, "Harmony detour engine unavailable",
                    "ExclusiveExtract: CanRefreshImage failed"));

            runner.EqualString("engine up -> the failing group's reason",
                "ExclusiveExtract: CanRefreshImage failed",
                ModAvailability.ResolveUnavailableReason(true, "Harmony detour engine unavailable",
                    "ExclusiveExtract: CanRefreshImage failed"));

            runner.EqualString("engine up + empty group reason -> unknown",
                "unknown",
                ModAvailability.ResolveUnavailableReason(true, "engine", ""));

            runner.EqualString("engine down + empty engine reason -> unknown",
                "unknown",
                ModAvailability.ResolveUnavailableReason(false, null, "group"));
        }

        private static void ModSuccessAndSummary(TestRunner runner)
        {
            runner.Section("J-10. IsModSuccess / failure summary detail");

            // Unsupported groups are ignored by the success check.
            var withUnsupported = new List<PatchGroupStatus>
            {
                new PatchGroupStatus("ExclusiveExtract", true, true, ""),
                new PatchGroupStatus("SomeOptionalUnsupported", false, false, "ignored")
            };

            runner.Check("unsupported group is ignored by IsModSuccess",
                ModAvailability.IsModSuccess(true, withUnsupported));
            runner.EqualString("unsupported group is omitted from the summary", string.Empty,
                ModAvailability.SummarizeFailures(withUnsupported));

            // Multiple failures are joined with "; " and each keeps its reason.
            var multi = new List<PatchGroupStatus>
            {
                new PatchGroupStatus("ExclusiveExtract", true, false, "CanRefreshImage failed"),
                new PatchGroupStatus("DeepDelete", true, false, "DeleteItem failed"),
                new PatchGroupStatus("NoBoxsetsAutoCreation", true, true, "")
            };

            runner.EqualString("multiple failures are joined and named",
                "ExclusiveExtract: CanRefreshImage failed; DeepDelete: DeleteItem failed",
                ModAvailability.SummarizeFailures(multi));

            // A failure with no recorded reason still names the group.
            var noReason = new List<PatchGroupStatus>
            {
                new PatchGroupStatus("EnhanceMissingEpisodes", true, false, "")
            };

            runner.EqualString("a failure without a reason still names the group",
                "EnhanceMissingEpisodes", ModAvailability.SummarizeFailures(noReason));
        }
    }
}
