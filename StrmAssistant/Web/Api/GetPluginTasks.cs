using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using System.Collections.Generic;

namespace StrmAssistant.Web.Api
{
    /// <summary>
    /// The scheduled tasks of the plugin. Administrator only: a refused request returns the
    /// refusal message and an empty list, it never leaks the tasks.
    /// </summary>
    [Route("/StrmAssistant/Tasks", "GET")]
    [Authenticated]
    public class GetPluginTasks : IReturn<PluginTasksResponse>
    {
    }

    public class PluginTasksResponse
    {
        /// <summary>The plugin's own scheduled tasks.</summary>
        public List<PluginTaskInfo> Tasks { get; set; } = new List<PluginTaskInfo>();

        /// <summary>
        /// Set when the request was refused. The list is empty in that case, the message
        /// tells why.
        /// </summary>
        public string Message { get; set; }
    }

    public class PluginTaskInfo
    {
        public string Id { get; set; }
        public string Key { get; set; }
        public string Name { get; set; }
        public string Category { get; set; }
        public string State { get; set; }
        public bool IsRunning { get; set; }
        public double? Progress { get; set; }
    }
}
