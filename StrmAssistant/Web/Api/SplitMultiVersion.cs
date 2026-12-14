using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace StrmAssistant.Web.Api
{
    /// <summary>
    /// Splits a movie with several versions into independent entries. Administrator only: a
    /// refused request returns a response with <c>Success = false</c> and leaves the library
    /// untouched.
    /// </summary>
    [Route("/Items/{Id}/SplitMultiVersion", "POST")]
    [Authenticated]
    public class SplitMultiVersion : IReturn<SplitMultiVersionResponse>, IReturn
    {
        [ApiMember(Name = "Id", Description = "Item Id", IsRequired = true, DataType = "string",
            ParameterType = "path")]
        public string Id { get; set; }
    }

    public class SplitMultiVersionResponse
    {
        /// <summary>True when the movie was split.</summary>
        public bool Success { get; set; }

        /// <summary>The reason when the request was refused or nothing was split.</summary>
        public string Message { get; set; }
    }
}
