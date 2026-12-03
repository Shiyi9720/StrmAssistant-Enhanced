using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace StrmAssistant.Web.Api
{
    /// <summary>
    /// Deletes one version of a movie or an episode from disk. When <c>DeleteParent</c> is set
    /// the same version is removed from every episode of the season instead of only the one
    /// item named in the path.
    /// </summary>
    [Route("/Items/{Id}/DeleteVersion", "POST")]
    [Authenticated]
    public class DeleteVersion : IReturnVoid, IReturn
    {
        [ApiMember(Name = "Id", Description = "Item Id", IsRequired = true, DataType = "string",
            ParameterType = "path")]
        public string Id { get; set; }

        [ApiMember(Name = "DeleteParent", Description = "Delete Parent", IsRequired = false,
            DataType = "string", ParameterType = "query")]
        public bool DeleteParent { get; set; }
    }
}
