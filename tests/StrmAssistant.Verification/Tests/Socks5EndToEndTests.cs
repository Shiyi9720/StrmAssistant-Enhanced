using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// End to end check of the SOCKS5 handler that ProxyApi builds.
    ///
    /// The handshake itself is covered against an in-memory stream in <see cref="Socks5Tests"/>;
    /// what is verified here is the part that cannot be faked: that the reflective
    /// SocketsHttpHandler wiring really produces a working tunnel. A real SOCKS5 proxy and a real
    /// HTTP origin are started on loopback, a request is sent through the handler
    /// <see cref="ProxyApi.CreateHttpClientHandler"/> returns, and the bytes that arrive at the
    /// origin are asserted.
    /// </summary>
    internal static class Socks5EndToEndTests
    {
        public static void Run(TestRunner runner)
        {
            try
            {
                TlsAndPlainTunnel(runner);
                CredentialsAreSent(runner);
                HttpProxyStillWorks(runner);
            }
            finally
            {
                // The proxy setting is global; leaving it set would affect later groups.
                ClearProxy();
            }
        }

        private static void TlsAndPlainTunnel(TestRunner runner)
        {
            runner.Section("E1. a real request travels through the real SOCKS5 handler");

            var origin = StartOrigin();
            var proxy = StartProxy(requireAuth: false, out var handshake);

            UseProxy("socks5://127.0.0.1:" + proxy.Port);

            try
            {
                using var handler = ProxyApi.CreateHttpClientHandler();
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };

                var body = client.GetStringAsync(origin.Url + "/hello").GetAwaiter().GetResult();

                runner.EqualString("E1 the origin body came back through the tunnel", "origin-ok", body);
                runner.Check("E1 the proxy saw a CONNECT for the origin host",
                    handshake.TargetHost == "127.0.0.1", "actual " + handshake.TargetHost);
                runner.EqualLong("E1 the proxy saw the origin port", origin.Port, handshake.TargetPort);
                runner.Check("E1 the proxy used the SOCKS5 version", handshake.Version == 5);
                runner.Check("E1 the proxy used the CONNECT command", handshake.Command == 0x01);
                runner.Check("E1 the tunnelled request reached the origin",
                    origin.LastRequestLine != null &&
                    origin.LastRequestLine.StartsWith("GET /hello", StringComparison.Ordinal),
                    "actual " + origin.LastRequestLine);
            }
            catch (Exception e)
            {
                runner.Check("E1 the request succeeded", false,
                    e.GetType().Name + ": " + e.Message + (e.InnerException != null
                        ? " / inner " + e.InnerException.GetType().Name + ": " + e.InnerException.Message
                        : string.Empty));
            }
            finally
            {
                proxy.Stop();
                origin.Stop();
                ClearProxy();
            }
        }

        private static void CredentialsAreSent(TestRunner runner)
        {
            runner.Section("E2. credentials reach the proxy");

            var origin = StartOrigin();
            var proxy = StartProxy(requireAuth: true, out var handshake);

            UseProxy("socks5://bob:s3cret@127.0.0.1:" + proxy.Port);

            try
            {
                using var handler = ProxyApi.CreateHttpClientHandler();
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };

                var body = client.GetStringAsync(origin.Url + "/auth").GetAwaiter().GetResult();

                runner.EqualString("E2 the origin body came back", "origin-ok", body);
                runner.EqualString("E2 the proxy received the username", "bob", handshake.Username);
                runner.EqualString("E2 the proxy received the secret", "s3cret", handshake.Secret);
            }
            catch (Exception e)
            {
                runner.Check("E2 the authenticated request succeeded", false,
                    e.GetType().Name + ": " + e.Message + (e.InnerException != null
                        ? " / inner " + e.InnerException.GetType().Name + ": " + e.InnerException.Message
                        : string.Empty));
            }
            finally
            {
                proxy.Stop();
                origin.Stop();
                ClearProxy();
            }
        }

        private static void HttpProxyStillWorks(TestRunner runner)
        {
            runner.Section("E3. an http proxy is still handled by the ordinary path");

            // The socks5 handler must only be built for a socks5 URL; with an http proxy the
            // existing HttpClientHandler path is used, which is asserted by the handler type.
            var origin = StartOrigin();
            var proxy = StartHttpProxy();

            UseProxy("http://127.0.0.1:" + proxy.Port);

            try
            {
                using var handler = ProxyApi.CreateHttpClientHandler();

                runner.Check("E3 an http proxy yields the ordinary HttpClientHandler",
                    handler is HttpClientHandler, "actual " + handler.GetType().Name);

                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
                var body = client.GetStringAsync(origin.Url + "/viaproxy").GetAwaiter().GetResult();

                runner.EqualString("E3 the request went through the http proxy", "origin-ok", body);
                runner.Check("E3 the proxy saw an absolute-form request line",
                    proxy.LastRequestLine != null &&
                    proxy.LastRequestLine.StartsWith("GET http://127.0.0.1:", StringComparison.Ordinal),
                    "actual " + proxy.LastRequestLine);
            }
            catch (Exception e)
            {
                runner.Check("E3 the http proxy request succeeded", false,
                    e.GetType().Name + ": " + e.Message);
            }
            finally
            {
                proxy.Stop();
                origin.Stop();
                ClearProxy();
            }
        }

        /// <summary>
        /// Points the plugin's network options at the given proxy, so that
        /// <see cref="ProxyApi.CreateHttpClientHandler"/> builds the handler for it.
        /// </summary>
        private static void UseProxy(string proxyUrl)
        {
            var options = StrmAssistant.Plugin.Instance.Options.NetworkOptions;

            options.EnableProxyServer = true;
            options.ProxyServer = proxyUrl;
            options.ProxyMode = StrmAssistant.Options.ProxyModeOption.Global;
        }

        /// <summary>Restores the default (no proxy) state so later groups are unaffected.</summary>
        private static void ClearProxy()
        {
            var options = StrmAssistant.Plugin.Instance.Options.NetworkOptions;

            options.EnableProxyServer = false;
            options.ProxyServer = string.Empty;
        }

        // ---------- servers ----------

        private sealed class OriginServer
        {
            public int Port { get; set; }
            public string Url { get; set; }
            public string LastRequestLine { get; set; }
            public TcpListener Listener { get; set; }
            public Task Loop { get; set; }

            public void Stop()
            {
                try { Listener?.Stop(); } catch { }
            }
        }

        private sealed class ProxyServer
        {
            public TcpListener Listener { get; set; }
            public Task Loop { get; set; }
            public string LastRequestLine { get; set; }
            public int Port { get; set; }

            public void Stop()
            {
                try { Listener?.Stop(); } catch { }
            }
        }

        private sealed class Handshake
        {
            public byte Version { get; set; }
            public byte Command { get; set; }
            public string TargetHost { get; set; }
            public int TargetPort { get; set; }
            public string Username { get; set; }
            public string Secret { get; set; }
        }

        private static OriginServer StartOrigin()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();

            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var origin = new OriginServer
            {
                Listener = listener,
                Port = port,
                Url = "http://127.0.0.1:" + port
            };

            origin.Loop = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;

                    try
                    {
                        client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        return;
                    }

                    var accepted = client;

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (accepted)
                            using (var stream = accepted.GetStream())
                            {
                                origin.LastRequestLine = await ReadRequestLineAsync(stream)
                                    .ConfigureAwait(false);

                                // Drain the rest of the headers so the client is not left waiting.
                                await DrainHeadersAsync(stream).ConfigureAwait(false);

                                var response = Encoding.ASCII.GetBytes(
                                    "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 9\r\n" +
                                    "Connection: close\r\n\r\norigin-ok");

                                await stream.WriteAsync(response, 0, response.Length)
                                    .ConfigureAwait(false);
                                await stream.FlushAsync().ConfigureAwait(false);
                            }
                        }
                        catch (Exception)
                        {
                            // expected: the listener is torn down at the end of the test.
                        }
                    });
                }
            });

            return origin;
        }

        private static ProxyServer StartProxy(bool requireAuth, out Handshake handshake)
        {
            var recorded = new Handshake();
            handshake = recorded;

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();

            var server = new ProxyServer
            {
                Listener = listener,
                Port = ((IPEndPoint)listener.LocalEndpoint).Port
            };

            server.Loop = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;

                    try
                    {
                        client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        return;
                    }

                    var accepted = client;

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (accepted)
                            using (var stream = accepted.GetStream())
                            {
                                // --- greeting ---
                                var head = await ReadExactlyAsync(stream, 2).ConfigureAwait(false);
                                recorded.Version = head[0];
                                var methods = await ReadExactlyAsync(stream, head[1]).ConfigureAwait(false);

                                var offersUserPass = Array.IndexOf(methods, (byte)0x02) >= 0;
                                var offersNoAuth = Array.IndexOf(methods, (byte)0x00) >= 0;

                                byte chosen;

                                if (requireAuth)
                                {
                                    if (!offersUserPass)
                                    {
                                        await stream.WriteAsync(new byte[] { 0x05, 0xFF }, 0, 2)
                                            .ConfigureAwait(false);
                                        return;
                                    }

                                    chosen = 0x02;
                                }
                                else
                                {
                                    chosen = offersNoAuth ? (byte)0x00 : (byte)0x02;
                                }

                                await stream.WriteAsync(new byte[] { 0x05, chosen }, 0, 2)
                                    .ConfigureAwait(false);

                                if (chosen == 0x02)
                                {
                                    var authHead = await ReadExactlyAsync(stream, 2).ConfigureAwait(false);
                                    var user = await ReadExactlyAsync(stream, authHead[1]).ConfigureAwait(false);
                                    recorded.Username = Encoding.UTF8.GetString(user);

                                    var plen = await ReadExactlyAsync(stream, 1).ConfigureAwait(false);
                                    var pass = await ReadExactlyAsync(stream, plen[0]).ConfigureAwait(false);
                                    recorded.Secret = Encoding.UTF8.GetString(pass);

                                    await stream.WriteAsync(new byte[] { 0x01, 0x00 }, 0, 2)
                                        .ConfigureAwait(false);
                                }

                                // --- CONNECT ---
                                var request = await ReadExactlyAsync(stream, 4).ConfigureAwait(false);
                                recorded.Command = request[1];

                                var addressType = request[3];
                                string host;

                                if (addressType == 0x01)
                                {
                                    var bytes = await ReadExactlyAsync(stream, 4).ConfigureAwait(false);
                                    host = new IPAddress(bytes).ToString();
                                }
                                else if (addressType == 0x03)
                                {
                                    var len = await ReadExactlyAsync(stream, 1).ConfigureAwait(false);
                                    var bytes = await ReadExactlyAsync(stream, len[0]).ConfigureAwait(false);
                                    host = Encoding.UTF8.GetString(bytes);
                                }
                                else if (addressType == 0x04)
                                {
                                    var bytes = await ReadExactlyAsync(stream, 16).ConfigureAwait(false);
                                    host = new IPAddress(bytes).ToString();
                                }
                                else
                                {
                                    return;
                                }

                                var portBytes = await ReadExactlyAsync(stream, 2).ConfigureAwait(false);
                                var port = (portBytes[0] << 8) | portBytes[1];

                                recorded.TargetHost = host;
                                recorded.TargetPort = port;

                                // --- connect to the origin and pipe ---
                                var upstream = new TcpClient();
                                await upstream.ConnectAsync(host, port).ConfigureAwait(false);

                                await stream.WriteAsync(
                                    new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, 0, 10)
                                    .ConfigureAwait(false);
                                await stream.FlushAsync().ConfigureAwait(false);

                                using (upstream)
                                using (var upstreamStream = upstream.GetStream())
                                {
                                    var toOrigin = stream.CopyToAsync(upstreamStream);
                                    var toClient = upstreamStream.CopyToAsync(stream);

                                    await Task.WhenAny(toOrigin, toClient).ConfigureAwait(false);
                                }
                            }
                        }
                        catch (Exception)
                        {
                            // expected: a torn down listener or a client that hung up.
                        }
                    });
                }
            });

            return server;
        }

        private static ProxyServer StartHttpProxy()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();

            var server = new ProxyServer
            {
                Listener = listener,
                Port = ((IPEndPoint)listener.LocalEndpoint).Port
            };

            server.Loop = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;

                    try
                    {
                        client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        return;
                    }

                    var accepted = client;

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (accepted)
                            using (var stream = accepted.GetStream())
                            {
                                var head = await ReadHeadersAsync(stream).ConfigureAwait(false);
                                var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                                server.LastRequestLine = lines.Length > 0 ? lines[0] : null;

                                // An absolute-form request line carries the full target URL.
                                var parts = server.LastRequestLine?.Split(' ');

                                if (parts == null || parts.Length < 2) return;

                                var target = new Uri(parts[1]);

                                var upstream = new TcpClient();
                                await upstream.ConnectAsync(target.Host, target.Port)
                                    .ConfigureAwait(false);

                                using (upstream)
                                using (var upstreamStream = upstream.GetStream())
                                {
                                    // Re-issue the request in origin form.
                                    var rewritten = new StringBuilder();
                                    rewritten.Append(parts[0]).Append(' ')
                                        .Append(target.PathAndQuery).Append(' ').Append(parts[2])
                                        .Append("\r\n");

                                    foreach (var line in lines.Skip(1))
                                    {
                                        if (line.Length == 0) continue;

                                        if (line.StartsWith("Proxy-Connection:",
                                                StringComparison.OrdinalIgnoreCase))
                                        {
                                            rewritten.Append("Connection: close\r\n");
                                            continue;
                                        }

                                        rewritten.Append(line).Append("\r\n");
                                    }

                                    rewritten.Append("\r\n");

                                    var bytes = Encoding.ASCII.GetBytes(rewritten.ToString());
                                    await upstreamStream.WriteAsync(bytes, 0, bytes.Length)
                                        .ConfigureAwait(false);
                                    await upstreamStream.FlushAsync().ConfigureAwait(false);

                                    await upstreamStream.CopyToAsync(stream).ConfigureAwait(false);
                                }
                            }
                        }
                        catch (Exception)
                        {
                            // expected: a torn down listener or a client that hung up.
                        }
                    });
                }
            });

            return server;
        }

        // ---------- io helpers ----------

        private static async Task<byte[]> ReadExactlyAsync(Stream stream, int count)
        {
            var buffer = new byte[count];
            var read = 0;

            while (read < count)
            {
                var n = await stream.ReadAsync(buffer, read, count - read).ConfigureAwait(false);

                if (n <= 0) throw new IOException("closed after " + read + " of " + count);

                read += n;
            }

            return buffer;
        }

        private static async Task<string> ReadRequestLineAsync(Stream stream)
        {
            var builder = new StringBuilder();
            var one = new byte[1];

            while (!builder.ToString().EndsWith("\r\n", StringComparison.Ordinal))
            {
                var n = await stream.ReadAsync(one, 0, 1).ConfigureAwait(false);

                if (n <= 0) break;

                builder.Append((char)one[0]);

                if (builder.Length > 8192) break;
            }

            return builder.ToString().TrimEnd('\r', '\n');
        }

        private static async Task DrainHeadersAsync(Stream stream)
        {
            var one = new byte[1];
            var builder = new StringBuilder();

            while (!builder.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                var n = await stream.ReadAsync(one, 0, 1).ConfigureAwait(false);

                if (n <= 0) return;

                builder.Append((char)one[0]);

                if (builder.Length > 16384) return;
            }
        }

        private static async Task<string> ReadHeadersAsync(Stream stream)
        {
            var builder = new StringBuilder();
            var one = new byte[1];

            while (!builder.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                var n = await stream.ReadAsync(one, 0, 1).ConfigureAwait(false);

                if (n <= 0) break;

                builder.Append((char)one[0]);

                if (builder.Length > 16384) break;
            }

            return builder.ToString();
        }
    }
}
