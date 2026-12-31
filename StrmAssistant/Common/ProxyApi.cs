using MediaBrowser.Common.Net;
using MediaBrowser.Model.IO;
using StrmAssistant.Options;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Provides HTTP proxy support for the plugin's outgoing requests.
    /// Emby's own IHttpClient does not expose per-request proxy settings, so proxied requests
    /// are executed with a dedicated HttpClientHandler.Proxy instance instead. The client behind
    /// that handler is shared per proxy configuration so connections are reused.
    /// </summary>
    public static class ProxyApi
    {
        private static readonly char[] WhitelistSeparators = { ',', ';', '\r', '\n', ' ', '\t' };

        // HttpClient keeps its own default of 100 s when the caller does not ask for a timeout.
        private const int DefaultTimeoutMs = 100000;
        private static readonly TimeSpan RetireGracePeriod = TimeSpan.FromSeconds(15);

        private static readonly ConcurrentDictionary<string, HttpClient> ClientPool =
            new ConcurrentDictionary<string, HttpClient>(StringComparer.Ordinal);

        private static readonly object ClientPoolSync = new object();

        public static NetworkOptions GetOptions()
        {
            return Plugin.Instance.GetPluginOptions().NetworkOptions;
        }

        public static bool IsProxyConfigured()
        {
            var options = GetOptions();

            return options.EnableProxyServer && CommonUtility.IsValidProxyUrl(options.ProxyServer);
        }

        public static bool ShouldProxy(string url)
        {
            var options = GetOptions();

            if (!options.EnableProxyServer || !CommonUtility.IsValidProxyUrl(options.ProxyServer))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }

            if (IsLocalHost(uri.Host))
            {
                return false;
            }

            return options.ProxyMode == ProxyModeOption.Global || IsWhitelisted(uri.Host, options.ProxyWhitelist);
        }

        /// <summary>
        /// One client per proxy configuration, reused by every proxied request so that connections
        /// (and TLS handshakes) are pooled instead of rebuilt for each call. A new configuration
        /// retires the previous client, which both releases its connections and makes a changed
        /// proxy address take effect immediately. The handler's own connections are recycled once
        /// they have been idle, so a proxy name that moves in DNS is re-resolved as well.
        /// </summary>
        public static HttpClient GetHttpClient()
        {
            var key = BuildProxyKey();

            if (ClientPool.TryGetValue(key, out var cached)) return cached;

            lock (ClientPoolSync)
            {
                if (ClientPool.TryGetValue(key, out cached)) return cached;

                var client = new HttpClient(CreateHttpClientHandler())
                {
                    // Per-request timeouts are enforced with a linked token source, because the
                    // timeout of a shared client cannot be changed per request.
                    Timeout = Timeout.InfiniteTimeSpan
                };

                foreach (var staleKey in ClientPool.Keys.ToList())
                {
                    if (string.Equals(staleKey, key, StringComparison.Ordinal)) continue;

                    if (ClientPool.TryRemove(staleKey, out var stale)) RetireClient(stale);
                }

                ClientPool[key] = client;

                return client;
            }
        }

        /// <summary>
        /// Builds the handler the proxied requests use. For an http/https proxy this is the
        /// ordinary <see cref="HttpClientHandler"/> with a <see cref="WebProxy"/>; for a SOCKS5
        /// proxy it is a handler whose connection callback opens the tunnel itself, because
        /// netstandard2.1 exposes no SOCKS5 support.
        /// </summary>
        public static HttpMessageHandler CreateHttpClientHandler()
        {
            if (CommonUtility.IsSocks5ProxyUrl(GetOptions().ProxyServer)) return CreateSocks5Handler();

            var handler = new HttpClientHandler
            {
                Proxy = CreateWebProxy(),
                UseProxy = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            return handler;
        }

        /// <summary>
        /// True when the configured proxy is a SOCKS5 one, which needs the tunnel handler.
        /// </summary>
        public static bool IsSocks5Configured()
        {
            return GetOptions().EnableProxyServer && CommonUtility.IsSocks5ProxyUrl(GetOptions().ProxyServer);
        }

        /// <summary>
        /// Builds a handler that tunnels through a SOCKS5 proxy.
        ///
        /// netstandard2.1 has no <c>SocketsHttpHandler</c> and therefore no <c>ConnectCallback</c>
        /// to compile against, but the plugin runs on .NET (Core) where the type does exist. It is
        /// resolved reflectively once and the callback is attached through a compiled expression
        /// tree, which keeps the assembly free of a compile-time dependency on a type the target
        /// framework does not know. A host without the type falls back to the plain handler, so
        /// an http/https proxy keeps working there.
        ///
        /// <c>UseProxy</c> is left off on purpose: with it off the callback receives the real
        /// target endpoint, and <c>InitialRequestMessage</c> still carries the request URI, so
        /// the tunnel is opened to the target rather than to the proxy.
        /// </summary>
        private static HttpMessageHandler CreateSocks5Handler()
        {
            if (!CommonUtility.GetProxyEndpoint(GetOptions().ProxyServer).HasValue)
            {
                throw new InvalidOperationException("ProxyApi - SOCKS5 代理地址不可用");
            }

            var handlerType = ResolveSocks5HandlerType();

            if (handlerType is null)
            {
                Plugin.Instance?.Logger?.Error(
                    "ProxyApi - 当前运行时不支持 SOCKS5（没有 SocketsHttpHandler），代理设置已被忽略");

                return new HttpClientHandler
                {
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
                };
            }

            var handler = (HttpMessageHandler)Activator.CreateInstance(handlerType);

            var connectCallback = handlerType.GetProperty("ConnectCallback",
                BindingFlags.Public | BindingFlags.Instance);

            connectCallback?.SetValue(handler, BuildConnectCallback(connectCallback.PropertyType));

            var useProxy = handlerType.GetProperty("UseProxy", BindingFlags.Public | BindingFlags.Instance);
            useProxy?.SetValue(handler, false);

            var proxy = handlerType.GetProperty("Proxy", BindingFlags.Public | BindingFlags.Instance);
            proxy?.SetValue(handler, null);

            var decompression = handlerType.GetProperty("AutomaticDecompression",
                BindingFlags.Public | BindingFlags.Instance);
            decompression?.SetValue(handler, DecompressionMethods.GZip | DecompressionMethods.Deflate);

            Plugin.Instance?.Logger?.Info("ProxyApi - SOCKS5 代理隧道已启用");

            return handler;
        }

        /// <summary>
        /// Finds <c>System.Net.Http.SocketsHttpHandler</c> in the loaded System.Net.Http assembly.
        /// It is looked up through <see cref="HttpClient"/>'s assembly rather than by name so that
        /// a single-file or trimmed host still resolves it.
        /// </summary>
        private static Type ResolveSocks5HandlerType()
        {
            try
            {
                var type = typeof(HttpClient).Assembly.GetType("System.Net.Http.SocketsHttpHandler");

                if (type != null && typeof(HttpMessageHandler).IsAssignableFrom(type)) return type;

                return null;
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Debug("ProxyApi - 查找 SOCKS5 处理器失败" +
                                               Environment.NewLine + e);
                return null;
            }
        }

        /// <summary>
        /// Builds a delegate of the callback's own <c>Func&lt;SocketsHttpConnectionContext,
        /// CancellationToken, ValueTask&lt;Stream&gt;&gt;</c> shape that forwards to
        /// <see cref="Socks5ConnectAsync"/>. The delegate type is created at runtime, so the
        /// expression tree is the only way to produce one without a compile-time reference.
        /// </summary>
        private static object BuildConnectCallback(Type callbackType)
        {
            var arguments = callbackType.GetGenericArguments();
            var contextType = arguments[0];
            var cancellationTokenType = arguments[1];

            var method = typeof(ProxyApi).GetMethod(nameof(Socks5ConnectAsync),
                BindingFlags.NonPublic | BindingFlags.Static);

            var context = Expression.Parameter(contextType, "context");
            var cancellationToken = Expression.Parameter(cancellationTokenType, "cancellationToken");

            var call = Expression.Call(method,
                Expression.Convert(context, typeof(object)),
                Expression.Convert(cancellationToken, typeof(CancellationToken)));

            // The method returns Task<Stream> while the callback must return ValueTask<Stream>.
            // ValueTask<T> declares no conversion operator, so the wrapper is built through its
            // Task<T> constructor; that is the only shape that works on every runtime that has
            // SocketsHttpHandler. A runtime that exposes neither cannot host the tunnel at all, so
            // it is reported instead of silently producing a handler that fails on first use.
            var valueTaskType = arguments[2];
            var fromTask = valueTaskType.GetConstructor(new[] { typeof(Task<Stream>) });

            if (fromTask is null)
            {
                throw new InvalidOperationException(
                    "ProxyApi - 当前运行时没有 ValueTask<Stream>(Task<Stream>) 构造函数，无法启用 SOCKS5");
            }

            Expression body = Expression.New(fromTask, call);

            return Expression.Lambda(callbackType, body, context, cancellationToken).Compile();
        }

        /// <summary>
        /// Opens the SOCKS5 tunnel for one connection. The target comes from the request URI on
        /// the context, because <c>DnsEndPoint</c> is only reliable with the proxy disabled.
        /// </summary>
        private static async Task<Stream> Socks5ConnectAsync(object context, CancellationToken cancellationToken)
        {
            var endpoint = CommonUtility.GetProxyEndpoint(GetOptions().ProxyServer);

            if (!endpoint.HasValue)
            {
                throw new InvalidOperationException("ProxyApi - SOCKS5 代理地址不可用");
            }

            var requestUri = ResolveRequestUri(context);

            if (requestUri is null)
            {
                throw new InvalidOperationException("ProxyApi - SOCKS5 隧道拿不到请求地址");
            }

            return await Socks5Client.ConnectAsync(endpoint.Value, requestUri.Host, requestUri.Port,
                    OpenProxyConnectionAsync, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>Reads the request URI off the connection context.</summary>
        private static Uri ResolveRequestUri(object context)
        {
            if (context is null) return null;

            var message = context.GetType()
                .GetProperty("InitialRequestMessage", BindingFlags.Public | BindingFlags.Instance)
                ?.GetValue(context) as HttpRequestMessage;

            return message?.RequestUri;
        }

        /// <summary>
        /// Opens the TCP connection to the proxy itself. The connect is bounded by
        /// <see cref="Socks5Client.HandshakeTimeout"/> because <see cref="TcpClient.ConnectAsync"/>
        /// honours neither a token nor a timeout, so an unreachable proxy would otherwise hang
        /// until the operating system gives up.
        ///
        /// The returned stream owns the <see cref="TcpClient"/>: <see cref="TcpClient.GetStream"/>
        /// hands back a stream that does not close the socket when disposed, so without the
        /// wrapper every tunnelled request would leak its socket.
        /// </summary>
        private static async Task<Stream> OpenProxyConnectionAsync(ProxyEndpoint proxy,
            CancellationToken cancellationToken)
        {
            var client = new TcpClient();

            try
            {
                using var connectSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectSource.CancelAfter(Socks5Client.HandshakeTimeout);

                var connect = client.ConnectAsync(proxy.Host, proxy.Port);

                var completed = await Task.WhenAny(connect, Task.Delay(Timeout.Infinite, connectSource.Token))
                    .ConfigureAwait(false);

                if (completed != connect)
                {
                    // CancellationToken does not interrupt the in-flight connect, so the attempt is
                    // abandoned; the socket is disposed below, which closes it.
                    throw cancellationToken.IsCancellationRequested
                        ? new OperationCanceledException(cancellationToken)
                        : (Exception)new TimeoutException("Socks5 - 连接代理 " + proxy.Host + ":" + proxy.Port +
                                                          " 超时");
                }

                // Surfaces a connect failure (refused, unreachable, unresolvable) before the
                // handshake starts.
                await connect.ConfigureAwait(false);

                return new TcpClientStream(client);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        /// <summary>
        /// A stream that closes the owning <see cref="TcpClient"/> with itself, so a tunnelled
        /// connection releases its socket when the HTTP stack disposes the stream.
        /// </summary>
        private sealed class TcpClientStream : Stream
        {
            private readonly TcpClient _client;
            private readonly NetworkStream _inner;
            private bool _disposed;

            public TcpClientStream(TcpClient client)
            {
                _client = client;
                _inner = client.GetStream();
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) =>
                _inner.FlushAsync(cancellationToken);

            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);

            public override void Write(byte[] buffer, int offset, int count) =>
                _inner.Write(buffer, offset, count);

            public override Task WriteAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken) => _inner.WriteAsync(buffer, offset, count, cancellationToken);

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (!_disposed && disposing)
                {
                    _disposed = true;

                    try
                    {
                        _inner.Dispose();
                    }
                    finally
                    {
                        _client.Dispose();
                    }
                }

                base.Dispose(disposing);
            }
        }

        // Credentials are part of the identity but must not be readable from the key.
        private static string BuildProxyKey()
        {
            if (!CommonUtility.TryParseProxyUrl(GetOptions().ProxyServer, out var schema, out var host, out var port,
                    out var username, out var password))
            {
                return "unconfigured";
            }

            var raw = string.Join("|", schema, host, port.ToString(CultureInfo.InvariantCulture),
                username, password);

            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));

                return string.Concat(hash.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
            }
        }

        // The client lives in a pool entry that is only reachable while its configuration is the
        // active one, so its connections can still be serving a request that was already sent.
        private static void RetireClient(HttpClient client)
        {
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(RetireGracePeriod).ConfigureAwait(false);
                    client.Dispose();
                }
                catch (Exception e)
                {
                    // expected: best effort; the handler is collected with the client.
                    Plugin.Instance?.Logger?.Debug("ProxyApi - 释放已退役的客户端失败" +
                                                   Environment.NewLine + e);
                }
            });
        }

        public static WebProxy CreateWebProxy()
        {
            var options = GetOptions();

            if (!CommonUtility.TryParseProxyUrl(options.ProxyServer, out var schema, out var host, out var port,
                    out var username, out var password))
            {
                return null;
            }

            var proxyUri = new UriBuilder(schema, host, port).Uri;
            var proxy = new WebProxy(proxyUri);

            if (!string.IsNullOrEmpty(username))
            {
                proxy.Credentials = new NetworkCredential(username, password);
            }

            return proxy;
        }

        public static IHttpClient Wrap(IHttpClient httpClient)
        {
            if (httpClient is null || httpClient is ProxyHttpClient) return httpClient;

            return new ProxyHttpClient(httpClient);
        }

        /// <summary>
        /// Replaces the IHttpClient fields of a server provider with a proxy-aware wrapper.
        /// Used for providers (TMDB, OpenSubtitles) that create their own outgoing requests.
        /// </summary>
        public static void PatchProviderHttpClients(object provider)
        {
            if (provider is null) return;

            for (var type = provider.GetType(); type != null && type != typeof(object); type = type.BaseType)
            {
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public |
                                                     BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (!typeof(IHttpClient).IsAssignableFrom(field.FieldType)) continue;

                    if (field.GetValue(provider) is IHttpClient httpClient && !(httpClient is ProxyHttpClient))
                    {
                        field.SetValue(provider, Wrap(httpClient));
                    }
                }
            }
        }

        private static bool IsWhitelisted(string host, string whitelist)
        {
            if (string.IsNullOrWhiteSpace(whitelist)) return false;

            foreach (var entry in whitelist.Split(WhitelistSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                var domain = entry.Trim().TrimStart('.').ToLowerInvariant();

                if (domain.Length == 0) continue;

                var subdomainOnly = domain.StartsWith("*.", StringComparison.Ordinal);

                if (subdomainOnly) domain = domain.Substring(2);

                if (domain.Length == 0) continue;

                if (string.Equals(host, domain, StringComparison.OrdinalIgnoreCase)) return true;

                if (!subdomainOnly && host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)) return true;

                if (subdomainOnly && host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        private static bool IsLocalHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return true;

            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (IPAddress.TryParse(host.Trim('[', ']'), out var address))
            {
                if (IPAddress.IsLoopback(address)) return true;

                if (address.AddressFamily == AddressFamily.InterNetwork)
                {
                    var bytes = address.GetAddressBytes();

                    return bytes[0] == 10 ||
                           bytes[0] == 127 ||
                           bytes[0] == 169 && bytes[1] == 254 ||
                           bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31 ||
                           bytes[0] == 192 && bytes[1] == 168;
                }

                if (address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.Equals(IPAddress.IPv6Loopback);
                }

                return false;
            }

            // A host name without a dot is usually a machine name on the local network.
            return !host.Contains(".");
        }

        internal sealed class ProxyHttpClient : IHttpClient
        {
            private readonly IHttpClient _inner;

            public ProxyHttpClient(IHttpClient inner)
            {
                _inner = inner;
            }

            public Task<HttpResponseInfo> GetResponse(HttpRequestOptions options)
            {
                return ProxyApi.ShouldProxy(options?.Url)
                    ? SendForResponseAsync(options, "GET")
                    : _inner.GetResponse(options);
            }

            public Task<Stream> Get(HttpRequestOptions options)
            {
                return ProxyApi.ShouldProxy(options?.Url)
                    ? SendForStreamAsync(options, "GET")
                    : _inner.Get(options);
            }

            public Task<HttpResponseInfo> SendAsync(HttpRequestOptions options, string httpMethod)
            {
                return ProxyApi.ShouldProxy(options?.Url)
                    ? SendForResponseAsync(options, httpMethod)
                    : _inner.SendAsync(options, httpMethod);
            }

            public Task<HttpResponseInfo> Post(HttpRequestOptions options)
            {
                return ProxyApi.ShouldProxy(options?.Url)
                    ? SendForResponseAsync(options, "POST")
                    : _inner.Post(options);
            }

            public async Task<string> GetTempFile(HttpRequestOptions options)
            {
                if (!ProxyApi.ShouldProxy(options?.Url)) return await _inner.GetTempFile(options).ConfigureAwait(false);

                var response = await SendForResponseAsync(options, "GET", true).ConfigureAwait(false);

                return response?.TempFilePath;
            }

            public async Task<HttpResponseInfo> GetTempFileResponse(HttpRequestOptions options)
            {
                if (!ProxyApi.ShouldProxy(options?.Url))
                {
                    return await _inner.GetTempFileResponse(options).ConfigureAwait(false);
                }

                return await SendForResponseAsync(options, "GET", true).ConfigureAwait(false);
            }

            public IDisposable GetConnectionContext(HttpRequestOptions options)
            {
                return _inner.GetConnectionContext(options);
            }

            private async Task<Stream> SendForStreamAsync(HttpRequestOptions options, string httpMethod)
            {
                var response = await SendForResponseAsync(options, httpMethod).ConfigureAwait(false);

                return response?.Content;
            }

            private async Task<HttpResponseInfo> SendForResponseAsync(HttpRequestOptions options, string httpMethod,
                bool writeToTempFile = false)
            {
                var client = ProxyApi.GetHttpClient();

                using var timeoutSource = CreateTimeoutSource(options);
                var cancellationToken = timeoutSource.Token;

                using var request = CreateRequest(options, httpMethod);
                using var response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                // Emby's native IHttpClient throws when ThrowOnErrorResponse is set (its default)
                // and the response is not a success; the proxied path used to return the error body
                // as if it were a normal response, so providers that expect to catch HttpException
                // instead deserialized an error page. Match the native semantics here.
                if (options.ThrowOnErrorResponse && !response.IsSuccessStatusCode)
                {
                    throw new MediaBrowser.Model.Net.HttpException(
                        "The remote server returned an error: (" + (int)response.StatusCode + ") " +
                        response.ReasonPhrase)
                    {
                        StatusCode = response.StatusCode
                    };
                }

                var sourceStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                var memoryStream = new MemoryStream();
                var handedOver = false;

                try
                {
                    await sourceStream.CopyToAsync(memoryStream, 81920, cancellationToken)
                        .ConfigureAwait(false);
                    memoryStream.Position = 0;

                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var header in response.Headers)
                    {
                        headers[header.Key] = string.Join(",", header.Value);
                    }

                    foreach (var header in response.Content.Headers)
                    {
                        headers[header.Key] = string.Join(",", header.Value);
                    }

                    var result = new HttpResponseInfo
                    {
                        StatusCode = response.StatusCode,
                        ContentType = response.Content.Headers.ContentType?.ToString(),
                        ResponseUrl = options.Url,
                        ContentLength = memoryStream.Length,
                        Headers = headers
                    };

                    if (writeToTempFile)
                    {
                        var tempFilePath = GetTempFilePath();
                        await File.WriteAllBytesAsync(tempFilePath, memoryStream.ToArray(), cancellationToken)
                            .ConfigureAwait(false);

                        result.TempFilePath = tempFilePath;
                    }
                    else
                    {
                        // Ownership of the buffer moves to the response; it must not be disposed below.
                        result.Content = memoryStream;
                        handedOver = true;
                    }

                    return result;
                }
                finally
                {
                    // Releases the buffer when the write failed or when nothing took it over.
                    if (!handedOver) memoryStream.Dispose();
                }
            }

            // The client is shared, so its Timeout cannot carry a per-request value: the caller's
            // token is linked with the requested timeout instead, which the whole transfer honours.
            // A timeout surfaces as a cancellation of this source only, never of the caller's token.
            private static CancellationTokenSource CreateTimeoutSource(HttpRequestOptions options)
            {
                var timeoutMs = options.TimeoutMs > 0 ? options.TimeoutMs : ProxyApi.DefaultTimeoutMs;

                var source = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken);
                source.CancelAfter(timeoutMs);

                return source;
            }

            private static HttpRequestMessage CreateRequest(HttpRequestOptions options, string httpMethod)
            {
                var request = new HttpRequestMessage(new HttpMethod(httpMethod ?? "GET"), options.Url);

                if (!string.IsNullOrEmpty(options.AcceptHeader))
                {
                    request.Headers.TryAddWithoutValidation("Accept", options.AcceptHeader);
                }

                if (!string.IsNullOrEmpty(options.UserAgent))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent", options.UserAgent);
                }

                if (options.RequestHeaders != null)
                {
                    foreach (var header in options.RequestHeaders)
                    {
                        if (string.IsNullOrEmpty(header.Key) || header.Value is null) continue;

                        if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                        {
                            request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value);
                        }
                    }
                }

                if (options.RequestHttpContent != null)
                {
                    request.Content = options.RequestHttpContent;
                }
                else if (!options.RequestContentBytes.IsEmpty)
                {
                    request.Content = new ByteArrayContent(options.RequestContentBytes.ToArray());
                }
                else if (!options.RequestContent.IsEmpty)
                {
                    var stringContent = new StringContent(options.RequestContent.ToString(), Encoding.UTF8);

                    if (!string.IsNullOrEmpty(options.RequestContentType))
                    {
                        // StringContent seeds a default "text/plain; charset=utf-8".
                        // TryAddWithoutValidation would *append* to that value, producing a malformed
                        // "text/plain; charset=utf-8, application/json" header. Remove the default
                        // first so the caller's type is the only one on the wire.
                        stringContent.Headers.Remove("Content-Type");
                        stringContent.Headers.TryAddWithoutValidation("Content-Type", options.RequestContentType);
                    }

                    request.Content = stringContent;
                }

                return request;
            }

            private static string GetTempFilePath()
            {
                var tempDirectory = Plugin.Instance.ApplicationPaths.TempDirectory;

                Directory.CreateDirectory(tempDirectory);

                return Path.Combine(tempDirectory, Guid.NewGuid().ToString("N") + ".tmp");
            }
        }
    }
}
