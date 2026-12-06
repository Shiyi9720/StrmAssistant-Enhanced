using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace StrmAssistant.Web.Api
{
    /// <summary>
    /// Describes the request for the patched shortcuts module of the web client. The module is
    /// Emby's own <c>modules/shortcuts.js</c> with the plugin's command source appended, so the
    /// plugin's entries show up in the item and folder context menus.
    /// </summary>
    /// <remarks>
    /// The web client loads the module as part of itself, therefore the route is anonymous; the
    /// delivered script only contains menu wiring and no user data.
    /// </remarks>
    [Route("/{Web}/modules/shortcuts.js", "GET", IsHidden = true)]
    [Unauthenticated]
    public sealed class GetShortcutMenu
    {
        /// <summary>
        /// Creates an empty request. The web client segment is filled in by the route matcher.
        /// </summary>
        public GetShortcutMenu()
        {
            Web = string.Empty;
        }

        /// <summary>Web client segment of the URL, for example <c>web</c>.</summary>
        [ApiMember(Name = "Web", Description = "Web client segment of the request path",
            IsRequired = true, DataType = "string", ParameterType = "path")]
        public string Web { get; set; }
    }
}
