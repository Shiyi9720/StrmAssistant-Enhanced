using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.ScheduledTask
{
    /// <summary>
    /// Common skeleton for the plugin's configurable scheduled tasks. The parts of the Emby
    /// task contracts that every task answers the same way (category text, empty trigger list,
    /// the enabled/logged flags) live here, so a concrete task only declares what differs.
    /// </summary>
    public abstract class ScheduledTaskBase : IScheduledTask, IConfigurableScheduledTask
    {
        protected static ILogger Logger => Plugin.Instance?.Logger;

        public abstract string Key { get; }

        public abstract string Name { get; }

        public abstract string Description { get; }

        public virtual string Category => LocalizedText.Get("PluginOptions_EditorTitle_Strm_Assistant");

        public virtual bool IsHidden => false;

        public virtual bool IsEnabled => true;

        public virtual bool IsLogged => true;

        public virtual IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

        public abstract Task Execute(CancellationToken cancellationToken, IProgress<double> progress);
    }
}
