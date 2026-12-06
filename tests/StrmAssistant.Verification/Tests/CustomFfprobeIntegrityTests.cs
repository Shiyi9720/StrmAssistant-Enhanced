using System;
using System.IO;
using System.Linq;
using StrmAssistant.Common;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// Regression coverage for P2-30: the static ffprobe download URL must stay pinned to an
    /// immutable commit instead of a moving branch, every supported platform must have a
    /// compiled-in SHA256, and the archive hash helper must produce the standard digest.
    /// </summary>
    internal static class CustomFfprobeIntegrityTests
    {
        public static void Run(TestRunner runner)
        {
            UrlIsPinnedToCommit(runner);
            EveryPlatformHasChecksum(runner);
            Sha256MatchesKnownVectors(runner);
            SizeLimitIsBounded(runner);
        }

        private static void UrlIsPinnedToCommit(TestRunner runner)
        {
            runner.Section("ffprobe integrity - download URL uses an immutable commit");

            var url = string.Format(CustomFfprobeApi.StaticFfprobeUrl, "linux_x64");

            runner.Check("url embeds the pinned 40-char commit",
                url.Contains("4728021cb8e1adc1862829d8b4de960fe15474d4"));
            runner.Check("url no longer follows the main branch", !url.Contains("/main/"));
            runner.EqualString("url layout",
                "https://raw.githubusercontent.com/sjtuross/StrmAssistant.Releases/" +
                "4728021cb8e1adc1862829d8b4de960fe15474d4/static-ffprobe/linux_x64/" +
                "ffprobe_9.0.2.zip", url);
        }

        private static void EveryPlatformHasChecksum(TestRunner runner)
        {
            runner.Section("ffprobe integrity - every platform has a compiled-in SHA256");

            var platforms = new[] { "linux_x64", "linux_arm64", "osx_x64", "osx_arm64", "win_x64" };

            runner.EqualLong("five supported platforms are covered", platforms.Length,
                CustomFfprobeApi.StaticFfprobeSha256.Count);

            foreach (var platform in platforms)
            {
                runner.Check(platform + " has a checksum",
                    CustomFfprobeApi.StaticFfprobeSha256.TryGetValue(platform, out var hash) &&
                    hash.Length == 64 && hash.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')));
            }
        }

        private static void Sha256MatchesKnownVectors(TestRunner runner)
        {
            runner.Section("ffprobe integrity - SHA256 helper matches the standard digests");

            var directory = Path.Combine(Path.GetTempPath(), "strmassistant-verification-" +
                                                             Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);

            try
            {
                var abcPath = Path.Combine(directory, "abc.bin");
                var emptyPath = Path.Combine(directory, "empty.bin");

                File.WriteAllText(abcPath, "abc");
                File.WriteAllBytes(emptyPath, Array.Empty<byte>());

                runner.EqualString("sha256('abc')", "ba7816bf8f01cfea414140de5dae2223" +
                                                    "b00361a396177a9cb410ff61f20015ad",
                    CustomFfprobeApi.ComputeSha256(abcPath));
                runner.EqualString("sha256('')", "e3b0c44298fc1c149afbf4c8996fb924" +
                                                 "27ae41e4649b934ca495991b7852b855",
                    CustomFfprobeApi.ComputeSha256(emptyPath));
            }
            finally
            {
                try
                {
                    Directory.Delete(directory, true);
                }
                catch (Exception)
                {
                    // best effort cleanup only
                }
            }
        }

        private static void SizeLimitIsBounded(TestRunner runner)
        {
            runner.Section("ffprobe integrity - download size limit is bounded");

            runner.EqualLong("archive size limit is 100 MB", 100L * 1024 * 1024,
                CustomFfprobeApi.MaxStaticFfprobeArchiveBytes);
        }
    }
}