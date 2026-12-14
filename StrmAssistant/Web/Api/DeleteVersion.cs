using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace StrmAssistant.Web.Api
{
    /// <summary>
    /// Deletes one version of a movie or an episode from disk. When <c>DeleteParent</c> is set
    /// the same version is removed from every episode of the season instead of only the one
    /// item named in the path.
    ///
    /// The endpoint is administrator only: a refused request returns a response with
    /// <c>Success = false</c> and never touches the file system.
    /// </summary>
    [Route("/Items/{Id}/DeleteVersion", "POST")]
    [Authenticated]
    public class DeleteVersion : IReturn<DeleteVersionResponse>, IReturn
    {
        [ApiMember(Name = "Id", Description = "Item Id", IsRequired = true, DataType = "string",
            ParameterType = "path")]
        public string Id { get; set; }

        [ApiMember(Name = "DeleteParent", Description = "Delete Parent", IsRequired = false,
            DataType = "string", ParameterType = "query")]
        public bool DeleteParent { get; set; }
    }

    public class DeleteVersionResponse
    {
        /// <summary>True when the version was deleted.</summary>
        public bool Success { get; set; }

        /// <summary>The reason when the request was refused or nothing was deleted.</summary>
        public string Message { get; set; }
    }
}
