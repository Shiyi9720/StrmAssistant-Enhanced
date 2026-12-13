using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace StrmAssistant.Common
{
    /// <summary>
    /// The Emby-free core of the Chinese search index: key generation, the in-memory lookup and
    /// the query matcher. Everything here works on plain strings and arrays, so the verification
    /// project links this file directly and asserts what the index stores and which tier a query
    /// hits. <see cref="SearchIndexService"/> owns the Emby side (reading the library, persisting
    /// the index, status reporting).
    /// </summary>
    internal static class SearchIndexCore
    {
        public const int TierExact = 0;
        public const int TierPrefix = 1;
        public const int TierContains = 2;
        public const int TierFuzzy = 3;

        private const int MaxWeakCandidates = 4000;
        private const int MaxFuzzyChecks = 20000;
        private const int MaxBigramPostings = 8000000;

        internal static IndexedItem BuildIndexedItem(SearchIndexEntry entry)
        {
            var keys = new List<IndexedKey>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void AddKey(string key, SearchKeyKind kind, bool chinese)
            {
                if (string.IsNullOrEmpty(key)) return;

                var identity = ((byte)kind).ToString() + ":" + key;

                if (!seen.Add(identity)) return;

                keys.Add(new IndexedKey
                {
                    Key = key,
                    Kind = (byte)kind,
                    Flags = chinese ? KeyFlags.Chinese : (byte)0
                });
            }

            void AddTitle(string title, SearchKeyKind kind, bool includeYear = true)
            {
                if (string.IsNullOrWhiteSpace(title)) return;

                var chinese = SearchTextHelper.HasChinese(title);
                var variants = new HashSet<string>(StringComparer.Ordinal)
                {
                    SearchTextHelper.Compact(title),
                    SearchTextHelper.Compact(SearchTextHelper.ToSimplified(title)),
                    SearchTextHelper.Compact(SearchTextHelper.ToTraditional(title))
                };

                foreach (var variant in variants)
                {
                    AddKey(variant, kind, chinese);
                }

                var pinyinSources = new HashSet<string>(StringComparer.Ordinal)
                {
                    title,
                    SearchTextHelper.ExtractChinese(title)
                };

                foreach (var pinyinSource in pinyinSources)
                {
                    // Polyphonic characters are indexed with every reading, not just the one
                    // the phrase dictionary picks. Otherwise a valid spelling such as
                    // "fanrenxiuxianzhuan"/"frxxz" for 凡人修仙传 (indexed as ...chuan/frxxc)
                    // never matches: initials deliberately have no fuzzy fallback.
                    foreach (var variant in SearchTextHelper.GetPinyinVariants(pinyinSource))
                    {
                        AddKey(variant.Pinyin, SearchKeyKind.Pinyin, true);

                        if (!string.IsNullOrEmpty(variant.Initials) &&
                            variant.Initials != variant.Pinyin)
                        {
                            AddKey(variant.Initials, SearchKeyKind.Initials, true);
                        }
                    }
                }

                if (includeYear && entry.Year.HasValue)
                {
                    AddKey(SearchTextHelper.Compact(title) + entry.Year.Value, SearchKeyKind.Year, chinese);
                }
            }

            AddTitle(entry.Name, SearchKeyKind.Name);

            if (!string.IsNullOrEmpty(entry.OriginalTitle) &&
                !string.Equals(entry.OriginalTitle, entry.Name, StringComparison.Ordinal))
            {
                AddTitle(entry.OriginalTitle, SearchKeyKind.OriginalTitle);
            }

            if (!string.IsNullOrEmpty(entry.SortName) &&
                !string.Equals(entry.SortName, entry.Name, StringComparison.Ordinal))
            {
                AddTitle(entry.SortName, SearchKeyKind.SortName);
            }

            foreach (var alias in entry.Aliases ?? Enumerable.Empty<string>())
            {
                AddTitle(alias, SearchKeyKind.Alias);
            }

            foreach (var actor in entry.People ?? Enumerable.Empty<string>())
            {
                AddTitle(actor, SearchKeyKind.Actor, false);
            }

            foreach (var providerId in entry.ProviderIds ?? Enumerable.Empty<KeyValuePair<string, string>>())
            {
                // Bare id plus provider-prefixed aliases (douban1291546, bgm123456, tmdb550...).
                // A user typing "douban:1291546" compacts to the same key, so the prefix works
                // without a separate query parser.
                foreach (var key in ProviderSearchKeys.KeysFor(providerId.Key, providerId.Value))
                {
                    AddKey(key, SearchKeyKind.ExternalId, false);
                }
            }

            return new IndexedItem
            {
                Entry = entry,
                Keys = keys.ToArray()
            };
        }

        internal static SearchLookup BuildLookup(IndexedItem[] snapshot, bool includeUnigrams)
        {
            var exact = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var prefix = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var bigrams = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            var unigrams = includeUnigrams
                ? new Dictionary<string, List<int>>(StringComparer.Ordinal)
                : null;
            var bigramPostings = 0L;
            var unigramPostings = 0L;
            var bigramsEnabled = true;
            var unigramsEnabled = includeUnigrams;

            for (var index = 0; index < snapshot.Length; index++)
            {
                var keys = snapshot[index].Keys ?? Array.Empty<IndexedKey>();

                foreach (var key in keys)
                {
                    var text = key.Key;

                    if (string.IsNullOrEmpty(text)) continue;

                    AddPosting(exact, text, index);
                    AddPosting(prefix, text.Substring(0, 1), index);

                    if (text.Length >= 2) AddPosting(prefix, text.Substring(0, 2), index);

                    if (unigramsEnabled && IsTitleKeyKind(key.Kind))
                    {
                        foreach (var character in text)
                        {
                            if (!SearchTextHelper.IsCjk(character)) continue;

                            var gram = character.ToString();

                            if (!unigrams.TryGetValue(gram, out var unigramPosting))
                            {
                                unigramPosting = new List<int>();
                                unigrams[gram] = unigramPosting;
                            }

                            if (unigramPosting.Count == 0 || unigramPosting[unigramPosting.Count - 1] != index)
                            {
                                unigramPosting.Add(index);
                                unigramPostings++;
                            }

                            if (unigramPostings <= SingleCharacterSearchPolicy.MaxUnigramPostings) continue;

                            // Above the cap the unigram layer costs more than it saves; drop it and
                            // let single-character queries fall back to exact/prefix only.
                            unigramsEnabled = false;
                            unigrams = null;
                            break;
                        }
                    }

                    if (!bigramsEnabled) continue;

                    for (var i = 0; i + 1 < text.Length; i++)
                    {
                        var gram = text.Substring(i, 2);

                        if (!bigrams.TryGetValue(gram, out var posting))
                        {
                            posting = new List<int>();
                            bigrams[gram] = posting;
                        }

                        if (posting.Count > 0 && posting[posting.Count - 1] == index) continue;

                        posting.Add(index);
                        bigramPostings++;

                        if (bigramPostings <= MaxBigramPostings) continue;

                        // Above the cap the index would cost more memory than the scan it saves.
                        bigramsEnabled = false;
                        bigrams = null;
                        break;
                    }
                }
            }

            return new SearchLookup
            {
                Exact = ToArrays(exact),
                Prefix = ToArrays(prefix),
                Bigrams = bigramsEnabled ? ToArrays(bigrams) : null,
                Unigrams = unigramsEnabled ? ToArrays(unigrams) : null
            };
        }

        private static bool IsTitleKeyKind(byte kind)
        {
            var searchKeyKind = (SearchKeyKind) kind;

            return searchKeyKind == SearchKeyKind.Name ||
                   searchKeyKind == SearchKeyKind.OriginalTitle ||
                   searchKeyKind == SearchKeyKind.SortName ||
                   searchKeyKind == SearchKeyKind.Alias ||
                   searchKeyKind == SearchKeyKind.Actor;
        }

        private static void AddPosting(Dictionary<string, List<int>> map, string key, int index)
        {
            if (!map.TryGetValue(key, out var posting))
            {
                posting = new List<int>();
                map[key] = posting;
            }

            if (posting.Count == 0 || posting[posting.Count - 1] != index)
            {
                posting.Add(index);
            }
        }

        private static Dictionary<string, int[]> ToArrays(Dictionary<string, List<int>> source)
        {
            var result = new Dictionary<string, int[]>(source.Count, StringComparer.Ordinal);

            foreach (var pair in source)
            {
                result[pair.Key] = pair.Value.ToArray();
            }

            return result;
        }

        private static string QueryPrefixBucket(string text)
        {
            return text.Length >= 2 ? text.Substring(0, 2) : text;
        }

        private static HashSet<int> CollectCandidates(SearchLookup lookup, List<QueryVariant> variants,
            bool allowSingleCharContains)
        {
            var candidates = new HashSet<int>();

            void AddAll(int[] values)
            {
                if (values == null) return;

                foreach (var value in values)
                {
                    candidates.Add(value);
                }
            }

            foreach (var variant in variants)
            {
                var text = variant.Text;

                if (string.IsNullOrEmpty(text)) continue;

                if (lookup.Exact.TryGetValue(text, out var exact)) AddAll(exact);

                if (lookup.Prefix.TryGetValue(QueryPrefixBucket(text), out var prefix)) AddAll(prefix);

                if (text.Length == 1)
                {
                    if (allowSingleCharContains && lookup.Unigrams != null &&
                        lookup.Unigrams.TryGetValue(text, out var unigram) &&
                        SingleCharacterSearchPolicy.MayUsePosting(true, text, variant.HasChinese,
                            unigram.Length))
                    {
                        AddAll(unigram);
                    }

                    continue;
                }

                if (lookup.Bigrams == null || text.Length < 2) continue;

                int[] shortest = null;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var missing = false;

                for (var i = 0; i + 1 < text.Length; i++)
                {
                    var gram = text.Substring(i, 2);

                    if (!seen.Add(gram)) continue;

                    if (!lookup.Bigrams.TryGetValue(gram, out var posting))
                    {
                        missing = true;
                        break;
                    }

                    if (shortest == null || posting.Length < shortest.Length) shortest = posting;
                }

                if (!missing) AddAll(shortest);
            }

            return candidates;
        }

        private static IndexMatch FindBest(IndexedItem item, List<QueryVariant> variants,
            bool queryHasChinese, bool smartRanking, bool allowPinyin, bool allowAlias,
            bool allowSingleCharContains, ref int fuzzyChecks)
        {
            IndexMatch best = null;

            foreach (var variant in variants)
            {
                foreach (var key in item.Keys)
                {
                    if (string.IsNullOrEmpty(key.Key)) continue;

                    var kind = (SearchKeyKind)key.Kind;

                    if (!allowPinyin && (kind == SearchKeyKind.Pinyin || kind == SearchKeyKind.Initials))
                    {
                        continue;
                    }

                    if (!allowAlias && (kind == SearchKeyKind.OriginalTitle ||
                                        kind == SearchKeyKind.Alias || kind == SearchKeyKind.Year))
                    {
                        continue;
                    }

                    var tier = GetTier(key, variant, allowSingleCharContains, ref fuzzyChecks);

                    if (tier < 0) continue;

                    var sourceChinese = (key.Flags & KeyFlags.Chinese) != 0;
                    var languageRank = GetLanguageRank(queryHasChinese, sourceChinese, kind, smartRanking);

                    if (best != null)
                    {
                        var comparison = CompareTier(tier, languageRank, GetKindPriority(kind),
                            best.Tier, best.LanguageRank, best.KindPriority);

                        if (comparison >= 0) continue;
                    }

                    best = new IndexMatch
                    {
                        Item = item,
                        Tier = tier,
                        Kind = kind,
                        SourceChinese = sourceChinese,
                        LanguageRank = languageRank,
                        KindPriority = GetKindPriority(kind)
                    };

                    // No later key can beat an exact name match with the best language rank.
                    if (tier == TierExact && languageRank == 0 && best.KindPriority == 0)
                    {
                        return best;
                    }
                }
            }

            return best;
        }

        private static IndexMatch FindFuzzy(IndexedItem item, List<QueryVariant> variants,
            bool queryHasChinese, bool smartRanking, bool allowPinyin, bool allowAlias, ref int fuzzyChecks)
        {
            IndexMatch best = null;

            foreach (var variant in variants)
            {
                if (!variant.AllowFuzzy || variant.Text.Length < 3) continue;

                foreach (var key in item.Keys)
                {
                    if (string.IsNullOrEmpty(key.Key)) continue;

                    var kind = (SearchKeyKind)key.Kind;

                    if (kind == SearchKeyKind.Initials || kind == SearchKeyKind.Year ||
                        kind == SearchKeyKind.ExternalId)
                    {
                        continue;
                    }

                    if (!allowPinyin && kind == SearchKeyKind.Pinyin) continue;

                    if (!allowAlias && (kind == SearchKeyKind.OriginalTitle ||
                                        kind == SearchKeyKind.Alias || kind == SearchKeyKind.Year))
                    {
                        continue;
                    }

                    var tier = GetFuzzyTier(key, variant, ref fuzzyChecks);

                    if (tier < 0) continue;

                    var sourceChinese = (key.Flags & KeyFlags.Chinese) != 0;
                    var languageRank = GetLanguageRank(queryHasChinese, sourceChinese, kind, smartRanking);
                    var kindPriority = GetKindPriority(kind);

                    if (best != null)
                    {
                        var comparison = CompareTier(tier, languageRank, kindPriority,
                            best.Tier, best.LanguageRank, best.KindPriority);

                        if (comparison >= 0) continue;
                    }

                    best = new IndexMatch
                    {
                        Item = item,
                        Tier = tier,
                        Kind = kind,
                        SourceChinese = sourceChinese,
                        LanguageRank = languageRank,
                        KindPriority = kindPriority
                    };
                }
            }

            return best;
        }

        private static int GetFuzzyTier(IndexedKey key, QueryVariant variant, ref int fuzzyChecks)
        {
            if (fuzzyChecks >= MaxFuzzyChecks) return -1;

            if (variant.Text.Length >= 3 && key.Key.Length <= variant.Text.Length * 3 &&
                SearchTextHelper.IsSubsequence(variant.Text, key.Key))
            {
                return TierFuzzy;
            }

            if (variant.Text.Length >= 3 && key.Key.Length > 0 && key.Key[0] == variant.Text[0])
            {
                fuzzyChecks++;

                var maxDistance = variant.Text.Length >= 7 ? 2 : 1;

                if (SearchTextHelper.IsSimilar(variant.Text, key.Key, maxDistance))
                {
                    return TierFuzzy;
                }
            }

            return -1;
        }

        private static int GetTier(IndexedKey key, QueryVariant variant, bool allowSingleCharContains,
            ref int fuzzyChecks)
        {
            var kind = (SearchKeyKind)key.Kind;

            if (kind == SearchKeyKind.Year)
            {
                return string.Equals(key.Key, variant.Text, StringComparison.Ordinal) ? TierExact : -1;
            }

            if (kind == SearchKeyKind.ExternalId)
            {
                return string.Equals(key.Key, variant.Text, StringComparison.Ordinal) ? TierExact : -1;
            }

            if (string.Equals(key.Key, variant.Text, StringComparison.Ordinal)) return TierExact;

            if (key.Key.Length > variant.Text.Length && key.Key.StartsWith(variant.Text, StringComparison.Ordinal))
            {
                return TierPrefix;
            }

            var allowsContains = variant.Text.Length >= 2 ||
                                 SingleCharacterSearchPolicy.AllowsContains(
                                     allowSingleCharContains, variant.Text, variant.HasChinese);

            if (allowsContains && key.Key.Length > variant.Text.Length &&
                key.Key.IndexOf(variant.Text, StringComparison.Ordinal) > 0)
            {
                if (kind != SearchKeyKind.Initials)
                {
                    return TierContains;
                }
            }

            if (!variant.AllowFuzzy || variant.Text.Length < 2) return -1;

            if (fuzzyChecks >= MaxFuzzyChecks) return -1;

            if (kind != SearchKeyKind.Initials && variant.Text.Length >= 3 &&
                key.Key.Length <= variant.Text.Length * 3 &&
                SearchTextHelper.IsSubsequence(variant.Text, key.Key))
            {
                return TierFuzzy;
            }

            if (kind != SearchKeyKind.Initials && variant.Text.Length >= 3 && key.Key[0] == variant.Text[0])
            {
                fuzzyChecks++;

                var maxDistance = variant.Text.Length >= 7 ? 2 : 1;

                if (SearchTextHelper.IsSimilar(variant.Text, key.Key, maxDistance))
                {
                    return TierFuzzy;
                }
            }

            return -1;
        }

        private static int GetLanguageRank(bool queryHasChinese, bool sourceChinese, SearchKeyKind kind,
            bool smartRanking)
        {
            if (!smartRanking) return 0;

            if (queryHasChinese)
            {
                return sourceChinese ? 0 : 2;
            }

            return kind == SearchKeyKind.Pinyin || kind == SearchKeyKind.Initials ? 1 : 0;
        }

        internal static int GetKindPriority(SearchKeyKind kind)
        {
            switch (kind)
            {
                case SearchKeyKind.Name: return 0;
                case SearchKeyKind.OriginalTitle: return 1;
                case SearchKeyKind.SortName: return 2;
                case SearchKeyKind.Alias: return 3;
                case SearchKeyKind.Actor: return 4;
                case SearchKeyKind.Pinyin: return 5;
                case SearchKeyKind.Initials: return 6;
                case SearchKeyKind.ExternalId: return 7;
                case SearchKeyKind.Year: return 8;
                default: return 9;
            }
        }

        internal static int CompareTier(int tierA, int languageA, int kindA, int tierB, int languageB, int kindB)
        {
            if (tierA != tierB) return tierA < tierB ? -1 : 1;
            if (languageA != languageB) return languageA < languageB ? -1 : 1;
            if (kindA != kindB) return kindA < kindB ? -1 : 1;
            return 0;
        }

        internal static List<QueryVariant> BuildQueryVariants(string query, SearchMatchOptions options)
        {
            var variants = new List<QueryVariant>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void Add(string value, bool hasChinese)
            {
                if (string.IsNullOrEmpty(value) || !seen.Add(value)) return;

                variants.Add(new QueryVariant
                {
                    Text = value,
                    HasChinese = hasChinese,
                    AllowFuzzy = true
                });
            }

            var raw = query?.Trim() ?? string.Empty;
            var compact = SearchTextHelper.Compact(raw);

            if (compact.Length == 0) return variants;

            Add(compact, SearchTextHelper.HasChinese(raw));

            if (options.ConversionSearch)
            {
                Add(SearchTextHelper.Compact(SearchTextHelper.ToSimplified(raw)),
                    SearchTextHelper.HasChinese(SearchTextHelper.ToSimplified(raw)));
                Add(SearchTextHelper.Compact(SearchTextHelper.ToTraditional(raw)),
                    SearchTextHelper.HasChinese(SearchTextHelper.ToTraditional(raw)));
            }

            return variants;
        }

        /// <summary>
        /// Runs the full query against a published snapshot. Returns exact/prefix/strong matches
        /// followed by the bounded weak tiers; <paramref name="cancelled"/> reports that the
        /// caller's token fired and the list is partial.
        /// </summary>
        internal static List<IndexMatch> FindMatches(IndexedItem[] snapshot, SearchLookup lookup,
            string query, SearchMatchOptions options, CancellationToken cancellationToken,
            out bool cancelled)
        {
            cancelled = false;

            if (!options.EnableChineseSearch) return new List<IndexMatch>();
            if (snapshot.Length == 0) return new List<IndexMatch>();

            var variants = BuildQueryVariants(query, options);

            if (variants.Count == 0) return new List<IndexMatch>();

            if (cancellationToken.IsCancellationRequested) return new List<IndexMatch>();

            var strong = new List<IndexMatch>();
            var weak = new List<IndexMatch>();
            var fuzzyChecks = 0;
            var queryHasChinese = variants.Any(v => v.HasChinese);
            var smartRanking = options.SmartRanking;
            var singleCharContains = options.EnableSingleCharacterSearch;

            void Accept(IndexMatch best)
            {
                if (best == null) return;

                if (best.Tier <= TierPrefix)
                {
                    strong.Add(best);
                }
                else if (weak.Count < MaxWeakCandidates)
                {
                    weak.Add(best);
                }
            }

            // Exact/prefix/contains candidates come from the in-memory lookup, so only these
            // items need the full tier evaluation.
            var candidates = CollectCandidates(lookup, variants, singleCharContains);

            foreach (var index in candidates)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                Accept(FindBest(snapshot[index], variants, queryHasChinese, smartRanking,
                    options.PinyinSearch, options.AliasSearch, singleCharContains, ref fuzzyChecks));
            }

            var containsScanNeeded = lookup.Bigrams == null && variants.Any(v => v.Text.Length >= 2);
            var fuzzyScanNeeded = fuzzyChecks < MaxFuzzyChecks &&
                                  variants.Any(v => v.AllowFuzzy && v.Text.Length >= 3);

            if (!cancelled && (containsScanNeeded || fuzzyScanNeeded))
            {
                if (containsScanNeeded)
                {
                    // Without a bigram index, contains matches still require the full scan.
                    for (var index = 0; index < snapshot.Length; index++)
                    {
                        if (candidates.Contains(index)) continue;

                        if (cancellationToken.IsCancellationRequested)
                        {
                            cancelled = true;
                            break;
                        }

                        Accept(FindBest(snapshot[index], variants, queryHasChinese, smartRanking,
                            options.PinyinSearch, options.AliasSearch, singleCharContains,
                            ref fuzzyChecks));
                    }
                }
                else
                {
                    // Every contains match is already in the candidate set; the remaining items
                    // can only contribute the weak fuzzy tier.
                    for (var index = 0; index < snapshot.Length; index++)
                    {
                        if (candidates.Contains(index)) continue;

                        if (cancellationToken.IsCancellationRequested)
                        {
                            cancelled = true;
                            break;
                        }

                        Accept(FindFuzzy(snapshot[index], variants, queryHasChinese, smartRanking,
                            options.PinyinSearch, options.AliasSearch, ref fuzzyChecks));
                    }
                }
            }

            strong.AddRange(weak);

            return strong;
        }
    }

    internal sealed class SearchMatchOptions
    {
        public bool EnableChineseSearch = true;
        public bool PinyinSearch = true;
        public bool ConversionSearch = true;
        public bool AliasSearch = true;
        public bool SmartRanking = true;
        public bool EnableSingleCharacterSearch;
    }

    internal sealed class SearchLookup
    {
        public static readonly SearchLookup Empty = new SearchLookup
        {
            Exact = new Dictionary<string, int[]>(StringComparer.Ordinal),
            Prefix = new Dictionary<string, int[]>(StringComparer.Ordinal),
            Bigrams = null,
            Unigrams = null
        };

        public Dictionary<string, int[]> Exact;
        public Dictionary<string, int[]> Prefix;

        // Null when the library is too large to index every 2-gram within the memory cap;
        // matching then falls back to the old full scan for contains matches.
        public Dictionary<string, int[]> Bigrams;

        // Single CJK character postings, only built when the single-character search option is
        // on. Null when the option is off or the posting cap was hit.
        public Dictionary<string, int[]> Unigrams;
    }

    internal sealed class QueryVariant
    {
        public string Text;
        public bool HasChinese;
        public bool AllowFuzzy;
    }

    /// <summary>
    /// One indexed library item. Persisted as part of <c>SearchIndexFile</c>; the entries are
    /// plain data so the index survives restarts without re-running every conversion.
    /// </summary>
    public sealed class SearchIndexEntry
    {
        public long Id { get; set; }
        public string Name { get; set; }
        public string SortName { get; set; }
        public string OriginalTitle { get; set; }
        public string Type { get; set; }
        public int? Year { get; set; }
        public float? Rating { get; set; }
        public string TmdbId { get; set; }
        public bool AliasesFetched { get; set; }
        public List<string> Aliases { get; set; } = new List<string>();
        public List<string> People { get; set; } = new List<string>();
        public Dictionary<string, string> ProviderIds { get; set; } = new Dictionary<string, string>();

        /// <summary>
        /// The keys computed by <see cref="SearchIndexCore.BuildIndexedItem"/>. Persisting them
        /// means a restart does not re-run the pinyin/simplified/traditional conversion for every
        /// title, actor and alias.
        /// </summary>
        public List<SearchIndexKey> Keys { get; set; }
    }

    public sealed class SearchIndexKey
    {
        public string Key { get; set; }
        public byte Kind { get; set; }
        public byte Flags { get; set; }
    }

    internal sealed class IndexedItem
    {
        public SearchIndexEntry Entry { get; set; }
        public IndexedKey[] Keys { get; set; }
    }

    internal struct IndexedKey
    {
        public string Key;
        public byte Kind;
        public byte Flags;
    }

    internal static class KeyFlags
    {
        public const byte Chinese = 1;
    }

    internal enum SearchKeyKind : byte
    {
        Name = 0,
        OriginalTitle = 1,
        SortName = 2,
        Alias = 3,
        Pinyin = 4,
        Initials = 5,
        Year = 6,
        Actor = 7,
        ExternalId = 8
    }

    public sealed class IndexMatch
    {
        internal IndexedItem Item { get; set; }
        public int Tier { get; set; }
        internal SearchKeyKind Kind { get; set; }
        public bool SourceChinese { get; set; }
        internal int LanguageRank { get; set; }
        internal int KindPriority { get; set; }
        public long ItemId => Item.Entry.Id;
        public string Name => Item.Entry.Name;
        public int? Year => Item.Entry.Year;
        public float? Rating => Item.Entry.Rating;
        public string Type => Item.Entry.Type;
    }
}
