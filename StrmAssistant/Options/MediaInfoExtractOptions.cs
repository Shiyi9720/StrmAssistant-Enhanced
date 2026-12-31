using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Common;
using Emby.Web.GenericEdit.Elements;
using MediaBrowser.Model.Attributes;
using MediaBrowser.Model.LocalizationAttributes;
using MediaBrowser.Model.MediaInfo;
using StrmAssistant.Properties;
using System.Collections.Generic;
using System.ComponentModel;

namespace StrmAssistant.Options
{
    public class MediaInfoExtractOptions : EditableOptionsBase
    {
        [DisplayNameL("PluginOptions_EditorTitle_Strm_Extract", typeof(Resources))]
        public override string EditorTitle => Resources.PluginOptions_EditorTitle_Strm_Extract;

        [DisplayNameL("PluginOptions_IncludeExtra_Include_Extra", typeof(Resources))]
        [DescriptionL("PluginOptions_IncludeExtra_Include_media_extras_to_extract__Default_is_False_", typeof(Resources))]
        [Required]
        public bool IncludeExtra { get; set; } = false;

        [DisplayNameL("MediaInfoExtractOptions_AutoExtractOnItemAdded", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_AutoExtractOnItemAdded_Description", typeof(Resources))]
        public bool AutoExtractOnItemAdded { get; set; } = false;

        [Browsable(false)]
        public bool IsModSupported => Plugin.Instance?.IsExclusiveExtractSupported == true;

        [DisplayNameL("ModOptions_ExclusiveExtract_Exclusive_Extract", typeof(Resources))]
        [DescriptionL("ModOptions_ExclusiveExtract_Only_allow_this_plugin_to_extract_media_info__ffprobe__and_capture_image__ffmpeg___Default_is_OFF_", typeof(Resources))]
        [Required]
        [EnabledCondition(nameof(IsModSupported), SimpleCondition.IsTrue)]
        public bool ExclusiveExtract { get; set; } = false;

        [Browsable(false)]
        public bool IsExclusiveExtractUnavailable => !IsModSupported;

        [VisibleCondition(nameof(IsExclusiveExtractUnavailable), SimpleCondition.IsTrue)]
        public StatusItem ExclusiveExtractUnavailableStatus { get; set; } = new StatusItem();

        public enum ExclusiveControl
        {
            [DescriptionL("ExclusiveControl_IgnoreFileChange_IgnoreFileChange", typeof(Resources))]
            IgnoreFileChange,
            [DescriptionL("ExclusiveControl_ExtractOnFileChange_ExtractOnFileChange", typeof(Resources))]
            ExtractOnFileChange,
            [DescriptionL("ExclusiveControl_CatchAllAllow_CatchAllAllow", typeof(Resources))]
            CatchAllAllow,
            [DescriptionL("ExclusiveControl_CatchAllBlock_CatchAllBlock", typeof(Resources))]
            CatchAllBlock,
            [DescriptionL("ExclusiveControl_IgnoreExtSubChange_IgnoreExtSubChange", typeof(Resources))]
            IgnoreExtSubChange,
            [DescriptionL("ExclusiveControl_NoPersistIntegration_NoPersistIntegration", typeof(Resources))]
            NoPersistIntegration,
            [DescriptionL("ExclusiveControl_NoIntroProtect_NoIntroProtect", typeof(Resources))]
            NoIntroProtect,
            [DescriptionL("ExclusiveControl_NoNfoSaverOptimization_No_Nfo_Saver_Optimization", typeof(Resources))]
            NoNfoSaverOptimization,
            [DescriptionL("ExclusiveControl_ExtractAlternative_ExtractAlternative", typeof(Resources))]
            ExtractAlternative
        }

        [Browsable(false)]
        public List<EditorSelectOption> ExclusiveControlList { get; set; } = new List<EditorSelectOption>();

        [DisplayNameL("MediaInfoExtractOptions_ExclusiveExtractFeatureControl_Exclusive_Extract_Feature_Control", typeof(Resources))]
        [EditMultilSelect]
        [SelectItemsSource(nameof(ExclusiveControlList))]
        [VisibleCondition(nameof(ExclusiveExtract), SimpleCondition.IsTrue)]
        public string ExclusiveControlFeatures { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_CustomFfprobeArguments_Custom_ffprobe_Arguments", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_CustomFfprobeArguments_Extra_arguments_inserted_before_the_input_for_ffprobe_commands__Duplicate_flags_are_ignored__Default_is_EMPTY_", typeof(Resources))]
        public string CustomFfprobeArguments { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_CustomFfmpegArguments_Custom_ffmpeg_Arguments", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_CustomFfmpegArguments_Extra_arguments_appended_to_ffmpeg_commands__Duplicate_flags_are_ignored__Default_is_EMPTY_", typeof(Resources))]
        public string CustomFfmpegArguments { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_CustomFfmpegPath_Custom_ffmpeg_Path", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_CustomFfmpegPath_Path_to_a_custom_ffmpeg_build_with_vulkan_and_libplacebo_used_for_Dolby_Vision_Profile_5_screenshots__Default_is_EMPTY_", typeof(Resources))]
        public string CustomFfmpegPath { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_CustomFfprobePath_Custom_ffprobe_Path", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_CustomFfprobePath_Path_to_a_static_ffprobe_build_with_the_bluray_protocol_used_for_remote_ISO_and_BDMV_probing__Blank_uses_the_plugin_bin_folder_and_downloads_the_build_for_this_platform_on_first_use__Default_is_EMPTY_", typeof(Resources))]
        public string CustomFfprobePath { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_SubtitleBlacklistLanguages_Subtitle_Blacklist_Languages", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_SubtitleBlacklistLanguages_Comma_separated_languages_or_wildcards__Matching_subtitle_streams_are_removed__Default_is_EMPTY_", typeof(Resources))]
        public string SubtitleBlacklistLanguages { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_SubtitleBlacklistTitles_Subtitle_Blacklist_Titles", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_SubtitleBlacklistTitles_Comma_separated_title_keywords_or_wildcards__Matching_subtitle_streams_are_removed__Default_is_EMPTY_", typeof(Resources))]
        public string SubtitleBlacklistTitles { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_SubtitleBlacklistCodecs_Subtitle_Blacklist_Codecs", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_SubtitleBlacklistCodecs_Comma_separated_codecs_or_wildcards__Matching_subtitle_streams_are_removed__Default_is_EMPTY_", typeof(Resources))]
        public string SubtitleBlacklistCodecs { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_EnableExternalAudioScan_Enable_External_Audio_Scan", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_EnableExternalAudioScan_Scan_audio_tracks_stored_next_to_strm_or_disc_videos_and_merge_them_as_external_streams__Default_is_OFF_", typeof(Resources))]
        public bool EnableExternalAudioScan { get; set; } = false;

        [DisplayNameL("MediaInfoExtractOptions_ExternalAudioExtensions_External_Audio_Extensions", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_ExternalAudioExtensions_Comma_separated_audio_file_extensions_to_scan__Default_is_flac_ac3_dts_dtshd_mka_aac_mp3_truehd_thd_", typeof(Resources))]
        [VisibleCondition(nameof(EnableExternalAudioScan), SimpleCondition.IsTrue)]
        public string ExternalAudioExtensions { get; set; } =
            "flac,ac3,dts,dtshd,mka,aac,mp3,truehd,thd";

        [DisplayName("音乐媒体信息提取")]
        [Description("让音乐条目（Audio）也进入媒体信息提取：非强制任务只挑选缺少 -mediainfo.json 的音乐，" +
                     "避免每次全量重刷；提取结果按现有视频机制持久化到 JSON。需要媒体信息持久化不为「不持久化」。默认关闭。")]
        public bool EnableMusicMediaInfo { get; set; } = false;

        [DisplayNameL("MediaInfoExtractOptions_MediaInfoExcludeKeywords_Media_Info_Exclude_Keywords", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_MediaInfoExcludeKeywords_Comma_separated_keywords_or_wildcards__Items_matching_the_keywords_or_tagged_mediainfo_exclude_are_skipped__Default_is_EMPTY_", typeof(Resources))]
        public string MediaInfoExcludeKeywords { get; set; } = string.Empty;

        [DisplayName("标签黑名单")]
        [Description("逗号或分号分隔的标签名；条目或任一父级带有这些标签时跳过媒体信息提取。与关键词黑名单并列生效。默认留空。")]
        public string MediaInfoExcludeTags { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_VideoThumbnailExcludeKeywords_Video_Thumbnail_Exclude_Keywords", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_VideoThumbnailExcludeKeywords_Comma_separated_keywords_or_wildcards__Items_matching_the_keywords_or_tagged_videothumbnail_exclude_are_skipped__Default_is_EMPTY_", typeof(Resources))]
        public string VideoThumbnailExcludeKeywords { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_VideoThumbnailExcludeMediaContainers_Video_Thumbnail_Exclude_Media_Containers", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_VideoThumbnailExcludeMediaContainers_Comma_separated_media_containers_to_skip_for_chapter_image_and_BIF_extraction__Default_is_EMPTY_", typeof(Resources))]
        public string VideoThumbnailExcludeMediaContainers { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_ImageExtractionTimeoutMultiplier_Image_Extraction_Timeout_Multiplier", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_ImageExtractionTimeoutMultiplier_Multiplier_applied_to_the_default_timeout_of_chapter_image_and_BIF_extraction__Default_is_2_0_", typeof(Resources))]
        [Required]
        public double ImageExtractionTimeoutMultiplier { get; set; } = 2.0;

        [DisplayNameL("MediaInfoExtractOptions_ScreenshotQuality_Screenshot_Quality", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_ScreenshotQuality_JPEG_quality_for_generated_chapter_images__0_keeps_the_original__Default_is_0_", typeof(Resources))]
        [Required, MinValue(0), MaxValue(100)]
        public int ScreenshotQuality { get; set; } = 0;

        [DisplayNameL("MediaInfoExtractOptions_ScreenshotMaxWidth_Maximum_Width", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_ScreenshotMaxWidth_Maximum_width_of_generated_chapter_images__0_is_unlimited__Default_is_0_", typeof(Resources))]
        [Required, MinValue(0)]
        public int ScreenshotMaxWidth { get; set; } = 0;

        [DisplayNameL("MediaInfoExtractOptions_ScreenshotMaxHeight_Maximum_Height", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_ScreenshotMaxHeight_Maximum_height_of_generated_chapter_images__0_is_unlimited__Default_is_0_", typeof(Resources))]
        [Required, MinValue(0)]
        public int ScreenshotMaxHeight { get; set; } = 0;

        [DisplayNameL("MediaInfoExtractOptions_CropUltraWideScreenshots_Crop_Ultra_Wide_Screenshots", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_CropUltraWideScreenshots_Crop_screenshots_wider_than_16_9_to_16_9_by_trimming_the_sides__Default_is_False_", typeof(Resources))]
        public bool CropUltraWideScreenshots { get; set; } = false;

        [DisplayNameL("MediaInfoExtractOptions_CropPortraitScreenshots_Crop_Portrait_Screenshots", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_CropPortraitScreenshots_Crop_vertical_screenshots_to_a_2_3_aspect_ratio__Default_is_False_", typeof(Resources))]
        public bool CropPortraitScreenshots { get; set; } = false;

        [DisplayName("自动裁剪黑边")]
        [Description("检测章节截图里的上下黑边（letterbox）与左右黑边（pillarbox）并裁掉。" +
                     "由插件自行按行/列亮度判定，不依赖 ffmpeg cropdetect。" +
                     "裁剪在 16:9 / 2:3 比例校正之前执行。" +
                     "BIF 缩略图容器由 Emby 直接写入，插件无法逐帧处理，不在裁剪范围内。默认关闭。")]
        public bool CropBlackBars { get; set; } = false;

        [DisplayName("黑边检测：同时处理左右黑边")]
        [Description("开启时同时检测并裁掉左右黑边（pillarbox）；关闭时只处理上下黑边（letterbox）。默认开启。")]
        [VisibleCondition(nameof(CropBlackBars), SimpleCondition.IsTrue)]
        public bool CropBlackBarsPillarbox { get; set; } = true;

        [DisplayName("黑边检测：最大平均亮度")]
        [Description("一行/一列的平均亮度不超过该值才可能是黑边。编码后的黑 rarely 为 0，需要留出余量。默认 16。")]
        [Required, MinValue(0), MaxValue(64)]
        [VisibleCondition(nameof(CropBlackBars), SimpleCondition.IsTrue)]
        public int BlackBarMaxMeanLuminance { get; set; } = 16;

        [DisplayName("黑边检测：最大亮度方差")]
        [Description("一行/一列的亮度方差不超过该值才判为黑边，用于区分真正的黑边与整体偏暗的画面。" +
                     "夜景平均亮度也低，但像素有起伏，不会被误判。默认 8。")]
        [Required, MinValue(0), MaxValue(255)]
        [VisibleCondition(nameof(CropBlackBars), SimpleCondition.IsTrue)]
        public int BlackBarMaxVariance { get; set; } = 8;

        [DisplayName("黑边检测：暗像素占比（%）")]
        [Description("一行/一列中亮度不超过暗像素阈值的像素占比达到该百分比才判为黑边。" +
                     "真正的黑边是均匀的暗，默认 98 只给少量噪点留余量。默认 98。")]
        [Required, MinValue(50), MaxValue(100)]
        [VisibleCondition(nameof(CropBlackBars), SimpleCondition.IsTrue)]
        public int BlackBarMinDarkPixelPercent { get; set; } = 98;

        [DisplayName("黑边检测：最少保留画面（%）")]
        [Description("裁剪后至少保留原画面面积的该百分比。整幅画面几乎全黑时拒绝裁剪，避免把图片裁成一条。默认 50。")]
        [Required, MinValue(10), MaxValue(100)]
        [VisibleCondition(nameof(CropBlackBars), SimpleCondition.IsTrue)]
        public int BlackBarMinContentPercent { get; set; } = 50;

        [DisplayNameL("MediaInfoExtractOptions_DetectHdrVivid_Detect_HDR_Vivid", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_DetectHdrVivid_Probes_the_first_video_frame_for_CUVA_2094_10_metadata_and_tags_matching_videos_as_HDR_Vivid__Default_is_False_", typeof(Resources))]
        public bool DetectHdrVivid { get; set; } = false;

        [DisplayNameL("MediaInfoExtractOptions_EnableDvP7LayerBadge_Show_Dolby_Vision_P7_Layer_Type", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_EnableDvP7LayerBadge_Show_the_Dolby_Vision_P7_enhancement_layer_type__MEL__FEL_or_unknown__as_an_item_tag__Default_is_False_", typeof(Resources))]
        public bool EnableDvP7LayerBadge { get; set; } = false;

        [DisplayNameL("PluginOptions_EnableImageCapture_Enable_Image_Capture", typeof(Resources))]
        [DescriptionL("PluginOptions_EnableImageCapture_Perform_image_capture_for_videos_without_primary_image__Default_is_False_", typeof(Resources))]
        [Required]
        public bool EnableImageCapture { get; set; } = false;

        [DisplayNameL("MediaInfoExtractOptions_ImageCaptureOffset_Image_Capture_Offset", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_ImageCaptureOffset_Image_capture_position_as_a_percentage_of_runtime__Default_is_10_", typeof(Resources))]
        [Required, MinValue(10), MaxValue(90)]
        [VisibleCondition(nameof(EnableImageCapture), SimpleCondition.IsTrue)]
        public int ImageCapturePosition { get; set; } = 10;

        [Browsable(false)]
        [Required]
        public string ImageCaptureExcludeMediaContainers { get; set; } =
            string.Join(",", new[] { MediaContainers.MpegTs, MediaContainers.Ts, MediaContainers.M2Ts });

        public enum PersistMediaInfoOption
        {
            None,
            Default,
            Restore
        }

        [Browsable(false)]
        public List<EditorRadioOption> PersistMediaInfoOptionList { get; set; } = new List<EditorRadioOption>();

        [DisplayName("")]
        [SelectItemsSource(nameof(PersistMediaInfoOptionList))]
        [SelectShowRadioGroup]
        public string PersistMediaInfoMode { get; set; } = PersistMediaInfoOption.None.ToString();

        [DisplayNameL("MediaInfoExtractOptions_MediaInfoJsonRootFolder_MediaInfo_Json_Root_Folder", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_MediaInfoJsonRootFolder_Store_or_load_media_info_JSON_files_under_this_root_folder__Default_is_EMPTY_", typeof(Resources))]
        [EditFolderPicker]
        [VisibleCondition(nameof(PersistMediaInfoMode), ValueCondition.IsNotEqual, PersistMediaInfoOption.None)]
        public string MediaInfoJsonRootFolder { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_EnableIsoExtraction_Enable_ISO_Extraction", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_EnableIsoExtraction_Extract_the_main_video_from_ISO_images_and_register_it_as_an_additional_media_source__Default_is_OFF_", typeof(Resources))]
        public bool EnableIsoExtraction { get; set; } = false;

        [DisplayNameL("MediaInfoExtractOptions_IsoExtractionCacheFolder_ISO_Cache_Folder", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_IsoExtractionCacheFolder_Folder_used_to_cache_videos_extracted_from_ISO_images__Blank_uses_the_plugin_data_folder__Default_is_EMPTY_", typeof(Resources))]
        [EditFolderPicker]
        [VisibleCondition(nameof(EnableIsoExtraction), SimpleCondition.IsTrue)]
        public string IsoExtractionCacheFolder { get; set; } = string.Empty;

        [DisplayNameL("MediaInfoExtractOptions_IsoExtractionWaitSeconds_ISO_Extraction_Wait_Seconds", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_IsoExtractionWaitSeconds_How_long_a_playback_request_waits_for_the_first_extraction_before_it_continues_in_the_background__It_must_be_between_10_and_600__Default_is_60_", typeof(Resources))]
        [Required, MinValue(10), MaxValue(600)]
        [VisibleCondition(nameof(EnableIsoExtraction), SimpleCondition.IsTrue)]
        public int IsoExtractionWaitSeconds { get; set; } = 60;

        [DisplayNameL("MediaInfoExtractOptions_EnableDiscMediaInfoExtraction_Disc_Media_Info_Extraction", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_EnableDiscMediaInfoExtraction_Probe_ISO_images_and_BDMV_VIDEO_TS_folders_and_extract_full_media_info_from_the_main_video__Default_is_True_", typeof(Resources))]
        public bool EnableDiscMediaInfoExtraction { get; set; } = true;

        [DisplayNameL("MediaInfoExtractOptions_DiscMediaInfoExtractionTimeoutSeconds_Disc_Extraction_Timeout_Seconds", typeof(Resources))]
        [DescriptionL("MediaInfoExtractOptions_DiscMediaInfoExtractionTimeoutSeconds_How_long_the_media_info_task_waits_for_an_ISO_extraction_before_it_continues_in_the_background__It_must_be_between_60_and_7200__Default_is_600_", typeof(Resources))]
        [Required, MinValue(60), MaxValue(7200)]
        [VisibleCondition(nameof(EnableDiscMediaInfoExtraction), SimpleCondition.IsTrue)]
        public int DiscMediaInfoExtractionTimeoutSeconds { get; set; } = 600;

        [DisplayNameL("DistributedExtractOptions_EditorTitle_Distributed_Extract", typeof(Resources))]
        public DistributedExtractOptions DistributedExtractOptions { get; set; } =
            new DistributedExtractOptions();

        [DisplayNameL("MovieRefreshOptions_EditorTitle_Movie_Metadata_Refresh", typeof(Resources))]
        public MovieRefreshOptions MovieRefreshOptions { get; set; } = new MovieRefreshOptions();

        [Browsable(false)]
        public IEnumerable<EditorSelectOption> LibraryList { get; set; }

        [DisplayNameL("PluginOptions_LibraryScope_Library_Scope", typeof(Resources))]
        [DescriptionL("PluginOptions_LibraryScope_Library_scope_to_extract__Blank_includes_all_", typeof(Resources))]
        [EditMultilSelect]
        [SelectItemsSource(nameof(LibraryList))]
        public string LibraryScope { get; set; } = string.Empty;
    }
}
