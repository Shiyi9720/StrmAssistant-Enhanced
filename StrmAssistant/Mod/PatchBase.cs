using System;
using static StrmAssistant.Mod.PatchManager;

namespace StrmAssistant.Mod
{
    public abstract class PatchBase<T> where T : PatchBase<T>
    {
        private readonly PatchTracker _tracker = new PatchTracker(typeof(T), PatchApproach.Harmony);

        public PatchTracker PatchTracker => _tracker;

        public static T Instance { get; private set; }

        protected PatchBase()
        {
            Instance = (T)this;
        }

        protected void Initialize()
        {
            try
            {
                OnInitialize();
            }
            catch (Exception e)
            {
                HandleInitializationFailure(e);
            }

            if (_tracker.FallbackPatchApproach == PatchApproach.None)
            {
                return;
            }

            if (HarmonyMod is null)
            {
                _tracker.FallbackPatchApproach = PatchApproach.None;
            }
        }

        /// <summary>
        /// Locating the target methods is the first thing that can go wrong after an Emby
        /// update; report the exception even outside DebugMode so the reason is in the log.
        /// </summary>
        private void HandleInitializationFailure(Exception e)
        {
            var reason = e.GetType().Name + (string.IsNullOrEmpty(e.Message) ? string.Empty : ": " + e.Message);

            _tracker.FailureReason = reason;
            _tracker.FallbackPatchApproach = PatchApproach.None;

            Plugin.Instance.Logger.Warn($"{_tracker.PatchType.Name} Init Failed: {reason}" +
                                        Environment.NewLine + e.StackTrace);
        }

        protected abstract void OnInitialize();

        protected abstract void Prepare(bool apply);

        /// <summary>True while the mod engine is available and the patch set may be applied.</summary>
        private bool CanApplyPatches => _tracker.FallbackPatchApproach == PatchApproach.Harmony;

        public void Patch()
        {
            if (!CanApplyPatches) return;

            if (!IsModOperational)
            {
                Plugin.Instance.Logger.Warn(
                    $"{_tracker.PatchType.Name} Patch skipped: the mod engine is unavailable " +
                    $"({ModFailureReason})");
                return;
            }

            Prepare(true);

            // Prepare() applies the whole set atomically and already rolled back the
            // patches that were installed before the failure; this is a second, harmless
            // pass that makes sure nothing is left behind.
            if (!CanApplyPatches)
            {
                // A rolled back patch set only makes THIS patch group unavailable
                // (PatchTracker.IsAvailable now reports false). It must never mark the whole
                // mod unavailable: an unrelated optional patch failing would otherwise disable
                // the features that still work and let OnOptionsSaved persist them as off.
                Plugin.Instance.Logger.Warn(
                    $"{_tracker.PatchType.Name} Patch Failed: individual target(s) failed and " +
                    $"the set was rolled back ({_tracker.FailureReason})");
                Prepare(false);
            }
        }

        public void Unpatch()
        {
            if (!CanApplyPatches) return;

            Prepare(false);
        }
    }
}
