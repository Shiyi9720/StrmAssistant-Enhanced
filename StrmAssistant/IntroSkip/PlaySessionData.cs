using MediaBrowser.Controller.Entities;
using System;
using static StrmAssistant.Options.IntroSkipOptions;
using static StrmAssistant.Options.Utility;

namespace StrmAssistant.IntroSkip
{
    public class PlaySessionData
    {
        // IntroStart/IntroEnd/CreditsStart are written by the background chapter-update task and
        // read on the playback-event thread; MaxIntroDurationTicks is read-modify-written on the
        // event thread. A long? is a multi-word struct, so unsynchronised access can tear and
        // hand a garbage chapter position to the update. Guard all four with a single lock.
        private readonly object _sync = new object();
        private long? _introStart;
        private long? _introEnd;
        private long? _creditsStart;
        private long _maxIntroDurationTicks;

        public PlaySessionData(BaseItem item)
        {
            _introStart = Plugin.ChapterApi.GetIntroStart(item);
            _introEnd = Plugin.ChapterApi.GetIntroEnd(item);
            _creditsStart = Plugin.ChapterApi.GetCreditsStart(item);

            var introSkipOptions = Plugin.Instance.GetPluginOptions().IntroSkipOptions;
            _maxIntroDurationTicks = introSkipOptions.MaxIntroDurationSeconds * TimeSpan.TicksPerSecond;
            MaxCreditsDurationTicks = introSkipOptions.MaxCreditsDurationSeconds * TimeSpan.TicksPerSecond;
            MinOpeningPlotDurationTicks = introSkipOptions.MinOpeningPlotDurationSeconds * TimeSpan.TicksPerSecond;
        }

        public long? IntroStart
        {
            get { lock (_sync) return _introStart; }
            set { lock (_sync) _introStart = value; }
        }

        public long? IntroEnd
        {
            get { lock (_sync) return _introEnd; }
            set { lock (_sync) _introEnd = value; }
        }

        public long? CreditsStart
        {
            get { lock (_sync) return _creditsStart; }
            set { lock (_sync) _creditsStart = value; }
        }

        public long PlaybackStartTicks { get; set; }

        public long? FirstJumpPositionTicks { get; set; }

        public long PreviousPositionTicks { get; set; }

        public long? LastJumpPositionTicks { get; set; }

        public DateTime PreviousEventTime { get; set; }

        public DateTime? LastPauseEventTime { get; set; }

        public long MaxCreditsDurationTicks { get; set; }

        public DateTime? LastPlaybackRateChangeEventTime { get; set; }

        public long MinOpeningPlotDurationTicks { get; set; }

        public long MaxIntroDurationTicks
        {
            get { lock (_sync) return _maxIntroDurationTicks; }
            set { lock (_sync) _maxIntroDurationTicks = value; }
        }

        // Atomic read-modify-write so a concurrent read cannot observe a half-applied increment.
        public void AddMaxIntroDurationTicks(long delta)
        {
            lock (_sync) _maxIntroDurationTicks += delta;
        }

        /// <summary>
        /// Last time this session was touched by a playback event. Used to drop the sessions of
        /// clients that disappeared without a PlaybackStopped event.
        /// </summary>
        public DateTime LastActivityTime { get; set; } = DateTime.UtcNow;

        public bool NoDetectionButReset { get; set; } =
            IsIntroSkipPreferenceSelected(IntroSkipPreference.NoDetectionButReset);
    }
}
