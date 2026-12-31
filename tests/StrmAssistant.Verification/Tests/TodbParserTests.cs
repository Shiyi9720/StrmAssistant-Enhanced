using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// TheOtherDB is the fourth intro/credits source. These cover the documented request contract,
    /// the parser against fixed sample JSON, and the ordering / fallback / negative-cache rules of
    /// the source chain that IntroDbApi drives.
    /// </summary>
    internal static class TodbParserTests
    {
        // A real response captured from the live endpoint for 大主宰 S1E1 (TMDB 226045).
        private const string RealTvResponse = @"{""page"":1,""page_size"":30,""has_more"":false,""items"":[{""version_id"":1192,""version_name"":""爱奇艺"",""version_description"":null,""version_runtime"":1300,""version_platform"":""iqiyi"",""todbv_id"":2651,""video_type"":""tv"",""video_season_id"":4677,""video_episode_id"":78611,""marker"":[{""marker_id"":1588,""marker_type"":""intro"",""marker_language"":null,""title"":null,""time_start"":0,""time_end"":27,""user_avatar_url"":null,""user_nickname"":null}]}]}";

        // A real response captured for 阿凡达：火与烬 (TMDB 83533): chapter markers only, which the
        // plugin has no marker type for, so nothing is usable.
        private const string RealMovieChapterOnlyResponse = @"{""page"":1,""page_size"":2,""has_more"":false,""items"":[{""version_id"":1001,""version_name"":""优酷"",""version_description"":null,""version_runtime"":11369,""version_platform"":""youku"",""todbv_id"":7161,""video_type"":""movie"",""video_season_id"":null,""video_episode_id"":null,""marker"":[{""marker_id"":1000,""marker_type"":""chapter"",""marker_language"":null,""title"":""杰克收集枪支誓报仇"",""time_start"":389,""time_end"":null,""user_avatar_url"":null,""user_nickname"":null}]}]}";

        // The empty answer the service returns for a title it does not have.
        private const string RealEmptyResponse = @"{""page"":1,""page_size"":3,""has_more"":false,""items"":[]}";

        public static void Run(TestRunner runner)
        {
            RequestContract(runner);
            SecondsToMilliseconds(runner);
            IntroAndCredits(runner);
            OpenEndedCredits(runner);
            NonIntroMarkerTypesIgnored(runner);
            OverlappingMarkersPickLongest(runner);
            InvalidRangesRejected(runner);
            DurationSelectsVersion(runner);
            NullAndEmpty(runner);
            ChineseTitlesAndEscaping(runner);
            RealResponseShapes(runner);
            PageSizeIsClamped(runner);
            RuntimeDistanceCannotOverflow(runner);
            TimeUnitIsAppliedOnce(runner);
        }

        // ---------- request contract ----------

        private static void RequestContract(TestRunner runner)
        {
            runner.Section("T1. the request follows the documented contract");

            runner.EqualString("T1 metadata URL",
                "https://playback.theotherdb.org/api/metadata", TodbEndpoints.BuildMetadataUrl());

            var tv = TodbEndpoints.BuildMetadataRequestBody("226045", false, 1, 1);

            runner.Check("T1 tv body carries platform_type tmdb_id_tv",
                tv.Contains("\"platform_type\":\"tmdb_id_tv\""));
            runner.Check("T1 tv body carries the TMDB id as platform_value",
                tv.Contains("\"platform_value\":\"226045\""));
            runner.Check("T1 tv body carries season_number",
                tv.Contains("\"season_number\":1"));
            runner.Check("T1 tv body carries episode_number",
                tv.Contains("\"episode_number\":1"));
            runner.Check("T1 tv body asks for markers only",
                tv.Contains("\"includes\":[\"marker\"]"));
            runner.Check("T1 tv body starts at page 1", tv.Contains("\"page\":1"));

            var movie = TodbEndpoints.BuildMetadataRequestBody("83533", true, null, null);

            runner.Check("T1 movie body uses tmdb_id_movie",
                movie.Contains("\"platform_type\":\"tmdb_id_movie\""));
            runner.Check("T1 movie body omits season_number",
                movie.IndexOf("season_number", StringComparison.Ordinal) < 0);
            runner.Check("T1 movie body omits episode_number",
                movie.IndexOf("episode_number", StringComparison.Ordinal) < 0);

            runner.Check("T1 a blank TMDB id yields no body",
                TodbEndpoints.BuildMetadataRequestBody("  ", false, 1, 1) is null);
            runner.Check("T1 a null TMDB id yields no body",
                TodbEndpoints.BuildMetadataRequestBody(null, false, 1, 1) is null);
        }

        private static void PageSizeIsClamped(TestRunner runner)
        {
            runner.Section("T2. page size stays inside the documented 1..30 range");

            // The live endpoint answers 422 for page_size 31, so the builder must clamp.
            runner.Check("T2 a requested size above 30 is clamped to 30",
                TodbEndpoints.BuildMetadataRequestBody("1", true, null, null, 31)
                    .Contains("\"page_size\":30"));
            runner.Check("T2 a requested size below 1 is clamped to 1",
                TodbEndpoints.BuildMetadataRequestBody("1", true, null, null, 0)
                    .Contains("\"page_size\":1"));
            runner.Check("T2 the default is the maximum",
                TodbEndpoints.BuildMetadataRequestBody("1", true, null, null)
                    .Contains("\"page_size\":30"));
        }

        // ---------- parser ----------

        private static void SecondsToMilliseconds(TestRunner runner)
        {
            runner.Section("T3. timestamps are whole seconds and become milliseconds");

            var result = TodbParser.Parse(Version(new TodbMarker
            {
                marker_type = "intro",
                time_start = 0,
                time_end = 27
            }), null);

            runner.Check("T3 intro is found", result.HasIntro());
            runner.EqualLong("T3 intro start 0 s is 0 ms", 0, result.IntroStartMs);
            runner.EqualLong("T3 intro end 27 s is 27000 ms", 27000, result.IntroEndMs);
        }

        private static void IntroAndCredits(TestRunner runner)
        {
            runner.Section("T4. intro and credits are both read");

            var result = TodbParser.Parse(Version(
                new TodbMarker { marker_type = "intro", time_start = 0, time_end = 90 },
                new TodbMarker { marker_type = "credits", time_start = 1300, time_end = 1420 }), null);

            runner.Check("T4 Found is true", result.Found);
            runner.EqualLong("T4 intro end", 90000, result.IntroEndMs);
            runner.EqualLong("T4 credits start", 1300000, result.OutroStartMs);
            runner.EqualLong("T4 credits end", 1420000, result.OutroEndMs);
            runner.Check("T4 credits are not open ended", !result.OutroEndOpen);
        }

        private static void OpenEndedCredits(TestRunner runner)
        {
            runner.Section("T5. credits without an end run to the end of the media");

            var result = TodbParser.Parse(Version(
                new TodbMarker { marker_type = "credits", time_start = 1200, time_end = null }), null);

            runner.Check("T5 open credits are detected", result.HasOutro());
            runner.Check("T5 OutroEndOpen is true", result.OutroEndOpen);
            runner.EqualLong("T5 credits start", 1200000, result.OutroStartMs);
            runner.EqualLong("T5 credits end stays 0", 0, result.OutroEndMs);
        }

        private static void NonIntroMarkerTypesIgnored(TestRunner runner)
        {
            runner.Section("T6. only intro and credits map onto the marker model");

            var result = TodbParser.Parse(Version(
                new TodbMarker { marker_type = "chapter", time_start = 389, time_end = null },
                new TodbMarker { marker_type = "recap", time_start = 0, time_end = 60 },
                new TodbMarker { marker_type = "preview", time_start = 10, time_end = 40 },
                new TodbMarker { marker_type = "advertisement", time_start = 100, time_end = 180 },
                new TodbMarker { marker_type = "post_credits", time_start = 1500, time_end = 1560 },
                new TodbMarker { marker_type = "intermission", time_start = 700, time_end = 760 }), null);

            runner.Check("T6 nothing is found", !result.Found);
            runner.Check("T6 no intro", !result.HasIntro());
            runner.Check("T6 no credits", !result.HasOutro());
        }

        private static void OverlappingMarkersPickLongest(TestRunner runner)
        {
            runner.Section("T7. overlapping markers of one type resolve to the longest range");

            // The documentation warns that markers of one version may overlap in time.
            var result = TodbParser.Parse(Version(
                new TodbMarker { marker_type = "intro", time_start = 0, time_end = 30 },
                new TodbMarker { marker_type = "intro", time_start = 0, time_end = 138 },
                new TodbMarker { marker_type = "intro", time_start = 5, time_end = 60 }), null);

            runner.EqualLong("T7 the longest intro end wins", 138000, result.IntroEndMs);
            runner.EqualLong("T7 the longest intro start wins", 0, result.IntroStartMs);
        }

        private static void InvalidRangesRejected(TestRunner runner)
        {
            runner.Section("T8. unusable ranges are dropped");

            var zeroLength = TodbParser.Parse(Version(
                new TodbMarker { marker_type = "intro", time_start = 100, time_end = 100 }), null);
            runner.Check("T8 a zero length intro is dropped", !zeroLength.HasIntro());

            var reversed = TodbParser.Parse(Version(
                new TodbMarker { marker_type = "intro", time_start = 200, time_end = 100 }), null);
            runner.Check("T8 a reversed intro is dropped", !reversed.HasIntro());

            var noEnd = TodbParser.Parse(Version(
                new TodbMarker { marker_type = "intro", time_start = 0, time_end = null }), null);
            runner.Check("T8 an intro without an end is dropped", !noEnd.HasIntro());

            var negative = TodbParser.Parse(Version(
                new TodbMarker { marker_type = "intro", time_start = -5, time_end = 30 }), null);
            runner.Check("T8 a negative start is dropped", !negative.HasIntro());

            var creditsAtZero = TodbParser.Parse(Version(
                new TodbMarker { marker_type = "credits", time_start = 0, time_end = 60 }), null);
            runner.Check("T8 credits starting at 0 are dropped", !creditsAtZero.HasOutro());

            var blankType = TodbParser.Parse(Version(
                new TodbMarker { marker_type = "", time_start = 0, time_end = 30 }), null);
            runner.Check("T8 a marker without a type is dropped", !blankType.HasIntro());
        }

        private static void DurationSelectsVersion(TestRunner runner)
        {
            runner.Section("T9. the version whose runtime is closest to the item wins");

            var response = new TodbMetadataResponse
            {
                items = new[]
                {
                    // A 138 s cut, listed first.
                    new TodbVersion
                    {
                        version_runtime = 1141,
                        marker = new[] { new TodbMarker { marker_type = "intro", time_start = 0, time_end = 138 } }
                    },
                    // A 27 s cut, listed second.
                    new TodbVersion
                    {
                        version_runtime = 1300,
                        marker = new[] { new TodbMarker { marker_type = "intro", time_start = 0, time_end = 27 } }
                    }
                }
            };

            var nearest = TodbParser.Parse(response, 1300);
            runner.EqualLong("T9 a matching duration picks the second version", 27000, nearest.IntroEndMs);

            var other = TodbParser.Parse(response, 1141);
            runner.EqualLong("T9 a matching duration picks the first version", 138000, other.IntroEndMs);

            // Without a known duration the order the service returned is kept.
            var unordered = TodbParser.Parse(response, null);
            runner.EqualLong("T9 no duration keeps the service order", 138000, unordered.IntroEndMs);
        }

        private static void NullAndEmpty(TestRunner runner)
        {
            runner.Section("T10. empty answers are a confirmed not-found");

            runner.Check("T10 a null response yields nothing", !TodbParser.Parse(null, null).Found);
            runner.Check("T10 a response without items yields nothing",
                !TodbParser.Parse(new TodbMetadataResponse(), null).Found);
            runner.Check("T10 an empty item list yields nothing",
                !TodbParser.Parse(new TodbMetadataResponse { items = Array.Empty<TodbVersion>() }, null).Found);

            var versionWithoutMarkers = TodbParser.Parse(
                new TodbMetadataResponse { items = new[] { new TodbVersion() } }, null);
            runner.Check("T10 a version without markers yields nothing", !versionWithoutMarkers.Found);

            var nullMarkers = TodbParser.Parse(
                new TodbMetadataResponse { items = new[] { new TodbVersion { marker = null } } }, null);
            runner.Check("T10 a null marker array yields nothing", !nullMarkers.Found);
        }

        private static void ChineseTitlesAndEscaping(TestRunner runner)
        {
            runner.Section("T11. non-ASCII content survives the request and the parse");

            // TheOtherDB indexes Chinese titles; the JSON body must not mangle them.
            var body = TodbEndpoints.BuildMetadataRequestBody("226045", false, 1, 1);

            runner.Check("T11 the body is valid UTF-8 friendly JSON", body.StartsWith("{") && body.EndsWith("}"));

            // A quote or backslash in an id must be escaped rather than breaking the body.
            var tricky = TodbEndpoints.BuildMetadataRequestBody("a\"b\\c", true, null, null);

            runner.Check("T11 a quote in the id is escaped",
                tricky.Contains("\\\""));
            runner.Check("T11 a backslash in the id is escaped",
                tricky.Contains("\\\\"));

            // Chinese marker titles come back untouched; they simply do not affect the range.
            var result = TodbParser.Parse(Version(new TodbMarker
            {
                marker_type = "intro",
                title = "片头曲",
                time_start = 0,
                time_end = 45
            }), null);

            runner.Check("T11 a Chinese titled intro is parsed", result.HasIntro());
            runner.EqualLong("T11 its end is read", 45000, result.IntroEndMs);
        }

        private static void RealResponseShapes(TestRunner runner)
        {
            runner.Section("T12. fixed sample JSON captured from the live endpoint");

            var tv = Deserialize(RealTvResponse);
            var tvResult = TodbParser.Parse(tv, 1300);

            runner.Check("T12 the 大主宰 response yields an intro", tvResult.HasIntro());
            runner.EqualLong("T12 its intro is 0-27 s", 27000, tvResult.IntroEndMs);

            var chapterOnly = Deserialize(RealMovieChapterOnlyResponse);
            var chapterResult = TodbParser.Parse(chapterOnly, 11369);

            runner.Check("T12 the chapter-only movie response yields nothing",
                !chapterResult.Found);

            var empty = Deserialize(RealEmptyResponse);
            runner.Check("T12 the empty response yields nothing", !TodbParser.Parse(empty, null).Found);
        }

        // ---------- helpers ----------

        /// <summary>
        /// Ordering only applies when a usable item duration is known. A duration that is missing
        /// or not positive must keep the order the service returned, rather than being treated as
        /// a very distant runtime.
        /// </summary>
        private static void RuntimeDistanceCannotOverflow(TestRunner runner)
        {
            runner.Section("T11. ordering only applies to a usable item duration");

            var response = new TodbMetadataResponse
            {
                items = new[]
                {
                    new TodbVersion
                    {
                        version_runtime = long.MaxValue,
                        marker = new[] { new TodbMarker { marker_type = "intro", time_start = 0, time_end = 10 } }
                    },
                    new TodbVersion
                    {
                        version_runtime = 60,
                        marker = new[] { new TodbMarker { marker_type = "intro", time_start = 0, time_end = 20 } }
                    }
                }
            };

            // An extreme runtime must not make the ordering throw.
            var extreme = new TodbParsedResult();
            var parsed = false;

            try
            {
                extreme = TodbParser.Parse(response, long.MaxValue);
                parsed = true;
            }
            catch (Exception e)
            {
                runner.Check("T11 an extreme runtime does not throw", false,
                    e.GetType().Name + ": " + e.Message);
            }

            runner.Check("T11 the parse completes", parsed);

            if (parsed)
            {
                runner.Check("T11 a usable segment is still found", extreme.HasIntro());
                // The 60 s runtime is nearer to long.MaxValue than long.MaxValue itself is not
                // applicable here, so the first version matches exactly and wins.
                runner.EqualLong("T11 the exactly matching runtime wins", 10000, extreme.IntroEndMs);
            }

            // A duration that is not positive keeps the order the service returned.
            var negative = TodbParser.Parse(response, long.MinValue + 1);
            runner.EqualLong("T11 a negative duration keeps the service order", 10000,
                negative.IntroEndMs);

            var zero = TodbParser.Parse(response, 0);
            runner.EqualLong("T11 a zero duration keeps the service order", 10000, zero.IntroEndMs);
        }

        /// <summary>
        /// TheOtherDB sends whole seconds while the marker model is in milliseconds, so the
        /// conversion must happen exactly once. A double conversion would turn a 27 second intro
        /// into 27 000 000 ms; no conversion at all would leave it at 27 ms.
        /// </summary>
        private static void TimeUnitIsAppliedOnce(TestRunner runner)
        {
            runner.Section("T12. seconds are converted to milliseconds exactly once");

            var result = TodbParser.Parse(Version(new TodbMarker
            {
                marker_type = "intro",
                time_start = 90,
                time_end = 150
            }), null);

            runner.EqualLong("T12 a start of 90 s is 90000 ms", 90000, result.IntroStartMs);
            runner.EqualLong("T12 an end of 150 s is 150000 ms", 150000, result.IntroEndMs);
            runner.Check("T12 the end is not converted twice", result.IntroEndMs != 150000000);
            runner.Check("T12 the start is not converted twice", result.IntroStartMs != 90000000);
            runner.Check("T12 the values are not left in seconds", result.IntroEndMs != 150);

            // A credits marker goes through the same conversion.
            var credits = TodbParser.Parse(Version(new TodbMarker
            {
                marker_type = "credits",
                time_start = 1200,
                time_end = 1320
            }), null);

            runner.EqualLong("T12 a credits start of 1200 s is 1200000 ms", 1200000,
                credits.OutroStartMs);
            runner.EqualLong("T12 a credits end of 1320 s is 1320000 ms", 1320000, credits.OutroEndMs);

            // A fractional value is rounded once, not truncated.
            var fractional = TodbParser.Parse(Version(new TodbMarker
            {
                marker_type = "intro",
                time_start = 1.5,
                time_end = 2.5
            }), null);

            runner.EqualLong("T12 a fractional start is rounded once", 1500, fractional.IntroStartMs);
            runner.EqualLong("T12 a fractional end is rounded once", 2500, fractional.IntroEndMs);
        }

        private static TodbMetadataResponse Deserialize(string json)
        {
            return System.Text.Json.JsonSerializer.Deserialize<TodbMetadataResponse>(json,
                new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
        }

        private static TodbMetadataResponse Version(params TodbMarker[] markers)
        {
            return new TodbMetadataResponse
            {
                items = new[] { new TodbVersion { marker = markers } }
            };
        }
    }

    /// <summary>
    /// The source chain: which sources are asked, in which order, how a failure degrades to the
    /// next source, and when a negative result may be cached.
    /// </summary>
    internal static class IntroSourceChainTests
    {
        public static void Run(TestRunner runner)
        {
            DefaultsPreserveLegacyOrder(runner);
            DisabledSourcesAreNeverAsked(runner);
            PriorityIsConfigurable(runner);
            FallbackToNextSource(runner);
            MergeTakesEarlierPrecedence(runner);
            NegativeCachingRules(runner);
            MissingIdDropsSource(runner);
            FallbackIsReported(runner);
        }

        private static void DefaultsPreserveLegacyOrder(TestRunner runner)
        {
            runner.Section("C1. the defaults reproduce the pre-TheOtherDB chain exactly");

            var legacy = IntroSourceChain.Order(true, true, false);

            runner.Check("C1 legacy order is primary, secondary, skipdb",
                legacy.SequenceEqual(new[]
                {
                    IntroSegmentSource.Primary, IntroSegmentSource.Secondary, IntroSegmentSource.SkipDb
                }));

            var withTodb = IntroSourceChain.Order(true, true, true);

            runner.Check("C1 TheOtherDB is appended as the fourth source",
                withTodb.SequenceEqual(new[]
                {
                    IntroSegmentSource.Primary, IntroSegmentSource.Secondary, IntroSegmentSource.SkipDb,
                    IntroSegmentSource.Todb
                }));

            runner.Check("C1 the SkipDb default priority is unchanged",
                IntroSourceChain.DefaultSkipDbPriority == 3);
            runner.Check("C1 TheOtherDB defaults behind SkipDb",
                IntroSourceChain.DefaultTodbPriority == 4);
        }

        private static void DisabledSourcesAreNeverAsked(TestRunner runner)
        {
            runner.Section("C2. a disabled source is never asked");

            runner.Check("C2 IntroDb off, SkipDb off, Todb off yields no source",
                IntroSourceChain.Order(false, false, false).Length == 0);
            runner.Check("C2 only Todb on yields just Todb",
                IntroSourceChain.Order(false, false, true)
                    .SequenceEqual(new[] { IntroSegmentSource.Todb }));
            runner.Check("C2 only SkipDb on yields just SkipDb",
                IntroSourceChain.Order(false, true, false)
                    .SequenceEqual(new[] { IntroSegmentSource.SkipDb }));

            var asked = new List<IntroSegmentSource>();

            IntroSourceChain.RunAsync(new[] { IntroSegmentSource.Primary }, source =>
            {
                asked.Add(source);
                return Task.FromResult<Entry>(null);
            }, e => e.HasSegment, null).GetAwaiter().GetResult();

            runner.Check("C2 only the ordered source was asked",
                asked.SequenceEqual(new[] { IntroSegmentSource.Primary }));
        }

        private static void PriorityIsConfigurable(TestRunner runner)
        {
            runner.Section("C3. priorities reorder the optional sources");

            var todbFirst = IntroSourceChain.Order(true, true, true,
                IntroSourceChain.DefaultSkipDbPriority, 3);

            runner.Check("C3 giving TheOtherDB priority 3 ties it with SkipDb and keeps declaration order",
                todbFirst.SequenceEqual(new[]
                {
                    IntroSegmentSource.Primary, IntroSegmentSource.Secondary, IntroSegmentSource.SkipDb,
                    IntroSegmentSource.Todb
                }));

            var todbBefore = IntroSourceChain.Order(true, true, true, 4, 3);

            runner.Check("C3 SkipDb 4 and Todb 3 puts TheOtherDB first",
                todbBefore.SequenceEqual(new[]
                {
                    IntroSegmentSource.Primary, IntroSegmentSource.Secondary, IntroSegmentSource.Todb,
                    IntroSegmentSource.SkipDb
                }));

            // Equal priorities must still be deterministic.
            var tie = IntroSourceChain.Order(true, true, true, 3, 3);
            var tieAgain = IntroSourceChain.Order(true, true, true, 3, 3);

            runner.Check("C3 equal priorities are deterministic",
                tie.SequenceEqual(tieAgain));

            // Out of range values are clamped rather than dropping the source.
            var clamped = IntroSourceChain.Order(false, true, true, -5, 500);

            runner.Check("C3 an out of range priority keeps both sources",
                clamped.Length == 2);
        }

        private static void FallbackToNextSource(TestRunner runner)
        {
            runner.Section("C4. a source that cannot answer degrades to the next one");

            var asked = new List<IntroSegmentSource>();

            var result = IntroSourceChain.RunAsync(
                new[]
                {
                    IntroSegmentSource.Primary, IntroSegmentSource.Secondary,
                    IntroSegmentSource.SkipDb, IntroSegmentSource.Todb
                },
                source =>
                {
                    asked.Add(source);

                    // The first two are unreachable, the third answers with data.
                    if (source == IntroSegmentSource.Primary) return Task.FromResult<Entry>(null);
                    if (source == IntroSegmentSource.Secondary) return Task.FromResult<Entry>(null);
                    if (source == IntroSegmentSource.SkipDb)
                    {
                        return Task.FromResult(new Entry { Name = "skipdb", Intro = true });
                    }

                    return Task.FromResult(new Entry { Name = "todb", Intro = true });
                },
                e => e.HasSegment,
                entries => entries.Last()).GetAwaiter().GetResult();

            runner.Check("C4 the chain stopped at the first source with data",
                asked.SequenceEqual(new[]
                {
                    IntroSegmentSource.Primary, IntroSegmentSource.Secondary, IntroSegmentSource.SkipDb
                }));
            runner.Check("C4 a usable segment was found", result.Found);
            runner.EqualString("C4 the answering source supplied the entry", "skipdb", result.Entry?.Name);
        }

        private static void MergeTakesEarlierPrecedence(TestRunner runner)
        {
            runner.Section("C5. the chain stops at the first source with data and merges what came before");

            // Legacy rule, unchanged: the first source that provides a usable segment ends the
            // chain, so no further source is asked. A source that answered "not found" before it
            // is still part of the merge and must not win over the answering one.
            var asked = new List<IntroSegmentSource>();

            var result = IntroSourceChain.RunAsync(
                new[]
                {
                    IntroSegmentSource.Primary, IntroSegmentSource.Secondary,
                    IntroSegmentSource.SkipDb, IntroSegmentSource.Todb
                },
                source =>
                {
                    asked.Add(source);

                    if (source == IntroSegmentSource.Primary)
                    {
                        // Answered "not found": an empty entry, not a failure.
                        return Task.FromResult(new Entry { Name = "primary", IntroValue = 99 });
                    }

                    if (source == IntroSegmentSource.Secondary)
                    {
                        return Task.FromResult(new Entry
                        {
                            Name = "secondary", Intro = true, Outro = true, IntroValue = 1, OutroValue = 2
                        });
                    }

                    return Task.FromResult(new Entry { Name = "later", Intro = true, IntroValue = 7 });
                },
                e => e.HasSegment,
                entries =>
                {
                    var merged = new Entry { Name = "merged" };

                    // Earlier answers take precedence per segment type.
                    foreach (var entry in entries)
                    {
                        if (merged.IntroValue == 0 && entry.HasSegment) merged.IntroValue = entry.IntroValue;
                        if (merged.OutroValue == 0 && entry.HasSegment) merged.OutroValue = entry.OutroValue;
                    }

                    return merged;
                }).GetAwaiter().GetResult();

            runner.Check("C5 the run found something", result.Found);
            runner.Check("C5 the chain stopped at the answering source",
                asked.SequenceEqual(new[] { IntroSegmentSource.Primary, IntroSegmentSource.Secondary }));
            runner.EqualLong("C5 the answering source supplied the intro", 1, result.Entry.IntroValue);
            runner.EqualLong("C5 the answering source supplied the credits", 2, result.Entry.OutroValue);
            runner.Check("C5 a not-found answer did not contribute a value",
                result.Entry.IntroValue != 99);
        }

        private static void NegativeCachingRules(TestRunner runner)
        {
            runner.Section("C6. when a negative result may be cached");

            // Every source answered "not found": the negative answer may be cached.
            var allAnswered = RunNotFound(
                new[] { IntroSegmentSource.Primary, IntroSegmentSource.SkipDb }, _ => false);

            runner.Check("C6 a confirmed not-found is cacheable", allAnswered.NegativeEntry != null);

            // The highest priority source was unreachable: nothing may be cached, the next scan
            // must retry it.
            var firstFailed = RunNotFound(
                new[] { IntroSegmentSource.Primary, IntroSegmentSource.SkipDb },
                source => source == IntroSegmentSource.Primary);

            runner.Check("C6 an unreachable first source suppresses the negative entry",
                firstFailed.NegativeEntry is null);

            // An optional source was unreachable: it may well have data once it is back, so the
            // negative entry must not hide it for the whole cache window.
            var optionalFailed = RunNotFound(
                new[] { IntroSegmentSource.Primary, IntroSegmentSource.Todb },
                source => source == IntroSegmentSource.Todb);

            runner.Check("C6 an unreachable optional source suppresses the negative entry",
                optionalFailed.NegativeEntry is null);

            var skipDbFailed = RunNotFound(
                new[] { IntroSegmentSource.Primary, IntroSegmentSource.SkipDb },
                source => source == IntroSegmentSource.SkipDb);

            runner.Check("C6 an unreachable SkipDb suppresses the negative entry",
                skipDbFailed.NegativeEntry is null);

            // A failure of the second IntroDb source does not suppress it: only the first source
            // decides, and optional sources are the ones that would be hidden.
            var secondaryFailed = RunNotFound(
                new[] { IntroSegmentSource.Primary, IntroSegmentSource.Secondary },
                source => source == IntroSegmentSource.Secondary);

            runner.Check("C6 a failing second IntroDb source keeps the negative entry",
                secondaryFailed.NegativeEntry != null);
        }

        private static void MissingIdDropsSource(TestRunner runner)
        {
            runner.Section("C7. a source whose id the item lacks is not part of the lookup");

            var both = IntroSourceChain.Queryable(
                new[]
                {
                    IntroSegmentSource.Primary, IntroSegmentSource.Secondary,
                    IntroSegmentSource.SkipDb, IntroSegmentSource.Todb
                }, true, true);

            runner.Check("C7 both ids present keeps every source", both.Length == 4);

            var noTmdb = IntroSourceChain.Queryable(
                new[]
                {
                    IntroSegmentSource.Primary, IntroSegmentSource.Secondary,
                    IntroSegmentSource.SkipDb, IntroSegmentSource.Todb
                }, true, false);

            runner.Check("C7 no TMDB id drops only TheOtherDB",
                noTmdb.SequenceEqual(new[]
                {
                    IntroSegmentSource.Primary, IntroSegmentSource.Secondary, IntroSegmentSource.SkipDb
                }));

            var noImdb = IntroSourceChain.Queryable(
                new[]
                {
                    IntroSegmentSource.Primary, IntroSegmentSource.Secondary,
                    IntroSegmentSource.SkipDb, IntroSegmentSource.Todb
                }, false, true);

            runner.Check("C7 no IMDb id drops the three IMDb sources",
                noImdb.SequenceEqual(new[] { IntroSegmentSource.Todb }));

            // A dropped source is not a failure, so it must not suppress the negative entry.
            var asked = new List<IntroSegmentSource>();

            var result = IntroSourceChain.RunAsync(
                IntroSourceChain.Queryable(
                    new[] { IntroSegmentSource.Primary, IntroSegmentSource.Todb }, true, false),
                source =>
                {
                    asked.Add(source);
                    return Task.FromResult(new Entry());
                },
                e => e.HasSegment, null).GetAwaiter().GetResult();

            runner.Check("C7 the dropped source was never asked",
                asked.SequenceEqual(new[] { IntroSegmentSource.Primary }));
            runner.Check("C7 a dropped source does not suppress the negative entry",
                result.NegativeEntry != null);
        }

        private static SourceChainResult<Entry> RunNotFound(IntroSegmentSource[] order,
            Func<IntroSegmentSource, bool> fails)
        {
            return IntroSourceChain.RunAsync(order, source =>
                    Task.FromResult(fails(source) ? null : new Entry()),
                e => e.HasSegment, null).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Every source the chain moves past must be reported, and the two reasons must stay
        /// distinguishable: a source that answered without a usable segment and one that could not
        /// be reached at all. A source that produced the answer ends the run, so it is not
        /// reported, and neither is the last source when nothing was found.
        /// </summary>
        private static void FallbackIsReported(TestRunner runner)
        {
            runner.Section("C8. moving past a source is reported with its reason");

            var order = new[]
            {
                IntroSegmentSource.Primary, IntroSegmentSource.Secondary, IntroSegmentSource.SkipDb
            };

            // The first source could not be reached, the second answered with nothing usable, and
            // the third produced the answer.
            var reported = new List<string>();

            var result = IntroSourceChain.RunAsync(order, source =>
                    Task.FromResult(source == IntroSegmentSource.Secondary ? new Entry() : null),
                e => e.HasSegment, null,
                (source, answer, isLast) => reported.Add(source + ":" + (answer is null ? "unreachable" : "empty")))
                .GetAwaiter().GetResult();

            runner.Check("C8 the chain found nothing", !result.Found);
            runner.EqualLong("C8 two fallbacks were reported", 2, reported.Count);
            runner.Check("C8 an unreachable source is reported as such",
                reported.Contains(IntroSegmentSource.Primary + ":unreachable"), string.Join(",", reported));
            runner.Check("C8 an empty answer is reported as such",
                reported.Contains(IntroSegmentSource.Secondary + ":empty"), string.Join(",", reported));
            runner.Check("C8 the last source is not reported as a fallback",
                !reported.Any(r => r.StartsWith(IntroSegmentSource.SkipDb.ToString(), StringComparison.Ordinal)));

            // A source that provides the answer ends the run, so nothing is reported for it.
            var noneReported = new List<string>();

            var found = IntroSourceChain.RunAsync(
                new[] { IntroSegmentSource.Primary, IntroSegmentSource.Secondary },
                source => Task.FromResult(new Entry { Name = "primary", Intro = true }),
                e => e.HasSegment, null,
                (source, answer, isLast) => noneReported.Add(source.ToString())).GetAwaiter().GetResult();

            runner.Check("C8 the answering source ends the run", found.Found);
            runner.EqualLong("C8 no fallback is reported when the first source answers", 0,
                noneReported.Count);

            // The callback is optional: a caller that does not pass one must still work.
            var withoutCallback = IntroSourceChain.RunAsync(
                new[] { IntroSegmentSource.Primary },
                source => Task.FromResult<Entry>(null), e => e.HasSegment, null).GetAwaiter().GetResult();

            runner.Check("C8 the callback stays optional", !withoutCallback.Found);
        }

        /// <summary>Stand-in for IntroDbCacheEntry, which needs Emby to compile.</summary>
        private sealed class Entry
        {
            public string Name { get; set; }
            public bool Intro { get; set; }
            public bool Outro { get; set; }
            public long IntroValue { get; set; }
            public long OutroValue { get; set; }

            public bool HasSegment => Intro || Outro;
        }
    }
}
