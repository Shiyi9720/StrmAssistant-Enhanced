using Emby.Web.GenericEdit;
using MediaBrowser.Model.Attributes;
using MediaBrowser.Model.LocalizationAttributes;
using StrmAssistant.Properties;
using System.ComponentModel;

namespace StrmAssistant.Options
{
    /// <summary>
    /// Options for the optional SkipDB.tv lookup. SkipDB is queried after the two IntroDb
    /// sources and only fills in segments those sources did not provide. Its results are written
    /// through the same chapter marker store, so there is no separate write path. The read API is
    /// public and requires no key; the plugin never submits data.
    /// </summary>
    public class SkipDbOptions : EditableOptionsBase
    {
        [DisplayNameL("SkipDbOptions_EditorTitle_SkipDb", typeof(Resources))]
        public override string EditorTitle => Resources.SkipDbOptions_EditorTitle_SkipDb;

        [DisplayNameL("SkipDbOptions_EnableSkipDb_Enable_SkipDb", typeof(Resources))]
        [DescriptionL("SkipDbOptions_EnableSkipDb_Query_the_public_SkipDb_database_as_a_fallback_source_when_IntroDb_has_no_data__IMDb_id_and_item_duration_are_sent__Default_is_OFF_", typeof(Resources))]
        [Required]
        public bool EnableSkipDb { get; set; } = false;

        [DisplayName("SkipDB 优先级")]
        [Description("数值越小越先查询。IntroDb 两个源固定为 1 和 2，本项默认为 3，即保持在原有位置。" +
                     "调整它与 TheOtherDB 优先级可以改变两个可选源的先后。默认 3。")]
        [MinValue(1), MaxValue(99)]
        [VisibleCondition(nameof(EnableSkipDb), SimpleCondition.IsTrue)]
        public int SkipDbPriority { get; set; } = 3;

        [DisplayNameL("SkipDbOptions_SkipDbApiKey_Api_Key", typeof(Resources))]
        [DescriptionL("SkipDbOptions_SkipDbApiKey_Optional_SkipDb_API_key_sent_as_X_API_Key_when_set__Reading_is_public_and_needs_no_key__Default_is_EMPTY_", typeof(Resources))]
        [VisibleCondition(nameof(EnableSkipDb), SimpleCondition.IsTrue)]
        public string SkipDbApiKey { get; set; } = string.Empty;

        [DisplayNameL("SkipDbOptions_SkipDbDurationMatching_Duration_Matching", typeof(Resources))]
        [DescriptionL("SkipDbOptions_SkipDbDurationMatching_Pass_the_item_duration_to_SkipDb_so_timestamps_are_shifted_between_stream_versions__Default_is_True_", typeof(Resources))]
        [VisibleCondition(nameof(EnableSkipDb), SimpleCondition.IsTrue)]
        public bool SkipDbDurationMatching { get; set; } = true;

        [DisplayNameL("SkipDbOptions_SkipDbRejectOutOfRange_Reject_Out_of_Range", typeof(Resources))]
        [DescriptionL("SkipDbOptions_SkipDbRejectOutOfRange_Discard_SkipDb_segments_whose_duration_match_is_out_of_range__Default_is_True_", typeof(Resources))]
        [VisibleCondition(nameof(EnableSkipDb), SimpleCondition.IsTrue)]
        public bool SkipDbRejectOutOfRange { get; set; } = true;

        [DisplayNameL("SkipDbOptions_SkipDbConfidenceThreshold_SkipDb_Confidence_Threshold", typeof(Resources))]
        [DescriptionL("SkipDbOptions_SkipDbConfidenceThreshold_Ignore_SkipDb_segments_below_this_confidence_percentage__0_accepts_everything__Default_is_50_", typeof(Resources))]
        [MinValue(0), MaxValue(100)]
        [VisibleCondition(nameof(EnableSkipDb), SimpleCondition.IsTrue)]
        public int SkipDbConfidenceThreshold { get; set; } = 50;

        [DisplayNameL("SkipDbOptions_SkipDbCacheDays_SkipDb_Cache_Days", typeof(Resources))]
        [DescriptionL("SkipDbOptions_SkipDbCacheDays_How_long_SkipDb_lookup_results_are_reused_before_querying_SkipDb_again__Default_is_30_", typeof(Resources))]
        [MinValue(1), MaxValue(365)]
        [VisibleCondition(nameof(EnableSkipDb), SimpleCondition.IsTrue)]
        public int SkipDbCacheDays { get; set; } = 30;
    }
}
