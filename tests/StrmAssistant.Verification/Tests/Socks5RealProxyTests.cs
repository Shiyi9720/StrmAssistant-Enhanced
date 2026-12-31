using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// End to end check of the SOCKS5 proxy against a real proxy server and the real TheOtherDB
    /// endpoint, driven through the production <see cref="Socks5Client"/> and
    /// <see cref="TodbParser"/>.
    ///
    /// What this covers that <see cref="Socks5Tests"/> and <see cref="Socks5EndToEndTests"/>
    /// cannot: the tunnel carries a real HTTPS request to a real third party service and the
    /// answer is parsed with the production parser, so "the tunnel opens" is not mistaken for
    /// "the request works". The proxy records the address type and target it was given, which is
    /// what makes the socks5 / socks5h difference observable from the proxy side instead of
    /// asserted from the client side.
    ///
    /// The group needs network access and a runtime that can negotiate TLS 1.3, which the
    /// endpoint requires. When either is missing the checks are skipped rather than failed, so the
    /// suite stays usable offline.
    /// </summary>
    internal static class Socks5RealProxyTests
    {
        private const string TodbUrl = "https://playback.theotherdb.org/api/metadata";

        // 大主宰 S1E1, a title known to carry an intro marker on the live endpoint.
        private const string KnownTmdbId = "226045";

        public static void Run(TestRunner runner)
        {
            if (!EndpointIsReachable())
            {
                runner.Skip("R0 the real TheOtherDB endpoint is reachable over TLS 1.3",
                    "no reachable network path to " + TodbUrl +
                    " (the endpoint requires TLS 1.3)");
                return;
            }

            RealRequestThroughNoAuthProxy(runner);
            RealRequestThroughAuthenticatedProxy(runner);
            MissingCredentialsAreRejected(runner);
            SchemeDifferenceIsObservableAtTheProxy(runner);
        }

        // ---------- cases ----------

        /// <summary>
        /// A real request through a no-auth proxy must come back as HTTP 200 and parse into a
        /// usable segment, so the whole chain (tunnel, TLS, response parsing) is exercised
        /// against the live service.
        /// </summary>
        private static void RealRequestThroughNoAuthProxy(TestRunner runner)
        {
            runner.Section("R1. a real TheOtherDB request travels through a no-auth socks5 proxy");

            var proxy = StartProxy(requireAuth: false, "user", "secret");

            try
            {
                var outcome = SendTodbRequest(proxy.Port, "socks5h", "", "");

                runner.Check("R1 the request succeeded", outcome.Succeeded, outcome.Error);

                if (!outcome.Succeeded) return;

                runner.EqualLong("R1 the status is 200", 200, outcome.Status);
                runner.Check("R1 the proxy was actually used", proxy.Records.Count > 0);
                runner.EqualLong("R1 the proxy chose no-auth", 0x00, proxy.Records[0].ChosenMethod);
                runner.EqualString("R1 the proxy was asked for the origin host", "playback.theotherdb.org",
                    proxy.Records[0].TargetHost);
                runner.EqualLong("R1 the proxy was asked for the origin port", 443,
                    proxy.Records[0].TargetPort);

                runner.Check("R1 the body parses into a usable segment",
                    outcome.Parsed != null && outcome.Parsed.HasAnySegment());
                runner.Check("R1 the intro end is in milliseconds",
                    outcome.Parsed != null && outcome.Parsed.IntroEndMs >= 1000,
                    "actual " + (outcome.Parsed?.IntroEndMs ?? -1));
            }
            finally
            {
                proxy.Stop();
            }
        }

        /// <summary>
        /// The same request through a proxy that requires RFC 1929 authentication: the credentials
        /// must reach the proxy and the request must still succeed.
        /// </summary>
        private static void RealRequestThroughAuthenticatedProxy(TestRunner runner)
        {
            runner.Section("R2. a real request through a proxy that requires authentication");

            var proxy = StartProxy(requireAuth: true, "alice", "s3cr3t");

            try
            {
                var outcome = SendTodbRequest(proxy.Port, "socks5h", "alice", "s3cr3t");

                runner.Check("R2 the authenticated request succeeded", outcome.Succeeded, outcome.Error);

                if (!outcome.Succeeded) return;

                runner.EqualLong("R2 the status is 200", 200, outcome.Status);
                runner.Check("R2 the proxy performed authentication",
                    proxy.Records.Count > 0 && proxy.Records[0].ChosenMethod == 0x02);
                runner.EqualString("R2 the proxy received the user name", "alice",
                    proxy.Records[0].Username);
                runner.EqualString("R2 the proxy received the secret", "s3cr3t",
                    proxy.Records[0].Secret);
                runner.Check("R2 the credentials were accepted", !proxy.Records[0].AuthFailed);
                runner.Check("R2 the body parses into a usable segment",
                    outcome.Parsed != null && outcome.Parsed.HasAnySegment());
            }
            finally
            {
                proxy.Stop();
            }
        }

        /// <summary>
        /// A proxy that requires authentication while the URL carries no credentials must fail
        /// with a clear message rather than hanging or silently succeeding.
        /// </summary>
        private static void MissingCredentialsAreRejected(TestRunner runner)
        {
            runner.Section("R3. a proxy that requires authentication rejects a URL without credentials");

            var proxy = StartProxy(requireAuth: true, "alice", "s3cr3t");

            try
            {
                var started = DateTime.UtcNow;
                var outcome = SendTodbRequest(proxy.Port, "socks5h", "", "");
                var elapsed = DateTime.UtcNow - started;

                runner.Check("R3 the request failed", !outcome.Succeeded);
                runner.Check("R3 the failure names the missing credentials",
                    outcome.Error != null && outcome.Error.Contains("凭据"), outcome.Error);
                runner.Check("R3 it failed fast instead of hanging", elapsed < TimeSpan.FromSeconds(30),
                    "took " + elapsed.TotalSeconds.ToString("F1") + "s");
                runner.Check("R3 the proxy rejected the offered methods",
                    proxy.Records.Count > 0 && proxy.Records[0].RejectedMethods);
            }
            finally
            {
                proxy.Stop();
            }
        }

        /// <summary>
        /// The difference between the two spellings must be visible at the proxy: socks5h hands it
        /// a domain name, socks5 hands it an address. The proxy records the address type it was
        /// given, so this is observed rather than assumed.
        /// </summary>
        private static void SchemeDifferenceIsObservableAtTheProxy(TestRunner runner)
        {
            runner.Section("R4. socks5 and socks5h differ in what the proxy receives");

            // socks5h: the proxy must receive the host name.
            var remoteProxy = StartProxy(requireAuth: false, "user", "secret");

            try
            {
                var outcome = SendTodbRequest(remoteProxy.Port, "socks5h", "", "");

                runner.Check("R4 the socks5h request succeeded", outcome.Succeeded, outcome.Error);
                runner.Check("R4 the socks5h proxy received a connection", remoteProxy.Records.Count > 0);

                if (remoteProxy.Records.Count > 0)
                {
                    var record = remoteProxy.Records[0];

                    runner.EqualLong("R4 socks5h sends a domain address type", 0x03, record.AddressType);
                    runner.EqualString("R4 socks5h sends the host name", "playback.theotherdb.org",
                        record.TargetHost);
                }
            }
            finally
            {
                remoteProxy.Stop();
            }

            // socks5: the proxy must receive an address, never a name.
            var localProxy = StartProxy(requireAuth: false, "user", "secret");

            try
            {
                var outcome = SendTodbRequest(localProxy.Port, "socks5", "", "");

                runner.Check("R4 the socks5 request succeeded", outcome.Succeeded, outcome.Error);
                runner.Check("R4 the socks5 proxy received a connection", localProxy.Records.Count > 0);

                if (localProxy.Records.Count > 0)
                {
                    var record = localProxy.Records[0];

                    runner.Check("R4 socks5 never sends a domain address type",
                        record.AddressType != 0x03, "type 0x" + record.AddressType.ToString("x2"));
                    runner.Check("R4 socks5 sends a literal address",
                        record.AddressType == 0x01 || record.AddressType == 0x04,
                        "type 0x" + record.AddressType.ToString("x2"));
                    runner.Check("R4 the address the proxy received is a real IP",
                        IPAddress.TryParse(record.TargetHost, out _), record.TargetHost);
                }
            }
            finally
            {
                localProxy.Stop();
            }
        }

        // ---------- request ----------

        private sealed class Outcome
        {
            public bool Succeeded { get; set; }
            public int Status { get; set; }
            public TodbParsedResult Parsed { get; set; }
            public string Error { get; set; }
        }

        /// <summary>
        /// Sends the documented TheOtherDB lookup through a real SOCKS5 tunnel opened by the
        /// production client, and parses the answer with the production parser.
        /// </summary>
        private static Outcome SendTodbRequest(int proxyPort, string scheme, string user, string secret)
        {
            var url = string.IsNullOrEmpty(user)
                ? scheme + "://127.0.0.1:" + proxyPort
                : scheme + "://" + user + ":" + secret + "@127.0.0.1:" + proxyPort;

            if (!ProxyUrlParser.TryParse(url, out var endpoint))
            {
                return new Outcome { Error = "the proxy URL did not parse" };
            }

            try
            {
                using var handler = new SocketsHttpHandler
                {
                    // The tunnel is opened by Socks5Client itself, so the handler must not apply a
                    // proxy of its own and must hand over the real target endpoint.
                    UseProxy = false,
                    ConnectCallback = async (context, token) =>
                        await Socks5Client.ConnectAsync(endpoint, context.DnsEndPoint.Host,
                            context.DnsEndPoint.Port, OpenProxyConnectionAsync, token).ConfigureAwait(false)
                };

                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };

                using var content = new StringContent(
                    TodbEndpoints.BuildMetadataRequestBody(KnownTmdbId, false, 1, 1),
                    Encoding.UTF8, "application/json");

                using var response = client.PostAsync(TodbUrl, content).GetAwaiter().GetResult();
                var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                var parsed = Parse(body);

                return new Outcome
                {
                    Succeeded = (int)response.StatusCode == 200,
                    Status = (int)response.StatusCode,
                    Parsed = parsed,
                    Error = (int)response.StatusCode == 200 ? null : "status " + (int)response.StatusCode
                };
            }
            catch (Exception e)
            {
                return new Outcome { Error = Innermost(e) };
            }
        }

        private static TodbParsedResult Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;

            try
            {
                var response = JsonSerializer.Deserialize<TodbMetadataResponse>(json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                return TodbParser.Parse(response, null);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static Task<Stream> OpenProxyConnectionAsync(ProxyEndpoint proxy,
            CancellationToken cancellationToken)
        {
            var client = new TcpClient();
            client.Connect(proxy.Host, proxy.Port);

            return Task.FromResult<Stream>(client.GetStream());
        }

        private static string Innermost(Exception e)
        {
            var current = e;

            while (current.InnerException != null) current = current.InnerException;

            return current.Message;
        }

        /// <summary>
        /// Probes the endpoint directly, so an offline run or a runtime that cannot negotiate the
        /// TLS version the endpoint requires skips this group instead of reporting failures that
        /// have nothing to do with the proxy.
        /// </summary>
        private static bool EndpointIsReachable()
        {
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                using var content = new StringContent(
                    TodbEndpoints.BuildMetadataRequestBody(KnownTmdbId, false, 1, 1),
                    Encoding.UTF8, "application/json");

                using var response = client.PostAsync(TodbUrl, content).GetAwaiter().GetResult();

                return response.IsSuccessStatusCode;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ---------- proxy server ----------

        private sealed class ProxyRecord
        {
            public byte ChosenMethod { get; set; }
            public byte AddressType { get; set; }
            public string TargetHost { get; set; }
            public int TargetPort { get; set; }
            public string Username { get; set; }
            public string Secret { get; set; }
            public bool AuthFailed { get; set; }
            public bool RejectedMethods { get; set; }
        }

        private sealed class ProxyServer
        {
            public TcpListener Listener { get; set; }
            public int Port { get; set; }
            public List<ProxyRecord> Records { get; } = new List<ProxyRecord>();

            public void Stop()
            {
                try { Listener?.Stop(); } catch { }
            }
        }

        /// <summary>
        /// A real SOCKS5 server on loopback that speaks RFC 1928 and RFC 1929 and relays to the
        /// requested origin. It records the address type and target it was given, which is what
        /// makes the socks5 / socks5h difference observable.
        /// </summary>
        private static ProxyServer StartProxy(bool requireAuth, string expectedUser, string expectedSecret)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();

            var server = new ProxyServer
            {
                Listener = listener,
                Port = ((IPEndPoint)listener.LocalEndpoint).Port
            };

            _ = Task.Run(async () =>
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
                        var record = new ProxyRecord();

                        try
                        {
                            using (accepted)
                            using (var stream = accepted.GetStream())
                            {
                                // --- greeting ---
                                var head = await ReadExactlyAsync(stream, 2).ConfigureAwait(false);

                                if (head[0] != 0x05) return;

                                var methods = await ReadExactlyAsync(stream, head[1]).ConfigureAwait(false);
                                var offersNoAuth = Array.IndexOf(methods, (byte)0x00) >= 0;
                                var offersUserPass = Array.IndexOf(methods, (byte)0x02) >= 0;

                                byte chosen;

                                if (requireAuth)
                                {
                                    if (!offersUserPass)
                                    {
                                        record.RejectedMethods = true;

                                        lock (server) server.Records.Add(record);

                                        await stream.WriteAsync(new byte[] { 0x05, 0xFF }, 0, 2)
                                            .ConfigureAwait(false);
                                        await stream.FlushAsync().ConfigureAwait(false);
                                        return;
                                    }

                                    chosen = 0x02;
                                }
                                else
                                {
                                    chosen = offersNoAuth ? (byte)0x00 : (byte)0x02;
                                }

                                record.ChosenMethod = chosen;

                                await stream.WriteAsync(new byte[] { 0x05, chosen }, 0, 2)
                                    .ConfigureAwait(false);
                                await stream.FlushAsync().ConfigureAwait(false);

                                if (chosen == 0x02)
                                {
                                    var authHead = await ReadExactlyAsync(stream, 2).ConfigureAwait(false);
                                    var user = await ReadExactlyAsync(stream, authHead[1]).ConfigureAwait(false);
                                    record.Username = Encoding.UTF8.GetString(user);

                                    var plen = await ReadExactlyAsync(stream, 1).ConfigureAwait(false);
                                    var pass = await ReadExactlyAsync(stream, plen[0]).ConfigureAwait(false);
                                    record.Secret = Encoding.UTF8.GetString(pass);

                                    // A wrong credential is refused, as RFC 1929 requires.
                                    var ok = record.Username == expectedUser &&
                                             record.Secret == expectedSecret;

                                    await stream
                                        .WriteAsync(new byte[] { 0x01, ok ? (byte)0x00 : (byte)0x01 }, 0, 2)
                                        .ConfigureAwait(false);
                                    await stream.FlushAsync().ConfigureAwait(false);

                                    if (!ok)
                                    {
                                        record.AuthFailed = true;

                                        lock (server) server.Records.Add(record);

                                        return;
                                    }
                                }

                                // --- CONNECT ---
                                var request = await ReadExactlyAsync(stream, 4).ConfigureAwait(false);
                                record.AddressType = request[3];

                                string host;

                                if (record.AddressType == 0x01)
                                {
                                    var bytes = await ReadExactlyAsync(stream, 4).ConfigureAwait(false);
                                    host = new IPAddress(bytes).ToString();
                                }
                                else if (record.AddressType == 0x03)
                                {
                                    var len = await ReadExactlyAsync(stream, 1).ConfigureAwait(false);
                                    var bytes = await ReadExactlyAsync(stream, len[0]).ConfigureAwait(false);
                                    host = Encoding.UTF8.GetString(bytes);
                                }
                                else if (record.AddressType == 0x04)
                                {
                                    var bytes = await ReadExactlyAsync(stream, 16).ConfigureAwait(false);
                                    host = new IPAddress(bytes).ToString();
                                }
                                else
                                {
                                    return;
                                }

                                var portBytes = await ReadExactlyAsync(stream, 2).ConfigureAwait(false);
                                record.TargetPort = (portBytes[0] << 8) | portBytes[1];
                                record.TargetHost = host;

                                lock (server) server.Records.Add(record);

                                // --- relay ---
                                var upstream = new TcpClient();
                                await upstream.ConnectAsync(host, record.TargetPort).ConfigureAwait(false);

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
    }
}
