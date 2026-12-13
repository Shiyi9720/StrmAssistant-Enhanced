using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// Regression coverage for issue #3 (拼音无效) at the index level: what the index actually
    /// stores for a polyphonic title and which tier a user query hits. The existing
    /// SearchPinyinTests pin SearchTextHelper's spellings; these tests go through
    /// BuildIndexedItem -> BuildLookup -> FindMatches, the same path the plugin uses, so they fail
    /// if a reading stops being written to the index or if a query stops reaching it.
    /// </summary>
    internal static class SearchIndexMatchTests
    {
        public static void Run(TestRunner runner)
        {
            BothReadingsStored(runner);
            ReportedQueriesHitExact(runner);
            OtherPolyphone(runner);
            MixedLatinAndChinese(runner);
            UnrelatedQueryMisses(runner);
            AliasAndPrefixStillWork(runner);
        }

        private static SearchIndexEntry Entry(long id, string name, int? year = null,
            params string[] aliases)
        {
            return new SearchIndexEntry
            {
                Id = id,
                Name = name,
                Type = "Movie",
                Year = year,
                Aliases = aliases.ToList()
            };
        }

        private static IndexedItem[] Snapshot(params SearchIndexEntry[] entries)
        {
            return entries.Select(SearchIndexCore.BuildIndexedItem).ToArray();
        }

        private static List<IndexMatch> Find(IndexedItem[] snapshot, string query)
        {
            var lookup = SearchIndexCore.BuildLookup(snapshot, false);
            var options = new SearchMatchOptions
            {
                EnableChineseSearch = true,
                PinyinSearch = true,
                ConversionSearch = true,
                AliasSearch = true,
                SmartRanking = true,
                EnableSingleCharacterSearch = false
            };

            bool cancelled;
            var matches = SearchIndexCore.FindMatches(snapshot, lookup, query, options,
                CancellationToken.None, out cancelled);

            if (cancelled) throw new InvalidOperationException("matcher cancelled unexpectedly");

            return matches;
        }

        private static bool HasKey(IndexedItem item, SearchKeyKind kind, string key)
        {
            return item.Keys.Any(k => k.Kind == (byte)kind &&
                                      string.Equals(k.Key, key, StringComparison.Ordinal));
        }

        private static void ExpectExact(TestRunner runner, IndexedItem[] snapshot, string query,
            string expectedName)
        {
            var matches = Find(snapshot, query);
            var hit = matches.FirstOrDefault(m => m.Name == expectedName);

            runner.Check("query [" + query + "] hits " + expectedName,
                hit != null,
                "matches=" + string.Join(",", matches.Select(m => m.Name)));
            runner.EqualLong("query [" + query + "] tier", SearchIndexCore.TierExact,
                hit == null ? -1 : hit.Tier);
        }

        /// <summary>
        /// 凡人修仙传 must be indexed with the full pinyin and the initials of both readings of
        /// 传. A missing key here means the user's spelling can never match.
        /// </summary>
        private static void BothReadingsStored(TestRunner runner)
        {
            runner.Section("I1. 凡人修仙传 indexes chuan and zhuan as full pinyin and initials");

            var item = SearchIndexCore.BuildIndexedItem(Entry(1, "凡人修仙传", 2020));

            runner.Check("I1 full pinyin chuan", HasKey(item, SearchKeyKind.Pinyin,
                "fanrenxiuxianchuan"));
            runner.Check("I1 full pinyin zhuan", HasKey(item, SearchKeyKind.Pinyin,
                "fanrenxiuxianzhuan"));
            runner.Check("I1 initials chuan", HasKey(item, SearchKeyKind.Initials, "frxxc"));
            runner.Check("I1 initials zhuan", HasKey(item, SearchKeyKind.Initials, "frxxz"));
            runner.Check("I1 pinyin keys flagged Chinese", item.Keys
                .Where(k => k.Kind == (byte)SearchKeyKind.Pinyin ||
                            k.Kind == (byte)SearchKeyKind.Initials)
                .All(k => (k.Flags & KeyFlags.Chinese) != 0));
        }

        /// <summary>The four spellings the user named, plus the Chinese title itself.</summary>
        private static void ReportedQueriesHitExact(TestRunner runner)
        {
            runner.Section("I2. frxxz / frxxc / fanrenxiuxianzhuan / fanrenxiuxianchuan hit exact");

            var snapshot = Snapshot(Entry(1, "凡人修仙传", 2020));

            ExpectExact(runner, snapshot, "frxxz", "凡人修仙传");
            ExpectExact(runner, snapshot, "frxxc", "凡人修仙传");
            ExpectExact(runner, snapshot, "fanrenxiuxianzhuan", "凡人修仙传");
            ExpectExact(runner, snapshot, "fanrenxiuxianchuan", "凡人修仙传");
            ExpectExact(runner, snapshot, "凡人修仙传", "凡人修仙传");
            ExpectExact(runner, snapshot, "FrXxZ", "凡人修仙传");
        }

        private static void OtherPolyphone(TestRunner runner)
        {
            runner.Section("I3. 重案六组 indexes zhong and chong readings");

            var snapshot = Snapshot(Entry(2, "重案六组", 2001));
            var item = snapshot[0];

            runner.Check("I3 dictionary pinyin zhong", HasKey(item, SearchKeyKind.Pinyin,
                "zhonganliuzu"));
            runner.Check("I3 alternate pinyin chong", HasKey(item, SearchKeyKind.Pinyin,
                "chonganliuzu"));
            runner.Check("I3 initials zalz", HasKey(item, SearchKeyKind.Initials, "zalz"));
            runner.Check("I3 initials calz", HasKey(item, SearchKeyKind.Initials, "calz"));

            ExpectExact(runner, snapshot, "zalz", "重案六组");
            ExpectExact(runner, snapshot, "calz", "重案六组");
            ExpectExact(runner, snapshot, "chonganliuzu", "重案六组");
        }

        /// <summary>
        /// A title that mixes Latin and Chinese used to index mixed-case spellings
        /// ("SpiderManzzxc"), which no query could match because queries are compacted to
        /// lower case. Every pinyin/initials key must already be lower case.
        /// </summary>
        private static void MixedLatinAndChinese(TestRunner runner)
        {
            runner.Section("I4. Spider-Man 蜘蛛侠传 keys are query-compactable");

            var snapshot = Snapshot(Entry(3, "Spider-Man 蜘蛛侠传", 2018));
            var item = snapshot[0];

            var pinyinAndInitials = item.Keys
                .Where(k => k.Kind == (byte)SearchKeyKind.Pinyin ||
                            k.Kind == (byte)SearchKeyKind.Initials)
                .ToList();

            runner.Check("I4 pinyin and initials keys exist", pinyinAndInitials.Count > 0);
            runner.Check("I4 all keys lower case", pinyinAndInitials.All(k =>
                string.Equals(k.Key, k.Key.ToLowerInvariant(), StringComparison.Ordinal)));

            ExpectExact(runner, snapshot, "spidermanzzxz", "Spider-Man 蜘蛛侠传");
            ExpectExact(runner, snapshot, "zzxz", "Spider-Man 蜘蛛侠传");
            ExpectExact(runner, snapshot, "spidermanzhizhuxiazhuan", "Spider-Man 蜘蛛侠传");
        }

        private static void UnrelatedQueryMisses(TestRunner runner)
        {
            runner.Section("I5. an unrelated query does not match the indexed title");

            var snapshot = Snapshot(
                Entry(1, "凡人修仙传", 2020),
                Entry(2, "吞噬星空", 2020));

            var matches = Find(snapshot, "frxxz");

            runner.EqualLong("I5 exactly one match", 1, matches.Count);
            runner.EqualString("I5 match is the right title", "凡人修仙传",
                matches.Count == 0 ? null : matches[0].Name);

            runner.EqualLong("I5 tsxk matches only 吞噬星空", 1, Find(snapshot, "tsxk").Count);
            runner.EqualString("I5 tsxk title", "吞噬星空", Find(snapshot, "tsxk").FirstOrDefault()?.Name);
        }

        private static void AliasAndPrefixStillWork(TestRunner runner)
        {
            runner.Section("I6. aliases get pinyin keys and prefixes still match");

            var snapshot = Snapshot(Entry(4, "某部电影", 2019, "雷霆万钧"));

            // Alias spellings are written as ordinary Pinyin/Initials keys; the Alias kind
            // marks the compacted alias text itself.
            runner.Check("I6 alias pinyin indexed", HasKey(snapshot[0], SearchKeyKind.Pinyin,
                "leitingwanjun"));
            runner.Check("I6 alias initials indexed", HasKey(snapshot[0], SearchKeyKind.Initials,
                "ltwj"));

            var aliasMatches = Find(snapshot, "ltwj");
            runner.EqualLong("I6 alias initials match", 1, aliasMatches.Count);

            // A pinyin prefix must match the title it starts and nothing else.
            var two = Snapshot(Entry(4, "某部电影", 2019, "雷霆万钧"), Entry(1, "凡人修仙传", 2020));
            var prefix = Find(two, "fanren");

            runner.EqualLong("I6 pinyin prefix matches one title", 1, prefix.Count);
            runner.EqualString("I6 pinyin prefix title", "凡人修仙传",
                prefix.FirstOrDefault()?.Name);
            runner.EqualLong("I6 pinyin prefix tier", SearchIndexCore.TierPrefix,
                prefix.FirstOrDefault()?.Tier ?? -1);
        }
    }
}
