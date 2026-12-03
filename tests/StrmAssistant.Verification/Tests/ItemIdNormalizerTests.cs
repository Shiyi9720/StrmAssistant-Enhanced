using StrmAssistant.Common;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// Emby item ids reach the shortcut endpoints from scripts and old bookmarks. The resolver
    /// must accept the numeric ids the API returns and both GUID spellings, and reject anything
    /// else without throwing.
    /// </summary>
    internal static class ItemIdNormalizerTests
    {
        public static void Run(TestRunner runner)
        {
            runner.Section("item id - numeric form");

            runner.Check("numeric id is accepted", ItemIdNormalizer.TryNormalize("8", out var numeric));
            runner.EqualString("numeric id is unchanged", "8", numeric);
            runner.Check("leading zeros are accepted", ItemIdNormalizer.TryNormalize("0008", out var padded));
            runner.EqualString("leading zeros are unchanged", "0008", padded);

            runner.Section("item id - GUID forms");

            const string n = "5a637e4b896d38ce4df01ffa868956b7";
            const string d = "5a637e4b-896d-38ce-4df0-1ffa868956b7";

            runner.Check("N-format GUID is accepted", ItemIdNormalizer.TryNormalize(n, out var fromN));
            runner.EqualString("N-format GUID is unchanged", n, fromN);
            runner.Check("D-format GUID is accepted", ItemIdNormalizer.TryNormalize(d, out var fromD));
            runner.EqualString("D-format GUID is normalized to N", n, fromD);
            runner.Check("uppercase GUID is accepted",
                ItemIdNormalizer.TryNormalize(d.ToUpperInvariant(), out var upper));
            runner.EqualString("uppercase GUID is normalized to lowercase N", n, upper);

            runner.Section("item id - malformed values");

            runner.Check("null is rejected", !ItemIdNormalizer.TryNormalize(null, out _));
            runner.Check("empty is rejected", !ItemIdNormalizer.TryNormalize(string.Empty, out _));
            runner.Check("whitespace is rejected", !ItemIdNormalizer.TryNormalize("   ", out _));
            runner.Check("deadbeef is rejected", !ItemIdNormalizer.TryNormalize("deadbeef", out _));
            runner.Check("negative number is rejected", !ItemIdNormalizer.TryNormalize("-1", out _));
            runner.Check("mixed alphanumeric is rejected", !ItemIdNormalizer.TryNormalize("123abc", out _));
        }
    }
}
