using System;

namespace StrmAssistant.Mod
{
    public enum PatchApproach
    {
        None = 0,
        Reflection = 1,
        Harmony = 2
    }

    public class PatchTracker
    {
        public PatchTracker(Type patchType, PatchApproach defaultApproach)
        {
            FallbackPatchApproach = DefaultPatchApproach = defaultApproach;
            PatchType = patchType;

            PatchManager.PatchTrackerList.Add(this);
        }

        public Type PatchType { get; }

        public PatchApproach DefaultPatchApproach { get; }

        public PatchApproach FallbackPatchApproach { get; set; }

        /// <summary>
        /// True while this patch group is still running on its default approach. A group that had
        /// to be rolled back (FallbackPatchApproach != DefaultPatchApproach) reports false, so the
        /// settings page can disable exactly that feature without touching any other patch.
        /// </summary>
        public bool IsAvailable => FallbackPatchApproach == DefaultPatchApproach;

        public bool IsSupported { get; set; } = true;

        /// <summary>
        /// Name(s) of the patch point(s) that failed, kept for logging and for the
        /// settings page so a broken mod is never presented as a working one.
        /// </summary>
        public string FailureReason { get; set; } = string.Empty;
    }
}
