using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Response of TheOtherDB <c>POST https://playback.theotherdb.org/api/metadata</c>.
    ///
    /// The contract was read from the official documentation page served by the playback app
    /// (<c>playback.theotherdb.org/docs</c>, "更新时间: 2026-07-05") and confirmed against the
    /// live endpoint: one page of playback versions, each carrying its own <c>marker</c> array.
    /// Timestamps are whole <b>seconds</b>, not milliseconds, and a marker may omit
    /// <c>time_end</c> (null) to mean "runs to the end of the media".
    /// </summary>
    public class TodbMetadataResponse
    {
        public int? page { get; set; }
        public int? page_size { get; set; }
        public bool? has_more { get; set; }
        public TodbVersion[] items { get; set; }
    }

    /// <summary>
    /// One playback version. A single title can have several versions (one per streaming
    /// platform, plus a "默认" user version), so a lookup returns a list and the parser has to
    /// pick among them.
    /// </summary>
    public class TodbVersion
    {
        public long? version_id { get; set; }
        public string version_name { get; set; }
        public string version_description { get; set; }
        /// <summary>Runtime in seconds.</summary>
        public long? version_runtime { get; set; }
        /// <summary>youku | iqiyi | tencent | bilibili | mgtv | user | ...</summary>
        public string version_platform { get; set; }
        public long? todbv_id { get; set; }
        public string video_type { get; set; }
        public long? video_season_id { get; set; }
        public long? video_episode_id { get; set; }
        public TodbMarker[] marker { get; set; }
    }

    /// <summary>
    /// A timeline marker. <see cref="marker_type"/> is one of intro | credits | recap |
    /// advertisement | chapter | post_credits | intermission | preview; only intro and credits map
    /// onto the plugin's marker model.
    /// </summary>
    public class TodbMarker
    {
        public long? marker_id { get; set; }
        public string marker_type { get; set; }
        public string marker_language { get; set; }
        public string title { get; set; }
        /// <summary>Start position in seconds.</summary>
        public double? time_start { get; set; }
        /// <summary>End position in seconds, or null when the marker runs to the end of the media.</summary>
        public double? time_end { get; set; }
        public string user_avatar_url { get; set; }
        public string user_nickname { get; set; }
    }

    /// <summary>
    /// A TheOtherDB response normalised into the plugin's intro/credits model. Field types mirror
    /// <see cref="IntroDbApi.IntroDbCacheEntry"/> so the caller can copy them across directly.
    /// </summary>
    public class TodbParsedResult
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
    /// Builds TheOtherDB request bodies. Pure logic so the exact contract is covered by the
    /// verification project.
    /// </summary>
    public static class TodbEndpoints
    {
        public const string BaseUrl = "https://playback.theotherdb.org/api";

        public const string MetadataPath = "/metadata";

        /// <summary>TMDB ids are the only platform the documented API accepts.</summary>
        public const string TvPlatformType = "tmdb_id_tv";
        public const string MoviePlatformType = "tmdb_id_movie";

        /// <summary>The documented page size range is 1..30; a larger value is rejected with 422.</summary>
        public const int MaxPageSize = 30;

        /// <summary>
        /// The URL of the metadata endpoint. The documented API takes its parameters in a JSON
        /// body, so this is a constant; it is kept as a method so callers read the base URL from
        /// one place.
        /// </summary>
        public static string BuildMetadataUrl()
        {
            return BaseUrl + MetadataPath;
        }

        /// <summary>
        /// Builds the JSON request body for one lookup. <paramref name="pageSize"/> is clamped to
        /// the documented 1..30 range because the service answers 422 for a larger value.
        ///
        /// The body is assembled by hand rather than through a serializer so that the exact field
        /// names the API documents (<c>platform_type</c>, <c>platform_value</c>, ...) are visible
        /// here and cannot be renamed by a serializer naming policy.
        /// </summary>
        public static string BuildMetadataRequestBody(string tmdbId, bool isMovie, int? season, int? episode,
            int pageSize = MaxPageSize)
        {
            if (string.IsNullOrWhiteSpace(tmdbId)) return null;

            var clampedPageSize = Math.Max(1, Math.Min(MaxPageSize, pageSize));
            var platformType = isMovie ? MoviePlatformType : TvPlatformType;

            var fields = new List<string>
            {
                "\"platform_type\":" + Quote(platformType),
                "\"platform_value\":" + Quote(tmdbId.Trim())
            };

            // A movie carries neither season nor episode; sending them is harmless but the
            // documented shape leaves them out.
            if (!isMovie)
            {
                if (season.HasValue) fields.Add("\"season_number\":" + season.Value);
                if (episode.HasValue) fields.Add("\"episode_number\":" + episode.Value);
            }

            // Only markers are needed; the base video blocks would only add payload.
            fields.Add("\"includes\":[\"marker\"]");
            fields.Add("\"page\":1");
            fields.Add("\"page_size\":" + clampedPageSize);

            return "{" + string.Join(",", fields) + "}";
        }

        /// <summary>Escapes a JSON string literal, including the non-ASCII titles this source has.</summary>
        private static string Quote(string value)
        {
            var builder = new System.Text.StringBuilder(value.Length + 2);
            builder.Append('"');

            foreach (var c in value)
            {
                switch (c)
                {
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (c < ' ') builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else builder.Append(c);
                        break;
                }
            }

            builder.Append('"');

            return builder.ToString();
        }
    }

    /// <summary>
    /// Normalises a TheOtherDB response into the plugin's intro/credits model. This is pure logic
    /// with no Emby or plugin dependencies, so the verification project can link and test it.
    /// </summary>
    public static class TodbParser
    {
        public const string IntroMarkerType = "intro";
        public const string CreditsMarkerType = "credits";

        /// <summary>
        /// Parses a response into one result. Among the versions returned for a title, the one
        /// whose runtime is closest to <paramref name="durationSeconds"/> wins, because TheOtherDB
        /// indexes one playback version per streaming platform and their cuts differ in length;
        /// picking the nearest runtime gives the timestamps of the cut the user actually has.
        /// When no duration is known, the first version that carries a usable segment is used.
        /// </summary>
        public static TodbParsedResult Parse(TodbMetadataResponse response, long? durationSeconds)
        {
            var result = new TodbParsedResult();

            if (response?.items is null) return result;

            var ordered = OrderVersions(response.items, durationSeconds);

            foreach (var version in ordered)
            {
                var candidate = ParseVersion(version);

                // A version may carry only one of the two segment types; keep looking for the
                // other one but remember what this version already provided.
                if (candidate.HasIntro() && !result.HasIntro())
                {
                    result.IntroStartMs = candidate.IntroStartMs;
                    result.IntroEndMs = candidate.IntroEndMs;
                    result.IntroConfidence = candidate.IntroConfidence;
                }

                if (candidate.HasOutro() && !result.HasOutro())
                {
                    result.OutroStartMs = candidate.OutroStartMs;
                    result.OutroEndMs = candidate.OutroEndMs;
                    result.OutroEndOpen = candidate.OutroEndOpen;
                    result.OutroConfidence = candidate.OutroConfidence;
                }

                if (result.HasIntro() && result.HasOutro()) break;
            }

            result.Found = result.HasAnySegment();

            return result;
        }

        /// <summary>
        /// Orders the versions by how well their runtime matches the item duration, keeping the
        /// original order for versions without a runtime or when no duration is known.
        /// </summary>
        private static IEnumerable<TodbVersion> OrderVersions(TodbVersion[] versions, long? durationSeconds)
        {
            var usable = versions.Where(v => v != null).ToList();

            if (!durationSeconds.HasValue || durationSeconds.Value <= 0) return usable;

            // A stable order: the difference to the known duration first, the original index as
            // the tie breaker, so equal candidates keep the order the service returned. The
            // distance is taken in unsigned arithmetic on the decimal value, because the absolute
            // value of a long difference overflows when the two sides are far apart.
            var duration = (decimal)durationSeconds.Value;

            return usable
                .Select((version, index) => new
                {
                    Version = version,
                    Index = index,
                    Distance = version.version_runtime.HasValue && version.version_runtime.Value > 0
                        ? Math.Abs(version.version_runtime.Value - duration)
                        : decimal.MaxValue
                })
                .OrderBy(entry => entry.Distance)
                .ThenBy(entry => entry.Index)
                .Select(entry => entry.Version)
                .ToList();
        }

        private static TodbParsedResult ParseVersion(TodbVersion version)
        {
            var result = new TodbParsedResult();

            if (version?.marker is null) return result;

            // The documentation notes that markers of one version may overlap in time
            // ("响应中有概率时间重叠"). For each type the longest usable range wins, which is the
            // one a skip button is expected to cover.
            TodbMarker bestIntro = null;
            TodbMarker bestCredits = null;
            var bestIntroLength = 0d;
            var bestCreditsLength = 0d;

            foreach (var marker in version.marker)
            {
                if (marker is null || string.IsNullOrEmpty(marker.marker_type)) continue;

                if (string.Equals(marker.marker_type, IntroMarkerType, StringComparison.OrdinalIgnoreCase))
                {
                    if (!IsUsableRange(marker, true)) continue;

                    var length = marker.time_end.Value - marker.time_start.Value;

                    if (bestIntro is null || length > bestIntroLength)
                    {
                        bestIntro = marker;
                        bestIntroLength = length;
                    }
                }
                else if (string.Equals(marker.marker_type, CreditsMarkerType, StringComparison.OrdinalIgnoreCase))
                {
                    if (!IsUsableRange(marker, false)) continue;

                    // An open ended credits marker has no comparable length; treat it as the
                    // longest possible so it is preferred over a closed one of the same version.
                    var length = marker.time_end.HasValue
                        ? marker.time_end.Value - marker.time_start.Value
                        : double.MaxValue;

                    if (bestCredits is null || length > bestCreditsLength)
                    {
                        bestCredits = marker;
                        bestCreditsLength = length;
                    }
                }
            }

            if (bestIntro != null)
            {
                result.IntroStartMs = ToMilliseconds(bestIntro.time_start.Value);
                result.IntroEndMs = ToMilliseconds(bestIntro.time_end.Value);
            }

            if (bestCredits != null)
            {
                result.OutroStartMs = ToMilliseconds(bestCredits.time_start.Value);

                // A null time_end means "runs to the end of the media", which the marker writer
                // resolves against the item duration.
                result.OutroEndOpen = !bestCredits.time_end.HasValue;
                result.OutroEndMs = bestCredits.time_end.HasValue ? ToMilliseconds(bestCredits.time_end.Value) : 0;
            }

            return result;
        }

        /// <summary>
        /// A range is usable when it has a non-negative start and, for a type that needs one, an
        /// end that is strictly greater than the start. Credits may omit the end.
        /// </summary>
        private static bool IsUsableRange(TodbMarker marker, bool requireEnd)
        {
            if (!marker.time_start.HasValue || marker.time_start.Value < 0) return false;

            if (requireEnd)
            {
                return marker.time_end.HasValue && marker.time_end.Value > marker.time_start.Value;
            }

            // Credits always carry a start; a start of 0 would place credits at the very beginning
            // of the media, which is not a credits range.
            if (marker.time_start.Value <= 0) return false;

            return !marker.time_end.HasValue || marker.time_end.Value > marker.time_start.Value;
        }

        /// <summary>
        /// Converts whole or fractional seconds to milliseconds, clamped to int. TheOtherDB sends
        /// whole seconds; the double keeps a fractional value from a future API change intact.
        /// </summary>
        private static int ToMilliseconds(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return 0;

            var milliseconds = Math.Round(seconds * 1000d, MidpointRounding.AwayFromZero);

            return milliseconds >= int.MaxValue ? int.MaxValue : (int)milliseconds;
        }
    }
}
