using Emby.Web.GenericEdit;
using MediaBrowser.Model.Attributes;
using StrmAssistant.Properties;
using System.ComponentModel;

namespace StrmAssistant.Options
{
    /// <summary>
    /// Options for the optional TheOtherDB lookup, the fourth intro/credits source.
    ///
    /// TheOtherDB (theotherdb.org) indexes playback versions of Chinese and foreign titles by
    /// TMDB id and serves them through a documented public endpoint
    /// (<c>POST https://playback.theotherdb.org/api/metadata</c>). Reading needs no key; a key
    /// only raises the rate limit and is sent as a bearer token.
    ///
    /// The source is off by default and only fills in segments the higher priority sources did
    /// not provide, exactly like SkipDB. Its results are written through the same chapter marker
    /// store, so there is no separate write path.
    /// </summary>
    public class TodbOptions : EditableOptionsBase
    {
        [DisplayName("TheOtherDB")]
        public override string EditorTitle => "TheOtherDB";

        [DisplayName("启用 TheOtherDB")]
        [Description("在 IntroDb / SkipDB 之外，把 TheOtherDB（theotherdb.org）作为片头片尾数据源查询。" +
                     "仅补齐更高优先级的源没有提供的片段。默认关闭。")]
        [Required]
        public bool EnableTodb { get; set; } = false;

        [DisplayName("TheOtherDB 优先级")]
        [Description("数值越小越先查询。IntroDb 两个源固定为 1 和 2，SkipDB 默认为 3，本项默认为 4，" +
                     "因此默认排在最后。要让 TheOtherDB 先于 SkipDB 查询，把它设成 3 并把 SkipDB 调到 4。默认 4。")]
        [MinValue(1), MaxValue(99)]
        [VisibleCondition(nameof(EnableTodb), SimpleCondition.IsTrue)]
        public int TodbPriority { get; set; } = 4;

        [DisplayName("播放密钥（可选）")]
        [Description("TheOtherDB 播放密钥（playback key），填写后以 Authorization: Bearer 发送。" +
                     "读取接口公开，不填也能查询，只是速率受限。默认留空。")]
        [VisibleCondition(nameof(EnableTodb), SimpleCondition.IsTrue)]
        public string TodbApiKey { get; set; } = string.Empty;

        [DisplayName("按时长挑选版本")]
        [Description("一个条目在 TheOtherDB 可能有多个播放版本（各平台片长不同）。开启后选取片长最接近本条目时长的版本，" +
                     "关闭则取第一个带可用片段的版本。默认开启。")]
        [VisibleCondition(nameof(EnableTodb), SimpleCondition.IsTrue)]
        public bool TodbDurationMatching { get; set; } = true;

        [DisplayName("缓存天数")]
        [Description("TheOtherDB 查询结果复用多少天后再重新查询。默认 30。")]
        [MinValue(1), MaxValue(365)]
        [VisibleCondition(nameof(EnableTodb), SimpleCondition.IsTrue)]
        public int TodbCacheDays { get; set; } = 30;
    }
}
