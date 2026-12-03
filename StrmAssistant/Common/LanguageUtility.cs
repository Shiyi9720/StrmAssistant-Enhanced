using Microsoft.International.Converters.TraditionalChineseToSimplifiedConverter;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace StrmAssistant.Common
{
    public static class LanguageUtility
    {
        // All regular expressions used by the predicates below are declared here as plain
        // patterns, and the compiled Regex instances are produced by one shared factory. This
        // keeps the patterns visible in one block instead of being scattered across fields.
        private static class Patterns
        {
            internal const string AsciiOnly = @"^[\x00-\x7F]+$";
            internal const string Han = @"[\u4E00-\u9FFF]";
            internal const string Kana = @"[\u3040-\u30FF]";
            internal const string Hangul = @"[\uAC00-\uD7A3]";
            internal const string DefaultEnglishEpisode = @"^Episode\s*\d+$";
            internal const string DefaultChineseEpisode = @"^第\s*\d+\s*集$";
            internal const string DefaultJapaneseEpisode = @"^第\s*\d+\s*話$";
            internal const string ChineseCollectionSuffix = @"（系列）$";
            internal const string WhitespaceRun = @"\s+";
            internal const string EpisodeNameDecoration =
                @"(\.)(?:S[0-9]+[eE][0-9]+|[sS][0-9]+[xX][0-9]+|[sS][0-9]+[-_][0-9]+|第[0-9一二三四五六七八九十百]+集)?";
        }

        // Unicode katakana middle dot; it is punctuation rather than kana, so it is removed
        // before deciding whether text contains Japanese.
        private const string KatakanaMiddleDot = "\u30FB";

        private static readonly Regex EnglishRegex = Compile(Patterns.AsciiOnly);
        private static readonly Regex ChineseRegex = Compile(Patterns.Han);
        private static readonly Regex JapaneseRegex = Compile(Patterns.Kana);
        private static readonly Regex KoreanRegex = Compile(Patterns.Hangul);
        private static readonly Regex DefaultEnglishEpisodeNameRegex = Compile(Patterns.DefaultEnglishEpisode);
        private static readonly Regex DefaultChineseEpisodeNameRegex = Compile(Patterns.DefaultChineseEpisode);
        private static readonly Regex DefaultJapaneseEpisodeNameRegex = Compile(Patterns.DefaultJapaneseEpisode);
        private static readonly Regex DefaultChineseCollectionNameRegex = Compile(Patterns.ChineseCollectionSuffix);
        private static readonly Regex CleanPersonNameRegex = Compile(Patterns.WhitespaceRun);
        private static readonly Regex CleanEpisodeNameRegex = Compile(Patterns.EpisodeNameDecoration);

        // Exact language tags that identify a Chinese variant. Compared case-insensitively,
        // matching the OrdinalIgnoreCase comparisons the predicates used before.
        private static readonly HashSet<string> ChineseExactCodes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "zho", "zhtw", "yue" };

        private static readonly HashSet<string> TraditionalExactCodes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "zhtw", "zh-hk" };

        private static readonly HashSet<string> SimplifiedExactCodes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "zh", "zho" };

        private static readonly string[] TraditionalSuffixes = { "-tw", "-hk", "-mo" };
        private static readonly string[] SimplifiedSuffixes = { "-cn", "-sg" };

        public static readonly string[] MovieDbFallbackLanguages = { "zh-CN", "zh-SG", "zh-HK", "zh-TW", "ja-JP" };
        public static readonly string[] TvdbFallbackLanguages = { "zho", "zhtw", "yue", "jpn" };

        private static Regex Compile(string pattern)
        {
            return new Regex(pattern, RegexOptions.Compiled);
        }

        /// <summary>True when there is no text to inspect (null or empty).</summary>
        private static bool IsBlank(string input)
        {
            return string.IsNullOrEmpty(input);
        }

        private static string Convert(string input, ChineseConversionDirection direction)
        {
            return ChineseConverter.Convert(input, direction);
        }

        /// <summary>
        /// Shared normalization for language tags: trims surrounding space and treats
        /// underscores as separators. Returns null when there is no tag to inspect.
        /// </summary>
        private static string NormalizeLanguageCode(string language)
        {
            if (IsBlank(language)) return null;

            return language.Trim().Replace('_', '-');
        }

        private static bool HasAnySuffix(string code, string[] suffixes)
        {
            foreach (var suffix in suffixes)
            {
                if (code.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        private static bool MatchesNamePattern(Regex pattern, string input)
        {
            return !IsBlank(input) && pattern.IsMatch(input);
        }

        private static string WithoutKatakanaMiddleDot(string input)
        {
            return input.Replace(KatakanaMiddleDot, string.Empty);
        }

        public static bool IsEnglish(string input) => MatchesNamePattern(EnglishRegex, input);

        public static bool IsChineseLanguageCode(string language)
        {
            var code = NormalizeLanguageCode(language);
            if (code is null) return false;

            return code.StartsWith("zh", StringComparison.OrdinalIgnoreCase) || ChineseExactCodes.Contains(code);
        }

        public static bool IsTraditionalChineseLanguageCode(string language)
        {
            if (!IsChineseLanguageCode(language)) return false;

            var code = NormalizeLanguageCode(language);

            return code.IndexOf("hant", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   TraditionalExactCodes.Contains(code) ||
                   HasAnySuffix(code, TraditionalSuffixes);
        }

        public static bool IsSimplifiedChineseLanguageCode(string language)
        {
            if (!IsChineseLanguageCode(language) || IsTraditionalChineseLanguageCode(language)) return false;

            var code = NormalizeLanguageCode(language);

            return code.IndexOf("hans", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   SimplifiedExactCodes.Contains(code) ||
                   HasAnySuffix(code, SimplifiedSuffixes);
        }

        /// <summary>
        /// Image languages requested from TMDB for the given Chinese variant. Traditional
        /// Chinese content accepts both zh-TW and zh-HK posters/logos; simplified content
        /// only accepts zh-CN so the two sets stay apart.
        /// </summary>
        public static string GetChineseImageLanguages(string language)
        {
            if (IsTraditionalChineseLanguageCode(language)) return "zh-TW,zh-HK";
            if (IsSimplifiedChineseLanguageCode(language)) return "zh-CN";

            return null;
        }

        public static string GetPreferredChineseMetadataLanguage(bool preferTraditional)
        {
            return preferTraditional ? "zh-TW" : "zh-CN";
        }

        public static bool IsChinese(string input)
        {
            if (!MatchesNamePattern(ChineseRegex, input)) return false;

            return !JapaneseRegex.IsMatch(WithoutKatakanaMiddleDot(input));
        }

        public static bool IsJapanese(string input)
        {
            if (IsBlank(input)) return false;

            return JapaneseRegex.IsMatch(WithoutKatakanaMiddleDot(input));
        }

        public static bool IsChineseJapanese(string input)
        {
            if (IsBlank(input)) return false;

            return ChineseRegex.IsMatch(input) ||
                   JapaneseRegex.IsMatch(WithoutKatakanaMiddleDot(input));
        }

        public static bool IsKorean(string input) => MatchesNamePattern(KoreanRegex, input);

        public static bool IsDefaultEnglishEpisodeName(string input) =>
            MatchesNamePattern(DefaultEnglishEpisodeNameRegex, input);

        public static bool IsDefaultChineseEpisodeName(string input) =>
            MatchesNamePattern(DefaultChineseEpisodeNameRegex, input);

        public static bool IsDefaultJapaneseEpisodeName(string input) =>
            MatchesNamePattern(DefaultJapaneseEpisodeNameRegex, input);

        public static string ConvertTraditionalToSimplified(string input) =>
            Convert(input, ChineseConversionDirection.TraditionalToSimplified);

        public static string ConvertSimplifiedToTraditional(string input)
        {
            if (IsBlank(input)) return input;

            return Convert(input, ChineseConversionDirection.SimplifiedToTraditional);
        }

        public static string GetLanguageByTitle(string input)
        {
            if (IsBlank(input)) return null;

            if (IsJapanese(input)) return "ja";
            if (IsKorean(input)) return "ko";

            return IsChinese(input) ? "zh" : "en";
        }

        public static string RemoveDefaultCollectionName(string input)
        {
            if (IsBlank(input)) return input;

            return DefaultChineseCollectionNameRegex.Replace(input, string.Empty).Trim();
        }

        public static string CleanPersonName(string input)
        {
            if (IsBlank(input)) return input;

            var keepWithoutWhitespace = IsChineseJapanese(input) || IsKorean(input);

            return keepWithoutWhitespace ? CleanPersonNameRegex.Replace(input, string.Empty) : input.Trim();
        }

        public static string CleanEpisodeName(string input)
        {
            if (IsBlank(input)) return input;

            return CleanEpisodeNameRegex.Replace(input, string.Empty);
        }
    }
}
