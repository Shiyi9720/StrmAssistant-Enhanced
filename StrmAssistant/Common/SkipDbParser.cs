using System;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Response of SkipDB.tv <c>GET /api/segments</c>. SkipDB indexes segments by IMDb id and
    /// stores timestamps in milliseconds. recap/preview segments are returned as well but the
    /// plugin has no marker type for them, so they are ignored.
    /// </summary>
    public class SkipDbSegments
    {
        public string imdb_id { get; set; }
        public int? season { get; set; }
        public int? episode { get; set; }
        public SkipDbSegmentMap segments { get; set; }
        public int? intro_length_estimate_ms { get; set; }
    }

    /// <summary>
    /// SkipDB nests the four segment kinds under a <c>segments</c> object; recap/preview are
    /// returned as well but the plugin has no marker type for them.
    /// </summary>
    public class SkipDbSegmentMap
    {
        public SkipDbSegment intro { get; set; }
        public SkipDbSegment recap { get; set; }
        public SkipDbSegment outro { get; set; }
        public SkipDbSegment preview { get; set; }
    }

    public class SkipDbSegment
    {
        public int? start_ms { get; set; }
        public int? end_ms { get; set; }
        public bool? adjusted { get; set; }
        public int? offset_ms { get; set; }
        // exact | shifted | agnostic | out-of-range
        public string match { get; set; }
        // 0..1
        public double? confidence { get; set; }
    }

    /// <summary>
    /// A SkipDB response normalised into the plugin's intro/credits model. Field types mirror
    /// <see cref="IntroDbApi.IntroDbCacheEntry"/> so the caller can copy them across directly.
    /// </summary>
    public class SkipDbParsedResult
    {
        public bool Found { get; set; }
        public int IntroStartMs { get; set; }
        public int IntroEndMs { get; set; }
        public double IntroConfidence { get; set; }
        public int OutroStartMs { get; set; }
        public int OutroEndMs { get; set; }
        public bool OutroEndOpen { get; set; }
        public double OutroConfidence { get; set; }

        public bool HasIntro()
        {
            return IntroEndMs > IntroStartMs;
        }

        public bool HasOutro()
        {
            return OutroEndOpen ? OutroStartMs > 0 : OutroEndMs > OutroStartMs;
        }

        public bool HasAnySegment()
        {
            return HasIntro() || HasOutro();
        }
    }

    /// <summary>
    /// Builds SkipDB.tv request URLs. Pure logic so the URL shape (notably the /api prefix) is
    /// covered by the verification project.
    /// </summary>
    public static class SkipDbEndpoints
    {
        public const string BaseUrl = "https://api.skipdb.tv";

        /// <summary>
        /// Builds the segments URL. SkipDB serves episodes and movies from /api/segments; a movie
        /// carries neither season nor episode. A duration in seconds is appended only when given,
        /// which enables SkipDB's duration-aware matching.
        /// </summary>
        public static string BuildSegmentsUrl(string imdbId, int? season, int? episode, bool isMovie,
            long? durationSeconds)
        {
            var query = "imdb_id=" + Uri.EscapeDataString(imdbId);

            if (!isMovie)
            {
                if (season.HasValue) query += "&season=" + season.Value;
                if (episode.HasValue) query += "&episode=" + episode.Value;
            }

            if (durationSeconds.HasValue && durationSeconds.Value > 0)
            {
                query += "&duration=" + durationSeconds.Value;
            }

            return BaseUrl + "/api/segments?" + query;
        }
    }

    /// <summary>
    /// Normalises a SkipDB.tv response into the plugin's intro/credits model. This is pure logic
    /// with no Emby or plugin dependencies, so the verification project can link and test it.
    /// </summary>
    public static class SkipDbParser
    {
        public const string OutOfRangeMatch = "out-of-range";

        public static SkipDbParsedResult Parse(SkipDbSegments response, bool rejectOutOfRange)
        {
            var result = new SkipDbParsedResult();

            if (response is null) return result;

            var segments = response.segments;

            if (TryReadIntro(segments?.intro, rejectOutOfRange, out var introStart, out var introEnd,
                    out var introConfidence))
            {
                result.IntroStartMs = introStart;
                result.IntroEndMs = introEnd;
                result.IntroConfidence = introConfidence;
            }

            if (TryReadOutro(segments?.outro, rejectOutOfRange, out var outroStart, out var outroEnd,
                    out var outroEndOpen, out var outroConfidence))
            {
                result.OutroStartMs = outroStart;
                result.OutroEndMs = outroEnd;
                result.OutroEndOpen = outroEndOpen;
                result.OutroConfidence = outroConfidence;
            }

            result.Found = result.HasAnySegment();

            return result;
        }

        private static bool TryReadIntro(SkipDbSegment segment, bool rejectOutOfRange, out int startMs,
            out int endMs, out double confidence)
        {
            startMs = 0;
            endMs = 0;
            confidence = 0;

            if (segment is null || !IsUsable(segment, rejectOutOfRange)) return false;
            if (!segment.start_ms.HasValue || !segment.end_ms.HasValue) return false;
            if (segment.start_ms.Value < 0) return false;

            // The 0/0 sentinel means "confirmed absent"; any other non-increasing range is
            // unusable too.
            if (segment.end_ms.Value <= segment.start_ms.Value) return false;

            startMs = segment.start_ms.Value;
            endMs = segment.end_ms.Value;
            confidence = ToConfidence(segment.confidence);

            return true;
        }

        private static bool TryReadOutro(SkipDbSegment segment, bool rejectOutOfRange, out int startMs,
            out int endMs, out bool endOpen, out double confidence)
        {
            startMs = 0;
            endMs = 0;
            endOpen = false;
            confidence = 0;

            if (segment is null || !IsUsable(segment, rejectOutOfRange)) return false;
            if (!segment.start_ms.HasValue || segment.start_ms.Value <= 0) return false;

            startMs = segment.start_ms.Value;
            confidence = ToConfidence(segment.confidence);

            if (segment.end_ms.HasValue)
            {
                if (segment.end_ms.Value <= segment.start_ms.Value) return false;

                endMs = segment.end_ms.Value;
                endOpen = false;
            }
            else
            {
                // SkipDB documents a missing end as "runs to the end of the media", which the
                // marker writer resolves against the item duration.
                endMs = 0;
                endOpen = true;
            }

            return true;
        }

        private static bool IsUsable(SkipDbSegment segment, bool rejectOutOfRange)
        {
            if (!rejectOutOfRange) return true;

            return !string.Equals(segment.match, OutOfRangeMatch, StringComparison.OrdinalIgnoreCase);
        }

        // SkipDb reports confidence as a 0..1 fraction, the same scale IntroDbCacheEntry uses.
        // A zero (or absent) value means "not provided" and is returned as 0 so callers accept it.
        private static double ToConfidence(double? confidence)
        {
            if (!confidence.HasValue || double.IsNaN(confidence.Value) || confidence.Value <= 0) return 0;

            return Math.Max(0, Math.Min(1, confidence.Value));
        }
    }
}
