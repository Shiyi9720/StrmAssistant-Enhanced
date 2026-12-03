using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace StrmAssistant.Web.Api
{
    /// <summary>
    /// Serves the per-web-version shortcuts module that adds the plugin's entries to Emby's
    /// item and folder menus. It is unauthenticated because Emby loads the module as part of
    /// the web client itself; the script contains no user data.
    /// </summary>
    [Route("/{Web}/modules/shortcuts.js", "GET", IsHidden = true)]
    [Unauthenticated]
    public class GetShortcutMenu
    {
        public string Web { get; set; }
    }
}
