using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace StrmAssistant.Web.Api
{
    /// <summary>
    /// Serves the plugin's web-client bundle (the code behind the shortcut menu and the intro
    /// settings page). Like <see cref="GetShortcutMenu"/> it is loaded by the web client itself,
    /// hence unauthenticated.
    /// </summary>
    [Route("/{Web}/components/strmassistant/strmassistant.js", "GET", IsHidden = true)]
    [Unauthenticated]
    public class GetStrmAssistantJs
    {
        public string Web { get; set; }

        public string ResourceName { get; set; }
    }
}
