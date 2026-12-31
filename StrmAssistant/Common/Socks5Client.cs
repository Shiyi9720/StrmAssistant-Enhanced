using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.Common
{
    /// <summary>
    /// The parts of a proxy URL the plugin needs. Unlike <see cref="Uri"/> this keeps the
    /// credentials as separate, already unescaped values and reports which scheme family the
    /// proxy speaks.
    /// </summary>
    public readonly struct ProxyEndpoint
    {
        public ProxyEndpoint(string scheme, string host, int port, string username, string secret)
        {
            Scheme = scheme;
            Host = host;
            Port = port;
            Username = username ?? string.Empty;
            Secret = secret ?? string.Empty;
        }

        public string Scheme { get; }

        public string Host { get; }

        public int Port { get; }

        public string Username { get; }

        /// <summary>The proxy password, already percent-decoded. Never null.</summary>
        public string Secret { get; }

        /// <summary>
        /// True for a SOCKS5 proxy, which needs its own tunnel instead of an HTTP proxy. Both
        /// spellings count as SOCKS5, but they differ in who resolves the target host name:
        /// <c>socks5h</c> hands the name to the proxy, <c>socks5</c> resolves it locally and sends
        /// the resulting address. <see cref="ResolvesRemotely"/> carries that difference.
        /// </summary>
        public bool IsSocks5 =>
            string.Equals(Scheme, ProxyUrlParser.Socks5Scheme, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Scheme, ProxyUrlParser.Socks5HostScheme, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// True when the proxy must resolve the target host name (the <c>socks5h</c> spelling).
        /// False for <c>socks5</c>, where the name is resolved on this machine and the address is
        /// sent to the proxy instead.
        /// </summary>
        public bool ResolvesRemotely =>
            string.Equals(Scheme, ProxyUrlParser.Socks5HostScheme, StringComparison.OrdinalIgnoreCase);

        public bool HasCredentials => Username.Length > 0;
    }

    /// <summary>
    /// Parses proxy URLs. Pure logic with no Emby or plugin dependencies, so the verification
    /// project can link and test it.
    ///
    /// <see cref="Uri"/> is not used for SOCKS5 URLs because it rejects them in several common
    /// shapes: a secret containing a raw '@' makes it throw, and a secret containing a ':'
    /// is ambiguous. The text after the last '@' is therefore taken as the authority here, and
    /// the first ':' in the user info separates the user name from the secret, so a secret
    /// may contain both ':' and '@' when the URL is percent-encoded.
    ///
    /// The user info rules follow RFC 3986 for http/https (a bare user name without a secret is
    /// not a credential) and RFC 1929 for socks5/socks5h, where a user name without a secret is
    /// a legitimate, if unusual, authentication.
    /// </summary>
    public static class ProxyUrlParser
    {
        public const string Socks5Scheme = "socks5";
        public const string Socks5HostScheme = "socks5h";

        /// <summary>The port assumed when a SOCKS5 URL does not name one.</summary>
        public const int DefaultSocks5Port = 1080;

        /// <summary>
        /// Parses a proxy URL, or returns false when it cannot be used. Supported schemes are
        /// http, https, socks5 and socks5h. The two SOCKS5 spellings are kept apart: socks5h asks
        /// the proxy to resolve the target host name, socks5 resolves it locally and sends the
        /// address.
        /// </summary>
        public static bool TryParse(string proxyUrl, out ProxyEndpoint endpoint)
        {
            endpoint = default;

            if (string.IsNullOrWhiteSpace(proxyUrl)) return false;

            var text = proxyUrl.Trim();
            var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);

            if (schemeEnd <= 0) return false;

            var scheme = text.Substring(0, schemeEnd).ToLowerInvariant();
            var isSocks5 = scheme == Socks5Scheme || scheme == Socks5HostScheme;
            var isHttp = scheme == Uri.UriSchemeHttp || scheme == Uri.UriSchemeHttps;

            if (!isSocks5 && !isHttp) return false;

            var remainder = text.Substring(schemeEnd + 3);

            // The authority ends at the first '/', '?' or '#'. Anything after it belongs to the
            // path, which no proxy URL needs.
            var authorityEnd = remainder.IndexOfAny(new[] { '/', '?', '#' });

            if (authorityEnd >= 0) remainder = remainder.Substring(0, authorityEnd);

            if (remainder.Length == 0) return false;

            string userInfo = null;

            // The user info ends at the LAST '@', so a percent-encoded '@' inside the secret
            // does not split it and a raw one only does when it is followed by a valid authority.
            var atIndex = remainder.LastIndexOf('@');

            if (atIndex >= 0)
            {
                userInfo = remainder.Substring(0, atIndex);
                remainder = remainder.Substring(atIndex + 1);
            }

            if (!TryParseAuthority(remainder, scheme, out var host, out var port)) return false;

            var username = string.Empty;
            var secret = string.Empty;

            if (!string.IsNullOrEmpty(userInfo))
            {
                var separator = userInfo.IndexOf(':');

                // Only the first ':' separates the two, so a secret may contain further ones.
                if (separator < 0)
                {
                    // An http/https proxy authenticates with a user:secret pair, so a user info
                    // without a separator is not usable there and is rejected exactly as before.
                    // RFC 1929 allows a user name on its own, so socks5/socks5h accept it.
                    if (!isSocks5) return false;

                    username = Unescape(userInfo);
                }
                else
                {
                    username = Unescape(userInfo.Substring(0, separator));
                    secret = Unescape(userInfo.Substring(separator + 1));
                }
            }

            endpoint = new ProxyEndpoint(scheme, host, port, username, secret);

            return true;
        }

        private static bool TryParseAuthority(string authority, string scheme, out string host, out int port)
        {
            host = null;
            port = 0;

            if (authority.Length == 0) return false;

            // The default port follows the scheme. It must not be derived from the authority text,
            // which is just the host name once the scheme has been split off.
            var defaultPort = DefaultPortOf(scheme);

            string portText = null;

            if (authority[0] == '[')
            {
                // A bracketed IPv6 literal; the port follows the closing bracket.
                var close = authority.IndexOf(']');

                if (close < 0) return false;

                host = authority.Substring(1, close - 1);

                var rest = authority.Substring(close + 1);

                if (rest.Length > 0)
                {
                    if (rest[0] != ':') return false;
                    portText = rest.Substring(1);
                }
            }
            else
            {
                var colon = authority.LastIndexOf(':');

                if (colon >= 0)
                {
                    host = authority.Substring(0, colon);
                    portText = authority.Substring(colon + 1);
                }
                else
                {
                    host = authority;
                }
            }

            if (string.IsNullOrEmpty(host)) return false;

            if (portText is null)
            {
                port = defaultPort;
                return true;
            }

            if (portText.Length == 0) return false;

            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port)) return false;

            return port > 0 && port <= 65535;
        }

        /// <summary>The port assumed when the URL does not name one.</summary>
        private static int DefaultPortOf(string scheme)
        {
            if (scheme == Socks5Scheme || scheme == Socks5HostScheme) return DefaultSocks5Port;

            return scheme == Uri.UriSchemeHttps ? 443 : 80;
        }

        /// <summary>
        /// Percent-decodes a user info component. An invalid escape sequence is left as it is
        /// rather than failing the whole URL, so a secret containing a stray '%' still works.
        /// </summary>
        private static string Unescape(string value)
        {
            if (value.IndexOf('%') < 0) return value;

            try
            {
                return Uri.UnescapeDataString(value);
            }
            catch (Exception)
            {
                // expected: a malformed escape is kept verbatim.
                return value;
            }
        }
    }

    /// <summary>
    /// A SOCKS5 client (RFC 1928) with the username/secret authentication of RFC 1929.
    ///
    /// netstandard2.1 has no <c>SocketsHttpHandler</c>, so the proxy cannot be configured through
    /// <see cref="System.Net.Http.HttpClientHandler"/>. This type therefore speaks the protocol
    /// itself over a <see cref="Stream"/>, which keeps it testable against an in-memory stream and
    /// free of any third party dependency.
    ///
    /// Which side resolves the target host name follows the URL scheme, as the two spellings
    /// promise: <c>socks5h</c> sends the name to the proxy (ATYP 0x03), <c>socks5</c> resolves it
    /// here and sends the resulting address (ATYP 0x01 / 0x04). A <c>socks5</c> name that cannot
    /// be resolved locally is an error rather than a silent fallback to remote resolution.
    ///
    /// Every step of the handshake is bounded by <see cref="HandshakeTimeout"/> in addition to the
    /// caller's token, so a proxy that accepts the connection and then stalls cannot hang a
    /// request forever.
    /// </summary>
    public static class Socks5Client
    {
        private const byte Version = 0x05;

        private const byte MethodNoAuth = 0x00;
        private const byte MethodUserPass = 0x02;
        private const byte MethodNoAcceptable = 0xFF;

        private const byte CommandConnect = 0x01;

        private const byte AddressTypeIPv4 = 0x01;
        private const byte AddressTypeDomain = 0x03;
        private const byte AddressTypeIPv6 = 0x04;

        private const byte AuthVersion = 0x01;

        /// <summary>RFC 1929 limits both the user name and the secret to 255 bytes.</summary>
        private const int MaxCredentialLength = 255;

        /// <summary>RFC 1928 limits a domain name to 255 bytes.</summary>
        private const int MaxDomainLength = 255;

        /// <summary>
        /// Upper bound for the whole handshake (negotiation, authentication and the CONNECT
        /// reply). A proxy that stops answering mid-handshake is reported as a timeout instead of
        /// blocking the calling request for as long as the HTTP stack waits.
        /// </summary>
        public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Opens a tunnel to <paramref name="targetHost"/>:<paramref name="targetPort"/> through
        /// the SOCKS5 proxy and returns the connected stream. The stream is returned as a
        /// <see cref="Stream"/> rather than a socket so that a caller can hand it to an HTTP stack
        /// and so that a test can drive it with an in-memory stream.
        ///
        /// <paramref name="connect"/> is given the proxy endpoint and must return a connected
        /// stream to the proxy itself.
        /// </summary>
        public static async Task<Stream> ConnectAsync(ProxyEndpoint proxy, string targetHost,
            int targetPort, Func<ProxyEndpoint, CancellationToken, Task<Stream>> connect,
            CancellationToken cancellationToken)
        {
            if (connect is null) throw new ArgumentNullException(nameof(connect));
            if (string.IsNullOrEmpty(targetHost)) throw new ArgumentException("Socks5 - 目标主机不能为空",
                nameof(targetHost));
            if (targetPort <= 0 || targetPort > 65535)
            {
                throw new ArgumentOutOfRangeException(nameof(targetPort), "Socks5 - 目标端口必须在 1..65535 之间");
            }

            // The address is encoded before the connection is opened, so a name that cannot be
            // resolved (socks5) or does not fit the protocol fails without touching the proxy.
            var address = EncodeAddress(targetHost, proxy.ResolvesRemotely);

            var stream = await connect(proxy, cancellationToken).ConfigureAwait(false);

            if (stream is null) throw new IOException("Socks5 - 连接代理后没有拿到可用的流");

            // A linked source bounds the handshake without touching the caller's own token: when
            // this one fires the caller is not cancelled, so the timeout is reported as such.
            using var handshakeSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeSource.CancelAfter(HandshakeTimeout);

            try
            {
                await NegotiateAsync(stream, proxy, handshakeSource.Token).ConfigureAwait(false);
                await RequestConnectAsync(stream, address, targetPort, handshakeSource.Token)
                    .ConfigureAwait(false);

                return stream;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                stream.Dispose();
                throw new TimeoutException("Socks5 - 握手超时，代理在 " +
                                           (int)HandshakeTimeout.TotalSeconds + " 秒内没有完成协商");
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Performs the method negotiation and, when the proxy asks for it, the RFC 1929
        /// username/secret exchange.
        ///
        /// The offered methods follow what the endpoint can actually do. Without credentials only
        /// "no authentication" is offered, so a proxy that requires user/secret answers 0xFF and
        /// the failure says the credentials are missing rather than silently succeeding. With
        /// credentials user/secret is offered first and no-auth second, which keeps working with a
        /// proxy that accepts either.
        /// </summary>
        private static async Task NegotiateAsync(Stream stream, ProxyEndpoint proxy,
            CancellationToken cancellationToken)
        {
            var methods = proxy.HasCredentials
                ? new[] { MethodUserPass, MethodNoAuth }
                : new[] { MethodNoAuth };

            var greeting = new byte[2 + methods.Length];
            greeting[0] = Version;
            greeting[1] = (byte)methods.Length;
            Buffer.BlockCopy(methods, 0, greeting, 2, methods.Length);

            await WriteAsync(stream, greeting, cancellationToken).ConfigureAwait(false);

            var response = await ReadExactlyAsync(stream, 2, cancellationToken).ConfigureAwait(false);

            if (response[0] != Version)
            {
                throw new IOException("Socks5 - 代理返回的版本是 " + response[0] + "，不是 5");
            }

            var chosen = response[1];

            if (chosen == MethodNoAcceptable)
            {
                throw new IOException(proxy.HasCredentials
                    ? "Socks5 - 代理拒绝了所有提供的认证方式"
                    : "Socks5 - 代理要求用户名密码认证，但代理地址中没有配置凭据");
            }

            if (chosen == MethodUserPass)
            {
                await AuthenticateAsync(stream, proxy, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (chosen != MethodNoAuth)
            {
                throw new IOException("Socks5 - 代理选择了不支持的认证方式 " + chosen);
            }
        }

        /// <summary>RFC 1929 username/secret sub-negotiation.</summary>
        private static async Task AuthenticateAsync(Stream stream, ProxyEndpoint proxy,
            CancellationToken cancellationToken)
        {
            var username = Encoding.UTF8.GetBytes(proxy.Username ?? string.Empty);
            var secret = Encoding.UTF8.GetBytes(proxy.Secret ?? string.Empty);

            if (username.Length > MaxCredentialLength || secret.Length > MaxCredentialLength)
            {
                throw new IOException("Socks5 - 用户名或密码超过 255 字节上限");
            }

            var request = new byte[2 + username.Length + 1 + secret.Length];
            request[0] = AuthVersion;
            request[1] = (byte)username.Length;
            Buffer.BlockCopy(username, 0, request, 2, username.Length);

            var secretOffset = 2 + username.Length;
            request[secretOffset] = (byte)secret.Length;
            Buffer.BlockCopy(secret, 0, request, secretOffset + 1, secret.Length);

            await WriteAsync(stream, request, cancellationToken).ConfigureAwait(false);

            var response = await ReadExactlyAsync(stream, 2, cancellationToken).ConfigureAwait(false);

            // The reply version is 0x01 here, not the SOCKS version. A reply carrying anything else
            // is not an RFC 1929 answer at all, so it is reported instead of being read as a
            // status byte of a different protocol.
            if (response[0] != AuthVersion)
            {
                throw new IOException("Socks5 - 代理认证应答的版本是 " + response[0] + "，不是 1");
            }

            if (response[1] != 0x00)
            {
                throw new IOException("Socks5 - 代理拒绝了用户名密码（状态 " + response[1] + "）");
            }
        }

        /// <summary>Sends the CONNECT request and validates the reply.</summary>
        private static async Task RequestConnectAsync(Stream stream, byte[] address, int targetPort,
            CancellationToken cancellationToken)
        {
            var request = new byte[3 + address.Length + 2];
            request[0] = Version;
            request[1] = CommandConnect;
            request[2] = 0x00; // RSV
            Buffer.BlockCopy(address, 0, request, 3, address.Length);

            // The port is big endian (network byte order).
            var portOffset = 3 + address.Length;
            request[portOffset] = (byte)((targetPort >> 8) & 0xFF);
            request[portOffset + 1] = (byte)(targetPort & 0xFF);

            await WriteAsync(stream, request, cancellationToken).ConfigureAwait(false);

            var head = await ReadExactlyAsync(stream, 4, cancellationToken).ConfigureAwait(false);

            if (head[0] != Version)
            {
                throw new IOException("Socks5 - 代理连接应答的版本是 " + head[0] + "，不是 5");
            }

            if (head[1] != 0x00) throw new IOException(DescribeReply(head[1]));

            // The bound address has to be consumed so the stream is positioned at the tunnelled
            // payload, whatever address family the proxy reports.
            await ReadBoundAddressAsync(stream, head[3], cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Encodes the target address. With <paramref name="resolveRemotely"/> (a socks5h URL) the
        /// host name is always sent as a domain name (ATYP 3) so the proxy resolves it. Otherwise
        /// (a socks5 URL) the name is resolved here and the resulting address is sent in its
        /// binary form (ATYP 1 / 4); a name that cannot be resolved locally is an error, because
        /// silently handing it to the proxy would turn socks5 into socks5h.
        /// </summary>
        private static byte[] EncodeAddress(string targetHost, bool resolveRemotely)
        {
            var host = targetHost.Trim();
            var unbracketed = host.Length > 1 && host[0] == '[' && host[host.Length - 1] == ']'
                ? host.Substring(1, host.Length - 2)
                : host;

            if (IPAddress.TryParse(unbracketed, out var literal))
            {
                return EncodeIpAddress(literal);
            }

            if (!resolveRemotely)
            {
                // socks5 resolves locally: the proxy is only given an address.
                IPAddress resolved;

                if (!TryResolveLocally(unbracketed, out resolved))
                {
                    throw new IOException("Socks5 - 无法在本地解析主机名 " + unbracketed +
                                          "（socks5 由本机解析；如需让代理解析请改用 socks5h）");
                }

                return EncodeIpAddress(resolved);
            }

            var name = Encoding.UTF8.GetBytes(unbracketed);

            if (name.Length == 0 || name.Length > MaxDomainLength)
            {
                throw new IOException("Socks5 - 目标主机名长度必须在 1..255 字节之间");
            }

            var domain = new byte[2 + name.Length];
            domain[0] = AddressTypeDomain;
            domain[1] = (byte)name.Length;
            Buffer.BlockCopy(name, 0, domain, 2, name.Length);

            return domain;
        }

        private static byte[] EncodeIpAddress(IPAddress address)
        {
            var bytes = address.GetAddressBytes();

            if (bytes.Length == 4)
            {
                var ipv4 = new byte[1 + 4];
                ipv4[0] = AddressTypeIPv4;
                Buffer.BlockCopy(bytes, 0, ipv4, 1, 4);

                return ipv4;
            }

            if (bytes.Length == 16)
            {
                var ipv6 = new byte[1 + 16];
                ipv6[0] = AddressTypeIPv6;
                Buffer.BlockCopy(bytes, 0, ipv6, 1, 16);

                return ipv6;
            }

            throw new IOException("Socks5 - 不支持的地址族：" + address);
        }

        /// <summary>
        /// Resolves a host name on this machine, preferring IPv4 so the tunnel behaves the same
        /// on a dual stack host. Returns false when the name cannot be resolved.
        /// </summary>
        private static bool TryResolveLocally(string host, out IPAddress address)
        {
            address = null;

            try
            {
                var entry = Dns.GetHostEntry(host);

                if (entry?.AddressList == null || entry.AddressList.Length == 0) return false;

                // IPv4 first, so the tunnel behaves the same on a dual stack host.
                foreach (var candidate in entry.AddressList)
                {
                    if (candidate.AddressFamily != AddressFamily.InterNetwork) continue;

                    address = candidate;
                    return true;
                }

                address = entry.AddressList[0];

                return address != null;
            }
            catch (Exception)
            {
                // A name that cannot be resolved here is reported by the caller; the proxy must
                // not be asked to resolve it, because that is the socks5h behaviour.
                return false;
            }
        }

        private static async Task ReadBoundAddressAsync(Stream stream, byte addressType,
            CancellationToken cancellationToken)
        {
            switch (addressType)
            {
                case AddressTypeIPv4:
                    await ReadExactlyAsync(stream, 4 + 2, cancellationToken).ConfigureAwait(false);
                    return;
                case AddressTypeIPv6:
                    await ReadExactlyAsync(stream, 16 + 2, cancellationToken).ConfigureAwait(false);
                    return;
                case AddressTypeDomain:
                    var length = await ReadExactlyAsync(stream, 1, cancellationToken).ConfigureAwait(false);
                    await ReadExactlyAsync(stream, length[0] + 2, cancellationToken).ConfigureAwait(false);
                    return;
                default:
                    throw new IOException("Socks5 - 代理返回了未知的地址类型 " + addressType);
            }
        }

        private static string DescribeReply(byte reply)
        {
            var reason = reply switch
            {
                0x01 => "代理服务器内部错误",
                0x02 => "规则集不允许该连接",
                0x03 => "网络不可达",
                0x04 => "主机不可达",
                0x05 => "连接被拒绝",
                0x06 => "TTL 过期",
                0x07 => "不支持该命令",
                0x08 => "不支持该地址类型",
                _ => "未知错误"
            };

            return "Socks5 - 代理拒绝了连接：" + reason + "（应答码 " + reply + "）";
        }

        private static async Task WriteAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads exactly <paramref name="count"/> bytes. A short read means the proxy closed the
        /// connection mid-handshake, which is reported rather than silently accepted.
        /// </summary>
        private static async Task<byte[]> ReadExactlyAsync(Stream stream, int count,
            CancellationToken cancellationToken)
        {
            var buffer = new byte[count];
            var read = 0;

            while (read < count)
            {
                var n = await stream.ReadAsync(buffer, read, count - read, cancellationToken)
                    .ConfigureAwait(false);

                if (n <= 0)
                {
                    throw new IOException("Socks5 - 代理在握手中途关闭了连接（已读 " + read + " 字节，应为 " +
                                          count + " 字节）");
                }

                read += n;
            }

            return buffer;
        }
    }
}
