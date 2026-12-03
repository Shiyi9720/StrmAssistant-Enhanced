using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using StrmAssistant.Common;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// J-16.2: the proxied POST path builds a StringContent for RequestContent. StringContent seeds
    /// a default "text/plain; charset=utf-8"; if the caller's RequestContentType is added with
    /// TryAddWithoutValidation on top of it the value is *appended*, producing the malformed header
    /// "text/plain; charset=utf-8, application/json". These checks drive the real
    /// ProxyApi.CreateRequest and inspect the exact bytes a server would receive.
    /// </summary>
    internal static class J16ProxyContentTypeTests
    {
        private static readonly MethodInfo CreateRequest = typeof(ProxyApi)
            .GetNestedType("ProxyHttpClient", BindingFlags.NonPublic)?
            .GetMethod("CreateRequest", BindingFlags.NonPublic | BindingFlags.Static);

        public static void Run(TestRunner runner)
        {
            runner.Section("J-16.2. ProxyApi POST Content-Type");

            runner.Check("CreateRequest is discoverable", CreateRequest != null);

            if (CreateRequest == null) return;

            ExplicitJsonContentTypeOnTheWire(runner);
            NoContentTypeKeepsDefault(runner);
            BytesBranchUsesByteArrayContent(runner);
            RawHttpContentPassthrough(runner);
        }

        /// <summary>The bug: the server must see exactly "application/json", not a combined value.</summary>
        private static void ExplicitJsonContentTypeOnTheWire(TestRunner runner)
        {
            var payload = "{\"MediaInfo\":1}";

            var (rawContentType, rawBody) = SendAndCapture((options, port) =>
            {
                options.Url = "http://127.0.0.1:" + port + "/submit";
                options.RequestContent = payload.AsMemory();
                options.RequestContentType = "application/json";
            }, "POST");

            runner.EqualString("wire Content-Type is exactly application/json",
                "application/json", rawContentType);
            runner.Check("wire Content-Type does not carry the text/plain default",
                rawContentType != null &&
                rawContentType.IndexOf("text/plain", StringComparison.OrdinalIgnoreCase) < 0,
                "got '" + rawContentType + "'");
            runner.Check("wire body is the JSON payload (not a type name)",
                rawBody != null && rawBody.Contains(payload),
                "got '" + rawBody + "'");
        }

        /// <summary>With no RequestContentType the StringContent default must be left untouched.</summary>
        private static void NoContentTypeKeepsDefault(TestRunner runner)
        {
            var (rawContentType, _) = SendAndCapture((options, port) =>
            {
                options.Url = "http://127.0.0.1:" + port + "/submit";
                options.RequestContent = "plain".AsMemory();
            }, "POST");

            runner.Check("no explicit type keeps the text/plain default",
                rawContentType != null &&
                rawContentType.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase) &&
                rawContentType.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) < 0,
                "got '" + rawContentType + "'");
        }

        /// <summary>The byte-array branch must use ByteArrayContent and not touch Content-Type.</summary>
        private static void BytesBranchUsesByteArrayContent(TestRunner runner)
        {
            var bytes = Encoding.UTF8.GetBytes("{\"x\":2}");

            var request = BuildRequest(runner, (options, _) =>
            {
                options.Url = "http://127.0.0.1:9/unused";
                options.RequestContentBytes = bytes.AsMemory();
                options.RequestContentType = "application/json";
            }, "POST");

            if (request == null) return;

            runner.Check("bytes branch uses ByteArrayContent",
                request.Content is ByteArrayContent, request.Content?.GetType().Name);
        }

        /// <summary>An explicit RequestHttpContent must be used as-is.</summary>
        private static void RawHttpContentPassthrough(TestRunner runner)
        {
            var supplied = new StringContent("{\"raw\":1}", Encoding.UTF8, "application/json");

            var request = BuildRequest(runner, (options, _) =>
            {
                options.Url = "http://127.0.0.1:9/unused";
                options.RequestHttpContent = supplied;
            }, "POST");

            if (request == null) return;

            runner.Check("RequestHttpContent is used verbatim",
                ReferenceEquals(request.Content, supplied));
        }

        // -------- helpers --------

        private static HttpRequestMessage BuildRequest(TestRunner runner, Action<HttpRequestOptions, int> configure,
            string method)
        {
            var options = new HttpRequestOptions();
            configure(options, 0);

            try
            {
                return (HttpRequestMessage)CreateRequest.Invoke(null, new object[] { options, method });
            }
            catch (Exception e)
            {
                runner.Check("CreateRequest threw (" + method + ")", false,
                    (e.InnerException ?? e).GetType().Name + ": " + (e.InnerException ?? e).Message);
                return null;
            }
        }

        /// <summary>
        /// Builds the request via the real CreateRequest, sends it with a real HttpClient to a raw
        /// TCP server on an OS-assigned port, and returns the exact Content-Type header and body
        /// bytes the server read off the socket.
        /// </summary>
        private static (string contentType, string body) SendAndCapture(
            Action<HttpRequestOptions, int> configure, string method)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();

            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;

                var serverTask = Task.Run(async () =>
                {
                    using var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    using var stream = client.GetStream();

                    var headerBuffer = new StringBuilder();
                    var one = new byte[1];
                    string contentType = null;
                    int contentLength = 0;

                    // Read until the end of the header block.
                    while (!headerBuffer.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var n = await stream.ReadAsync(one, 0, 1).ConfigureAwait(false);
                        if (n <= 0) break;
                        headerBuffer.Append((char)one[0]);

                        if (headerBuffer.Length > 65536) break;
                    }

                    foreach (var line in headerBuffer.ToString().Split(new[] { "\r\n" },
                                 StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase))
                        {
                            contentType = line.Substring("Content-Type:".Length).Trim();
                        }
                        else if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                                 int.TryParse(line.Substring("Content-Length:".Length).Trim(), out var len))
                        {
                            contentLength = len;
                        }
                    }

                    // Read the body.
                    var body = new byte[contentLength];
                    var read = 0;
                    while (read < contentLength)
                    {
                        var n = await stream.ReadAsync(body, read, contentLength - read).ConfigureAwait(false);
                        if (n <= 0) break;
                        read += n;
                    }

                    var response = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}");
                    await stream.WriteAsync(response, 0, response.Length).ConfigureAwait(false);

                    return (contentType, contentLength > 0 ? Encoding.UTF8.GetString(body) : string.Empty);
                });

                var options = new HttpRequestOptions();
                configure(options, port);

                var request = (HttpRequestMessage)CreateRequest.Invoke(null, new object[] { options, method });

                using var httpClient = new HttpClient();
                using var resp = httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead)
                    .GetAwaiter().GetResult();

                var result = serverTask.Wait(TimeSpan.FromSeconds(10))
                    ? serverTask.Result
                    : (null, null);

                return result;
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
