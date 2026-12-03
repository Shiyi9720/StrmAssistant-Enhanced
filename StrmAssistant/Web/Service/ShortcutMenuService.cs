using System;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using StrmAssistant.Web.Api;
using StrmAssistant.Web.Helper;

namespace StrmAssistant.Web.Service
{
    [Unauthenticated]
    public class ShortcutMenuService : IService, IRequiresRequest
    {
        private const string JavaScriptContentType = "application/x-javascript";

        private readonly IHttpResultFactory _resultFactory;

        public ShortcutMenuService(IHttpResultFactory resultFactory) => _resultFactory = resultFactory;

        public IRequest Request { get; set; }

        public object Get(GetStrmAssistantJs request)
        {
            var js = ShortcutMenuHelper.StrmAssistantJs;

            // Resource initialization can fail; return an empty script instead of throwing.
            return js is null
                ? ServeBytes(ReadOnlyMemory<byte>.Empty)
                : ServeBytes(js.GetBuffer());
        }

        public object Get(GetShortcutMenu request)
        {
            return ServeText(ShortcutMenuHelper.GetShortcutsScript().AsSpan());
        }

        private object ServeBytes(ReadOnlyMemory<byte> content)
        {
            return _resultFactory.GetResult(Request, content, JavaScriptContentType);
        }

        private object ServeText(ReadOnlySpan<char> content)
        {
            return _resultFactory.GetResult(Request, content, JavaScriptContentType);
        }
    }
}
