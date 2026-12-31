using System;
using System.Globalization;

namespace StrmAssistant.Verification
{
    internal static class Program
    {
        private static int Main()
        {
            var runner = new TestRunner();

            Console.WriteLine("StrmAssistant verification");
            Console.WriteLine("Started: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            Console.WriteLine("Runtime: " + Environment.Version);
            Console.WriteLine("BaseDirectory: " + AppContext.BaseDirectory);

            RunGroup(runner, "LruCache", LruCacheTests.Run);
            RunGroup(runner, "ItemIdNormalizer", ItemIdNormalizerTests.Run);
            RunGroup(runner, "ResumePositionMath", ResumePositionMathTests.Run);
            RunGroup(runner, "SourceBackoff", SourceBackoffTests.Run);
            RunGroup(runner, "SkipDbParser", SkipDbParserTests.Run);
            RunGroup(runner, "TodbParser", TodbParserTests.Run);
            RunGroup(runner, "IntroSourceChain", IntroSourceChainTests.Run);
            RunGroup(runner, "DvP7Api", DvP7Tests.Run);
            RunGroup(runner, "SourceBackoffHttp", SourceBackoffHttpTests.Run);
            RunGroup(runner, "DvP7DetectAsync", DvP7DetectTests.Run);
            RunGroup(runner, "ProbeExitCode", ProbeExitCodeTests.Run);
            RunGroup(runner, "ResumeSequence", ResumeSequenceTests.Run);
            RunGroup(runner, "SatelliteResourceManager", SatelliteResourceTests.Run);
            RunGroup(runner, "SatelliteNegativeCache", SatelliteNegativeCacheTests.Run);
            RunGroup(runner, "SearchPinyin", SearchPinyinTests.Run);
            RunGroup(runner, "SearchIndexMatch", SearchIndexMatchTests.Run);
            RunGroup(runner, "ChineseSearchScript", ChineseSearchScriptTests.Run);
            RunGroup(runner, "OverrideImageMatcher", OverrideImageMatcherTests.Run);
            RunGroup(runner, "MediaInfoQueueAdmission", MediaInfoQueueAdmissionTests.Run);
            RunGroup(runner, "LibraryScopeParser", LibraryScopeParserTests.Run);
            RunGroup(runner, "DoubanRatingPruner", DoubanRatingPrunerTests.Run);
            RunGroup(runner, "MediaRootsCachePolicy", MediaRootsCachePolicyTests.Run);
            RunGroup(runner, "SingleCharacterSearchPolicy", SingleCharacterSearchPolicyTests.Run);
            RunGroup(runner, "ThumbnailRefreshSignature", ThumbnailRefreshSignatureTests.Run);
            RunGroup(runner, "ScheduledTaskFailurePolicy", ScheduledTaskFailurePolicyTests.Run);
            RunGroup(runner, "PluginUpdateInstaller", PluginUpdateInstallerTests.Run);
            RunGroup(runner, "DiscMainVideoResolver", DiscMainVideoResolverTests.Run);
            RunGroup(runner, "MetadataDiff", MetadataDiffTests.Run);
            RunGroup(runner, "ProviderSearchKeys", ProviderSearchKeysTests.Run);
            RunGroup(runner, "TagListMatcher", TagListMatcherTests.Run);
            RunGroup(runner, "DashboardStats", DashboardStatsTests.Run);
            RunGroup(runner, "PersonRefreshRules", PersonRefreshRulesTests.Run);
            RunGroup(runner, "DoubanCastRules", DoubanCastRulesTests.Run);
            RunGroup(runner, "LocalMetadataPatcher", LocalMetadataPatcherTests.Run);
            RunGroup(runner, "CertificationFallback", CertificationFallbackTests.Run);
            RunGroup(runner, "LocalMetadataItemRules", LocalMetadataItemRulesTests.Run);
            RunGroup(runner, "LocalMetadataCapture", LocalMetadataCaptureTests.Run);
            RunGroup(runner, "Discover", DiscoverTests.Run);
            RunGroup(runner, "ExternalAudioPlan", ExternalAudioPlanTests.Run);
            RunGroup(runner, "UiBehaviorFlags", UiBehaviorFlagsTests.Run);
            RunGroup(runner, "PluginVersionText", PluginVersionTextTests.Run);
            RunGroup(runner, "ModAvailability", ModAvailabilityTests.Run);
            RunGroup(runner, "J16ProxyContentType", J16ProxyContentTypeTests.Run);
            RunGroup(runner, "Socks5", Socks5Tests.Run);
            RunGroup(runner, "Socks5EndToEnd", Socks5EndToEndTests.Run);
            RunGroup(runner, "Socks5RealProxy", Socks5RealProxyTests.Run);
            RunGroup(runner, "BlackBar", BlackBarTests.Run);
            RunGroup(runner, "QueueDispatch", QueueDispatchTests.Run);
            RunGroup(runner, "WorkerStopSignal", WorkerStopSignalTests.Run);
            RunGroup(runner, "CustomFfprobeIntegrity", CustomFfprobeIntegrityTests.Run);
            RunGroup(runner, "EmbyWebAsset", EmbyWebAssetTests.Run);
            RunGroup(runner, "RequestAuthorization", RequestAuthorizationTests.Run);
            RunGroup(runner, "AdminOnlyGate", AdminOnlyGateTests.Run);
            RunGroup(runner, "ServiceGuardContract", ServiceGuardContractTests.Run);

            return runner.Finish();
        }

        private static void RunGroup(TestRunner runner, string name, Action<TestRunner> group)
        {
            try
            {
                group(runner);
            }
            catch (Exception ex)
            {
                runner.Check(name + " group crashed", false, ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    internal sealed class TestRunner
    {
        private int _pass;
        private int _fail;
        private int _skip;

        public void Section(string name)
        {
            Console.WriteLine();
            Console.WriteLine("== " + name + " ==");
        }

        public void Check(string name, bool ok, string detail = null)
        {
            if (ok)
            {
                _pass++;
                Console.WriteLine("[PASS] " + name);
            }
            else
            {
                _fail++;
                Console.WriteLine("[FAIL] " + name + (string.IsNullOrEmpty(detail) ? "" : " - " + detail));
            }
        }

        public void Skip(string name, string reason)
        {
            _skip++;
            Console.WriteLine("[SKIP] " + name + " - " + reason);
        }

        public void EqualLong(string name, long expected, long actual)
        {
            Check(name, expected == actual, "expected " + expected + ", actual " + actual);
        }

        public void EqualString(string name, string expected, string actual)
        {
            Check(name, string.Equals(expected, actual, StringComparison.Ordinal),
                "expected '" + (expected ?? "<null>") + "', actual '" + (actual ?? "<null>") + "'");
        }

        public int Finish()
        {
            Console.WriteLine();
            Console.WriteLine("SUMMARY: " + _pass + " passed, " + _fail + " failed, " + _skip +
                              " skipped");

            return _fail == 0 ? 0 : 1;
        }
    }
}
