using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace StrmAssistant.Web.Api
{
    /// <summary>
    /// Asks the server to duplicate an existing virtual folder. The copy keeps the library
    /// options of its source but drops every media path, so the user can point the new library
    /// at another share without touching the original one.
    /// </summary>
    /// <remarks>
    /// The source library is addressed by its item id, which travels in the request body as
    /// <c>Id</c>. The endpoint is restricted to administrators because it creates a library.
    /// </remarks>
    [Route("/Library/VirtualFolders/Copy", "POST")]
    [Authenticated(Roles = "Admin")]
    public sealed class CopyVirtualFolder : IReturnVoid, IReturn
    {
        /// <summary>Creates an empty request; the route fills in the source library id.</summary>
        public CopyVirtualFolder()
        {
            Id = string.Empty;
        }

        /// <summary>Item id of the library that is copied.</summary>
        [ApiMember(Name = "Id", Description = "Item id of the library that is copied",
            IsRequired = true, DataType = "string", ParameterType = "body")]
        public string Id { get; set; }
    }
}
