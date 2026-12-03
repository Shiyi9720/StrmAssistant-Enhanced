using System;

using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace StrmAssistant.Web.Api
{
    /// <summary>
    /// Endpoint behind the shortcut menu action that clears the intro and credits markers of a
    /// series or a season. One item per request; the markers of its episodes are removed by the
    /// chapter service.
    /// </summary>
    [Authenticated(Roles = "Admin")]
    [Route("/Items/{Id}/ClearIntro", "POST")]
    public class ClearIntro : IReturnVoid, IReturn
    {
        private string _id;

        /// <summary>
        /// Id of the series or season whose markers are removed. The id travels in the route, so a
        /// request cannot redirect the cleanup to a different item.
        /// </summary>
        [ApiMember(Name = "Id", DataType = "string", ParameterType = "path",
            Description = "Item Id", IsRequired = true)]
        public string Id
        {
            get
            {
                return _id;
            }

            set
            {
                // Emby hands the route token to the serializer unchanged.
                _id = value;
            }
        }
    }
}
