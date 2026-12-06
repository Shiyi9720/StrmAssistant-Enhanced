using StrmAssistant.Common;

namespace StrmAssistant.Verification
{
    internal static class SkipDbParserTests
    {
        public static void Run(TestRunner runner)
        {
            IntroAndOutro(runner);
            ConfidenceToPercent(runner);
            OutOfRangeFilter(runner);
            OpenEndedOutro(runner);
            SentinelsAndInvalidRanges(runner);
            NullAndEmpty(runner);
            RequestUrl(runner);
            RealResponseShape(runner);
        }

        private static SkipDbSegments Wrap(SkipDbSegment intro = null, SkipDbSegment outro = null)
        {
            return new SkipDbSegments
            {
                segments = new SkipDbSegmentMap { intro = intro, outro = outro }
            };
        }

        private static void IntroAndOutro(TestRunner runner)
        {
            runner.Section("B1. intro and outro are read in milliseconds");

            var result = SkipDbParser.Parse(Wrap(
                new SkipDbSegment { start_ms = 15000, end_ms = 105000, confidence = 0.92 },
                new SkipDbSegment { start_ms = 1320000, end_ms = 1380000, confidence = 0.6 }), true);

            runner.Check("B1 Found is true", result.Found);
            runner.EqualLong("B1 intro start", 15000, result.IntroStartMs);
            runner.EqualLong("B1 intro end", 105000, result.IntroEndMs);
            runner.EqualLong("B1 outro start", 1320000, result.OutroStartMs);
            runner.EqualLong("B1 outro end", 1380000, result.OutroEndMs);
            runner.Check("B1 outro is not open", !result.OutroEndOpen);
        }

        private static void ConfidenceToPercent(TestRunner runner)
        {
            runner.Section("B2. confidence 0..1 is kept as a 0..1 fraction");

            var result = SkipDbParser.Parse(Wrap(
                new SkipDbSegment { start_ms = 1000, end_ms = 2000, confidence = 0.85 }), true);

            runner.Check("B2 confidence 0.85 stays 0.85",
                System.Math.Abs(result.IntroConfidence - 0.85) < 0.001,
                "actual " + result.IntroConfidence);
        }

        private static void OutOfRangeFilter(TestRunner runner)
        {
            runner.Section("B3. out-of-range segments are rejected when asked");

            var response = Wrap(
                new SkipDbSegment { start_ms = 1000, end_ms = 2000, match = "out-of-range" },
                new SkipDbSegment { start_ms = 5000, end_ms = 6000, match = "exact" });

            var strict = SkipDbParser.Parse(response, true);
            runner.Check("B3 strict drops out-of-range intro", !strict.HasIntro());
            runner.Check("B3 strict keeps exact outro", strict.HasOutro());

            var lenient = SkipDbParser.Parse(response, false);
            runner.Check("B3 lenient keeps out-of-range intro", lenient.HasIntro());
        }

        private static void OpenEndedOutro(TestRunner runner)
        {
            runner.Section("B4. a missing outro end means run to the end of the media");

            var result = SkipDbParser.Parse(Wrap(
                null, new SkipDbSegment { start_ms = 1200000, end_ms = null }), true);

            runner.Check("B4 open outro is detected", result.HasOutro());
            runner.Check("B4 OutroEndOpen is true", result.OutroEndOpen);
            runner.EqualLong("B4 outro start", 1200000, result.OutroStartMs);
        }

        private static void SentinelsAndInvalidRanges(TestRunner runner)
        {
            runner.Section("B5. 0/0 sentinels and non-increasing ranges are dropped");

            var sentinel = SkipDbParser.Parse(Wrap(
                new SkipDbSegment { start_ms = 0, end_ms = 0 },
                new SkipDbSegment { start_ms = 0, end_ms = 0 }), true);

            runner.Check("B5 0/0 result is not Found", !sentinel.Found);

            var inverted = SkipDbParser.Parse(Wrap(
                new SkipDbSegment { start_ms = 9000, end_ms = 9000 }), true);

            runner.Check("B5 equal start/end intro is dropped", !inverted.HasIntro());

            var missingEnd = SkipDbParser.Parse(Wrap(
                new SkipDbSegment { start_ms = 9000, end_ms = null }), true);

            runner.Check("B5 intro without end is dropped", !missingEnd.HasIntro());
        }

        private static void NullAndEmpty(TestRunner runner)
        {
            runner.Section("B6. null response and empty segments are not found");

            runner.Check("B6 null response is not Found", !SkipDbParser.Parse(null, true).Found);
            runner.Check("B6 empty response is not Found", !SkipDbParser.Parse(new SkipDbSegments(), true).Found);
            runner.Check("B6 empty segments map is not Found",
                !SkipDbParser.Parse(new SkipDbSegments { segments = new SkipDbSegmentMap() }, true).Found);
        }

        private static void RequestUrl(TestRunner runner)
        {
            runner.Section("B7. segments URL has the /api prefix and the right params");

            var ep = SkipDbEndpoints.BuildSegmentsUrl("tt0386676", 1, 2, false, null);
            runner.EqualString("B7 episode url",
                "https://api.skipdb.tv/api/segments?imdb_id=tt0386676&season=1&episode=2", ep);

            var withDur = SkipDbEndpoints.BuildSegmentsUrl("tt0386676", 1, 1, false, 150);
            runner.Check("B7 duration is appended", withDur.EndsWith("&duration=150"), withDur);

            var movie = SkipDbEndpoints.BuildSegmentsUrl("tt0110912", null, null, true, null);
            runner.EqualString("B7 movie url omits season/episode",
                "https://api.skipdb.tv/api/segments?imdb_id=tt0110912", movie);
        }

        // The live response nests segments under "segments"; this locks the DTO shape against
        // the real payload (the flat shape used to silently parse to an empty result).
        private static void RealResponseShape(TestRunner runner)
        {
            runner.Section("B8. real SkipDB payload deserializes and parses");

            const string json =
                "{\"imdb_id\":\"tt0386676\",\"season\":1,\"episode\":1,\"segments\":{" +
                "\"intro\":{\"start_ms\":1400,\"end_ms\":31400,\"adjusted\":false,\"offset_ms\":0," +
                "\"match\":\"agnostic\",\"confidence\":0.75}," +
                "\"recap\":null," +
                "\"outro\":{\"start_ms\":1353000,\"end_ms\":1400000,\"adjusted\":false,\"offset_ms\":0," +
                "\"match\":\"agnostic\",\"confidence\":0.75}," +
                "\"preview\":null},\"intro_length_estimate_ms\":30850}";

            var dto = System.Text.Json.JsonSerializer.Deserialize<SkipDbSegments>(json);
            runner.Check("B8 dto deserializes", dto != null);
            runner.Check("B8 nested intro is present", dto?.segments?.intro != null);

            var result = SkipDbParser.Parse(dto, true);
            runner.Check("B8 Found is true", result.Found);
            runner.EqualLong("B8 intro start", 1400, result.IntroStartMs);
            runner.EqualLong("B8 intro end", 31400, result.IntroEndMs);

            var withoutDuration = SkipDbEndpoints.BuildSegmentsUrl("tt0386676", 1, 1, false, null);
            runner.Check("B8 no duration when duration matching is off",
                !withoutDuration.Contains("duration="), withoutDuration);
        }
    }
}
