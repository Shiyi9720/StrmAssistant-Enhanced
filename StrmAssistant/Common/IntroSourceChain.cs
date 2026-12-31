using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace StrmAssistant.Common
{
    /// <summary>
    /// The intro/credits sources the lookup chain can ask. The order they are asked in is
    /// configurable; the declaration order here is only the tie breaker for equal priorities.
    /// </summary>
    public enum IntroSegmentSource
    {
        /// <summary>introdb.app</summary>
        Primary,

        /// <summary>theintrodb.org</summary>
        Secondary,

        /// <summary>SkipDB.tv</summary>
        SkipDb,

        /// <summary>TheOtherDB (playback.theotherdb.org)</summary>
        Todb
    }

    /// <summary>
    /// Builds the ordered list of sources a lookup asks, and evaluates one chain run.
    ///
    /// This is pure logic with no Emby or plugin dependencies, so the verification project can
    /// link and test the ordering, the fallback and the negative-caching rules that
    /// <see cref="IntroDbApi"/> relies on.
    /// </summary>
    public static class IntroSourceChain
    {
        /// <summary>
        /// Default priorities. The two IntroDb services keep the fixed priorities 1 and 2 they
        /// always had, and SkipDB keeps its default of 3, so with the defaults an upgrade asks
        /// exactly the same sources in exactly the same order as before. TheOtherDB defaults to 4,
        /// which appends it behind the existing chain.
        /// </summary>
        public const int DefaultPrimaryPriority = 1;
        public const int DefaultSecondaryPriority = 2;
        public const int DefaultSkipDbPriority = 3;
        public const int DefaultTodbPriority = 4;

        /// <summary>
        /// Returns the enabled sources ordered by priority (lowest first). Sources with an equal
        /// priority keep the declaration order of <see cref="IntroSegmentSource"/>, so a
        /// configuration that gives two sources the same number is still deterministic.
        /// A disabled source is never asked.
        /// </summary>
        public static IntroSegmentSource[] Order(bool useIntroDbSources, bool useSkipDb, bool useTodb,
            int skipDbPriority = DefaultSkipDbPriority, int todbPriority = DefaultTodbPriority)
        {
            var candidates = new List<KeyValuePair<IntroSegmentSource, int>>();

            if (useIntroDbSources)
            {
                candidates.Add(new KeyValuePair<IntroSegmentSource, int>(IntroSegmentSource.Primary,
                    DefaultPrimaryPriority));
                candidates.Add(new KeyValuePair<IntroSegmentSource, int>(IntroSegmentSource.Secondary,
                    DefaultSecondaryPriority));
            }

            if (useSkipDb)
            {
                candidates.Add(new KeyValuePair<IntroSegmentSource, int>(IntroSegmentSource.SkipDb,
                    ClampPriority(skipDbPriority)));
            }

            if (useTodb)
            {
                candidates.Add(new KeyValuePair<IntroSegmentSource, int>(IntroSegmentSource.Todb,
                    ClampPriority(todbPriority)));
            }

            return candidates
                .Select((entry, index) => new { entry.Key, entry.Value, Index = index })
                .OrderBy(entry => entry.Value)
                .ThenBy(entry => entry.Index)
                .Select(entry => entry.Key)
                .ToArray();
        }

        /// <summary>
        /// A priority is clamped into a sane range so a hand edited configuration cannot push a
        /// source out of the chain or overflow the ordering.
        /// </summary>
        private static int ClampPriority(int priority)
        {
            return priority < 1 ? 1 : priority > 99 ? 99 : priority;
        }

        /// <summary>
        /// True for the sources that were added on top of the two IntroDb services. A failure of
        /// an optional source suppresses the negative cache entry, so that an unreachable service
        /// is retried on the next scan instead of being hidden for the whole cache window.
        /// </summary>
        public static bool IsOptional(IntroSegmentSource source)
        {
            return source == IntroSegmentSource.SkipDb || source == IntroSegmentSource.Todb;
        }

        /// <summary>
        /// True when the source is indexed by IMDb id, which the three original sources are.
        /// TheOtherDB is the only source keyed by TMDB id instead.
        /// </summary>
        public static bool RequiresImdbId(IntroSegmentSource source)
        {
            return source != IntroSegmentSource.Todb;
        }

        /// <summary>
        /// Drops the sources whose id the item does not carry. A source that cannot be asked
        /// because the item has no id for it is not a failure: it is simply not part of this
        /// lookup, so it must not suppress the negative cache entry the way an unreachable
        /// source does.
        /// </summary>
        public static IntroSegmentSource[] Queryable(IReadOnlyList<IntroSegmentSource> order, bool hasImdbId,
            bool hasTmdbId)
        {
            if (order is null) return Array.Empty<IntroSegmentSource>();

            var result = new List<IntroSegmentSource>(order.Count);

            foreach (var source in order)
            {
                if (RequiresImdbId(source) ? hasImdbId : hasTmdbId) result.Add(source);
            }

            return result.ToArray();
        }

        /// <summary>
        /// Evaluates one chain run.
        ///
        /// Sources are asked in <paramref name="order"/> until one of them provides a usable
        /// segment; the answers collected so far are then merged with the earlier source taking
        /// precedence. A source that answers "not found" is not a failure and the chain simply
        /// continues with the next one. A source that returns null could not be reached at all
        /// (timeout, 5xx, open circuit) and contributes nothing.
        ///
        /// <paramref name="onFallback"/> is told about every source the chain moves past, so a
        /// caller can record why; it is optional and never influences the result.
        ///
        /// When nothing was found, <see cref="SourceChainResult{T}.NegativeEntry"/> carries the
        /// entry that may be cached, or null when no negative entry may be written. The two rules
        /// that suppress it are the ones the chain has always followed:
        ///   * the highest priority source that was asked could not be reached, so its "not
        ///     found" is unknown rather than confirmed;
        ///   * an optional source could not be reached, which would hide that source for the
        ///     whole cache window even though it may well have the data.
        /// </summary>
        public static async Task<SourceChainResult<T>> RunAsync<T>(IReadOnlyList<IntroSegmentSource> order,
            Func<IntroSegmentSource, Task<T>> ask, Func<T, bool> hasSegment, Func<T[], T> merge,
            Action<IntroSegmentSource, T, bool> onFallback = null)
            where T : class
        {
            var result = new SourceChainResult<T>();

            if (order is null || order.Count == 0 || ask is null) return result;

            var answers = new List<T>();
            var firstFailed = false;
            var optionalFailed = false;

            for (var i = 0; i < order.Count; i++)
            {
                var source = order[i];
                var answer = await ask(source).ConfigureAwait(false);

                if (answer is null)
                {
                    if (i == 0) firstFailed = true;
                    if (IsOptional(source)) optionalFailed = true;

                    // A source that could not be reached is reported before the chain moves on.
                    if (i < order.Count - 1) onFallback?.Invoke(source, answer, false);

                    continue;
                }

                answers.Add(answer);

                if (hasSegment is null || !hasSegment(answer))
                {
                    // The source answered but carried nothing usable; the chain moves on.
                    if (i < order.Count - 1) onFallback?.Invoke(source, answer, false);

                    continue;
                }

                result.Found = true;
                result.Entry = merge != null ? merge(answers.ToArray()) : answer;

                return result;
            }

            if (!firstFailed && !optionalFailed) result.NegativeEntry = answers.FirstOrDefault();

            return result;
        }
    }

    /// <summary>Outcome of one <see cref="IntroSourceChain.RunAsync{T}"/> evaluation.</summary>
    public sealed class SourceChainResult<T> where T : class
    {
        /// <summary>True when some source provided a usable segment.</summary>
        public bool Found { get; set; }

        /// <summary>The merged entry to use, set only when <see cref="Found"/> is true.</summary>
        public T Entry { get; set; }

        /// <summary>
        /// The entry to cache when nothing was found, or null when no negative entry may be
        /// written (no source answered, the highest priority source was unreachable, or an
        /// optional source was unreachable).
        /// </summary>
        public T NegativeEntry { get; set; }
    }
}
