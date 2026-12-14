using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace StrmAssistant.Web.Api
{
    /// <summary>
    /// Describes the request for the plugin's own web-client bundle. The bundle carries the code
    /// behind the shortcut menu and the intro settings page and is loaded by the web client
    /// itself, so the route stays anonymous - it exposes no user data.
    /// </summary>
    /// <remarks>
    /// The route is version agnostic on purpose: <c>{Web}</c> swallows the web client segment
    /// (<c>web</c> on current Emby builds), so one route serves every web client the server ships.
    /// </remarks>
    [Route("/{Web}/components/strmassistant/strmassistant.js", "GET", IsHidden = true)]
    [Unauthenticated]
    public sealed class GetStrmAssistantJs
    {
        /// <summary>
        /// Creates an empty request. The web client segment is filled in by the route matcher.
        /// </summary>
        public GetStrmAssistantJs()
        {
            Web = string.Empty;
            ResourceName = string.Empty;
        }

        /// <summary>Web client segment of the URL, for example <c>web</c>.</summary>
        [ApiMember(Name = "Web", Description = "Web client segment of the request path",
            IsRequired = true, DataType = "string", ParameterType = "path")]
        public string Web { get; set; }

        /// <summary>
        /// Optional selector for a single resource inside the bundle. It is kept for callers
        /// that ask for one named file; an empty value means "the whole bundle".
        /// </summary>
        [ApiMember(Name = "ResourceName", Description = "Optional name of a single bundled resource",
            IsRequired = false, DataType = "string", ParameterType = "query")]
        public string ResourceName { get; set; }
    }
}
