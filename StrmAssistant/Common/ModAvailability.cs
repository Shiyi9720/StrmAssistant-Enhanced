using System.Collections.Generic;
using System.Linq;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Immutable snapshot of one patch group's state, expressed without any Harmony/Emby
    /// dependency so the "which patch failed, and does that disable a feature?" decision can be
    /// unit-tested outside the plugin runtime.
    /// </summary>
    public sealed class PatchGroupStatus
    {
        public PatchGroupStatus(string name, bool isSupported, bool isAvailable, string failureReason)
        {
            Name = name ?? string.Empty;
            IsSupported = isSupported;
            IsAvailable = isAvailable;
            FailureReason = failureReason ?? string.Empty;
        }

        public string Name { get; }

        public bool IsSupported { get; }

        public bool IsAvailable { get; }

        public string FailureReason { get; }
    }

    /// <summary>
    /// Keeps the engine-level state (Harmony/detour engine could not run at all) apart from
    /// per-patch-group availability. A single optional patch rolling back must only disable that
    /// one feature, never the whole mod, and must never cause an enabled feature to be written
    /// back as off.
    /// </summary>
    public static class ModAvailability
    {
        /// <summary>
        /// A feature backed by its own patch group is usable only when the engine is operational
        /// AND that group's patches are still installed on their default approach.
        /// </summary>
        public static bool IsFeatureAvailable(bool engineOperational, bool patchGroupAvailable)
        {
            return engineOperational && patchGroupAvailable;
        }

        /// <summary>
        /// The reason to surface for an unavailable feature. An engine failure affects every
        /// feature, so it wins; otherwise the group's own failure reason is shown.
        /// </summary>
        public static string ResolveUnavailableReason(bool engineOperational, string engineReason,
            string patchGroupReason)
        {
            var reason = engineOperational ? patchGroupReason : engineReason;

            return string.IsNullOrEmpty(reason) ? "unknown" : reason;
        }

        /// <summary>
        /// True when the engine is operational and every supported patch group is still on its
        /// default approach. Drives the "Mod failed" status and its per-patch detail.
        /// </summary>
        public static bool IsModSuccess(bool engineOperational, IEnumerable<PatchGroupStatus> patchGroups)
        {
            if (!engineOperational) return false;

            return patchGroups.Where(g => g.IsSupported).All(g => g.IsAvailable);
        }

        /// <summary>
        /// One "; "-joined entry per supported group that is not on its default approach, e.g.
        /// "BeautifyMissingMetadata: GetMainExpression could not be located". Empty when every
        /// group is healthy.
        /// </summary>
        public static string SummarizeFailures(IEnumerable<PatchGroupStatus> patchGroups)
        {
            var failed = patchGroups
                .Where(g => g.IsSupported && !g.IsAvailable)
                .Select(g => string.IsNullOrEmpty(g.FailureReason)
                    ? g.Name
                    : g.Name + ": " + g.FailureReason)
                .ToList();

            return string.Join("; ", failed);
        }
    }
}
