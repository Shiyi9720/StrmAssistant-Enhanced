using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace StrmAssistant.Web.Api
{
    /// <summary>
    /// Creates a copy of an existing virtual folder: the same library options, but with every
    /// media path dropped so the user can attach a different share. The source library id
    /// travels in the request body as <c>Id</c>.
    /// </summary>
    [Route("/Library/VirtualFolders/Copy", "POST")]
    [Authenticated(Roles = "Admin")]
    public class CopyVirtualFolder : IReturnVoid, IReturn
    {
        public string Id { get; set; }
    }
}
