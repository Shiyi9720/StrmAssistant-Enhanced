using StrmAssistant.Common;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace StrmAssistant.Verification
{
    /// <summary>
    /// SOCKS5 proxy support: the URL parser (with and without credentials, invalid schemes, paths)
    /// and the handshake byte order driven over an in-memory stream, so no socket is involved.
    /// </summary>
    internal static class Socks5Tests
    {
        public static void Run(TestRunner runner)
        {
            ParseWithCredentials(runner);
            ParseWithoutCredentials(runner);
            ParseInvalidSchemes(runner);
            ParsePathsAndPorts(runner);
            ParseKeepsHttpBehaviour(runner);
            GreetingBytes(runner);
            AuthBytes(runner);
            ConnectRequestBytes(runner);
            AddressEncoding(runner);
            ReplyHandling(runner);
            FailurePaths(runner);
            SchemeSemantics(runner);
            AuthenticationEdgeCases(runner);
            CredentialMasking(runner);
        }

        // ---------- URL parsing ----------

        private static void ParseWithCredentials(TestRunner runner)
        {
            runner.Section("P1. socks5 URLs with credentials");

            runner.Check("P1 user and secret parse", ProxyUrlParser.TryParse(
                "socks5://user:secret@127.0.0.1:1080", out var withAuth));
            runner.Check("P1 scheme is socks5", withAuth.Scheme == "socks5");
            runner.EqualString("P1 host", "127.0.0.1", withAuth.Host);
            runner.EqualLong("P1 port", 1080, withAuth.Port);
            runner.EqualString("P1 username", "user", withAuth.Username);
            runner.EqualString("P1 secret", "secret", withAuth.Secret);
            runner.Check("P1 credentials are reported", withAuth.HasCredentials);
            runner.Check("P1 it is a socks5 endpoint", withAuth.IsSocks5);

            // A secret containing ':' must survive: only the first colon separates.
            runner.Check("P1 a secret with colons parses", ProxyUrlParser.TryParse(
                "socks5://user:pa:ss:word@host:1080", out var colonPass));
            runner.EqualString("P1 the secret keeps its colons", "pa:ss:word", colonPass.Secret);
            runner.EqualString("P1 the username is not truncated", "user", colonPass.Username);

            // A percent-encoded '@' inside the secret must not split the user info.
            runner.Check("P1 an encoded @ in the secret parses", ProxyUrlParser.TryParse(
                "socks5://user:p%40x@host:1080", out var atPass));
            runner.EqualString("P1 the encoded @ is decoded", "p@x", atPass.Secret);
            runner.EqualString("P1 the host is still the proxy", "host", atPass.Host);

            // An encoded ':' is decoded as well and does not split the secret.
            runner.Check("P1 an encoded colon parses", ProxyUrlParser.TryParse(
                "socks5://user:a%3Ab@host:1080", out var encodedColon));
            runner.EqualString("P1 the encoded colon is decoded", "a:b", encodedColon.Secret);

            // socks5h is the common alias and behaves the same.
            runner.Check("P1 socks5h is accepted", ProxyUrlParser.TryParse(
                "socks5h://user:secret@host:1080", out var alias));
            runner.Check("P1 socks5h is a socks5 endpoint", alias.IsSocks5);
            runner.EqualString("P1 socks5h keeps its scheme", "socks5h", alias.Scheme);
        }

        private static void ParseWithoutCredentials(TestRunner runner)
        {
            runner.Section("P2. socks5 URLs without credentials");

            runner.Check("P2 host and port parse", ProxyUrlParser.TryParse(
                "socks5://127.0.0.1:1080", out var plain));
            runner.EqualString("P2 host", "127.0.0.1", plain.Host);
            runner.EqualLong("P2 port", 1080, plain.Port);
            runner.Check("P2 no credentials", !plain.HasCredentials);
            runner.EqualString("P2 empty username", string.Empty, plain.Username);
            runner.EqualString("P2 empty secret", string.Empty, plain.Secret);

            // A missing port falls back to the well known SOCKS port.
            runner.Check("P2 a host without a port parses", ProxyUrlParser.TryParse(
                "socks5://proxy.example", out var noPort));
            runner.EqualLong("P2 the default port is 1080", ProxyUrlParser.DefaultSocks5Port, noPort.Port);

            runner.Check("P2 a bracketed IPv6 literal parses", ProxyUrlParser.TryParse(
                "socks5://[::1]:1080", out var ipv6));
            runner.EqualString("P2 the brackets are stripped", "::1", ipv6.Host);
            runner.EqualLong("P2 its port", 1080, ipv6.Port);

            runner.Check("P2 a bracketed IPv6 literal without a port parses", ProxyUrlParser.TryParse(
                "socks5://[::1]", out var ipv6NoPort));
            runner.EqualLong("P2 its port is the default", 1080, ipv6NoPort.Port);

            // A user name without a secret is still a credential.
            runner.Check("P2 a bare username parses", ProxyUrlParser.TryParse(
                "socks5://user@host:1080", out var userOnly));
            runner.EqualString("P2 username", "user", userOnly.Username);
            runner.EqualString("P2 empty secret", string.Empty, userOnly.Secret);
        }

        private static void ParseInvalidSchemes(TestRunner runner)
        {
            runner.Section("P3. invalid schemes are rejected");

            runner.Check("P3 socks4 is rejected", !ProxyUrlParser.TryParse("socks4://host:1080", out _));
            runner.Check("P3 ftp is rejected", !ProxyUrlParser.TryParse("ftp://host:1080", out _));
            runner.Check("P3 a missing scheme is rejected", !ProxyUrlParser.TryParse("host:1080", out _));
            runner.Check("P3 an empty url is rejected", !ProxyUrlParser.TryParse("", out _));
            runner.Check("P3 a null url is rejected", !ProxyUrlParser.TryParse(null, out _));
            runner.Check("P3 whitespace is rejected", !ProxyUrlParser.TryParse("   ", out _));
            runner.Check("P3 a scheme without an authority is rejected",
                !ProxyUrlParser.TryParse("socks5://", out _));
            runner.Check("P3 a port of 0 is rejected", !ProxyUrlParser.TryParse("socks5://host:0", out _));
            runner.Check("P3 a port above 65535 is rejected",
                !ProxyUrlParser.TryParse("socks5://host:70000", out _));
            runner.Check("P3 a non numeric port is rejected",
                !ProxyUrlParser.TryParse("socks5://host:abc", out _));
            runner.Check("P3 an unterminated IPv6 literal is rejected",
                !ProxyUrlParser.TryParse("socks5://[::1:1080", out _));
            runner.Check("P3 a trailing colon with no port is rejected",
                !ProxyUrlParser.TryParse("socks5://host:", out _));

            // The plugin level helper must agree.
            runner.Check("P3 IsValidProxyUrl rejects socks4",
                !CommonUtility.IsValidProxyUrl("socks4://host:1080"));
            runner.Check("P3 IsValidProxyUrl accepts socks5",
                CommonUtility.IsValidProxyUrl("socks5://host:1080"));
            runner.Check("P3 IsSocks5ProxyUrl is false for http",
                !CommonUtility.IsSocks5ProxyUrl("http://host:8080"));
            runner.Check("P3 IsSocks5ProxyUrl is true for socks5",
                CommonUtility.IsSocks5ProxyUrl("socks5://host:1080"));
            runner.Check("P3 IsSocks5ProxyUrl is true for socks5h",
                CommonUtility.IsSocks5ProxyUrl("socks5h://host:1080"));
        }

        private static void ParsePathsAndPorts(TestRunner runner)
        {
            runner.Section("P4. paths, queries and ports");

            // A path is ignored: no proxy URL needs one, but a pasted value may carry one.
            runner.Check("P4 a path is ignored", ProxyUrlParser.TryParse(
                "socks5://user:secret@host:1080/some/path", out var withPath));
            runner.EqualString("P4 host", "host", withPath.Host);
            runner.EqualLong("P4 port", 1080, withPath.Port);
            runner.EqualString("P4 the path does not leak into the secret", "secret", withPath.Secret);

            runner.Check("P4 a query is ignored", ProxyUrlParser.TryParse(
                "socks5://host:1080?x=1", out var withQuery));
            runner.EqualString("P4 host", "host", withQuery.Host);
            runner.EqualLong("P4 port", 1080, withQuery.Port);

            runner.Check("P4 a fragment is ignored", ProxyUrlParser.TryParse(
                "socks5://host:1080#frag", out var withFragment));
            runner.EqualLong("P4 port", 1080, withFragment.Port);

            runner.Check("P4 the maximum port is accepted", ProxyUrlParser.TryParse(
                "socks5://host:65535", out var maxPort));
            runner.EqualLong("P4 port", 65535, maxPort.Port);

            runner.Check("P4 surrounding whitespace is trimmed", ProxyUrlParser.TryParse(
                "  socks5://host:1080  ", out var trimmed));
            runner.EqualString("P4 host", "host", trimmed.Host);
        }

        private static void ParseKeepsHttpBehaviour(TestRunner runner)
        {
            runner.Section("P5. the existing http/https behaviour does not regress");

            runner.Check("P5 http with credentials parses", ProxyUrlParser.TryParse(
                "http://user:secret@host:8080", out var http));
            runner.EqualString("P5 scheme", "http", http.Scheme);
            runner.EqualString("P5 host", "host", http.Host);
            runner.EqualLong("P5 port", 8080, http.Port);
            runner.EqualString("P5 username", "user", http.Username);
            runner.EqualString("P5 secret", "secret", http.Secret);
            runner.Check("P5 http is not socks5", !http.IsSocks5);

            runner.Check("P5 https parses", ProxyUrlParser.TryParse(
                "https://host:8443", out var https));
            runner.EqualString("P5 scheme", "https", https.Scheme);
            runner.EqualLong("P5 port", 8443, https.Port);

            // The default ports of the http schemes must stay what they were.
            runner.Check("P5 http without a port defaults to 80", ProxyUrlParser.TryParse(
                "http://host", out var httpDefault));
            runner.EqualLong("P5 port 80", 80, httpDefault.Port);

            runner.Check("P5 https without a port defaults to 443", ProxyUrlParser.TryParse(
                "https://host", out var httpsDefault));
            runner.EqualLong("P5 port 443", 443, httpsDefault.Port);

            // The public helper still reports the same parts for an http proxy.
            runner.Check("P5 TryParseProxyUrl still accepts http",
                CommonUtility.TryParseProxyUrl("http://user:secret@host:8080", out var schema,
                    out var host, out var port, out var username, out var parsedSecret));
            runner.EqualString("P5 schema", "http", schema);
            runner.EqualString("P5 host", "host", host);
            runner.EqualLong("P5 port", 8080, port);
            runner.EqualString("P5 username", "user", username);
            runner.EqualString("P5 secret", "secret", parsedSecret);

            runner.Check("P5 TryParseProxyUrl reports failure for a bad scheme",
                !CommonUtility.TryParseProxyUrl("socks4://host:1080", out _, out _, out _, out _, out _));

            runner.Check("P5 TryParseProxyUrl now accepts socks5",
                CommonUtility.TryParseProxyUrl("socks5://host:1080", out var s5Schema, out _, out var s5Port,
                    out _, out _));
            runner.EqualString("P5 socks5 schema", "socks5", s5Schema);
            runner.EqualLong("P5 socks5 port", 1080, s5Port);

            // A user info without a secret is not a usable http proxy credential and must stay
            // rejected, exactly as it was before SOCKS5 support existed.
            runner.Check("P5 an http user info without a secret is still rejected",
                !ProxyUrlParser.TryParse("http://user@host:8080", out _));
            runner.Check("P5 an https user info without a secret is still rejected",
                !ProxyUrlParser.TryParse("https://user@host:8443", out _));
            runner.Check("P5 IsValidProxyUrl rejects it too",
                !CommonUtility.IsValidProxyUrl("http://user@host:8080"));

            // RFC 1929 allows a bare user name, so socks5 must accept it.
            runner.Check("P5 a socks5 user name without a secret is accepted",
                ProxyUrlParser.TryParse("socks5://user@host:1080", out var bareUser));
            runner.EqualString("P5 the bare user name is kept", "user", bareUser.Username);
            runner.EqualString("P5 the secret is empty", string.Empty, bareUser.Secret);
            runner.Check("P5 a bare user name counts as a credential", bareUser.HasCredentials);
        }

        // ---------- handshake bytes ----------

        private static void GreetingBytes(TestRunner runner)
        {
            runner.Section("P6. the greeting offers the right methods");

            // No credentials: no-auth is offered first.
            var plain = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null, "example.org", 80);

            runner.Check("P6 the greeting was written", plain.Written.Count > 0);
            runner.EqualLong("P6 version byte is 5", 5, plain.Written[0][0]);

            // Without credentials only no-auth is offered: a proxy that insists on user/secret
            // must answer 0xFF and say the credentials are missing, rather than the client
            // offering a method it cannot actually perform.
            runner.EqualLong("P6 one method is offered", 1, plain.Written[0][1]);
            runner.EqualLong("P6 no-auth is the only method", 0x00, plain.Written[0][2]);
            runner.EqualLong("P6 the greeting length matches", 3, plain.Written[0].Length);
            runner.Check("P6 no auth request was sent before the CONNECT request",
                plain.Written.Count == 2);

            // With credentials: user/pass is offered first.
            var authed = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "user", "secret"),
                new byte[] { 0x05, 0x02 }, new byte[] { 0x01, 0x00 }, "example.org", 80);

            runner.EqualLong("P6 with credentials user/pass is offered first", 0x02, authed.Written[0][2]);
            runner.EqualLong("P6 with credentials no-auth is offered second", 0x00, authed.Written[0][3]);
            runner.Check("P6 an auth request followed", authed.Written.Count >= 2);
        }

        private static void AuthBytes(TestRunner runner)
        {
            runner.Section("P7. the RFC 1929 auth request byte order");

            var result = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "bob", "s3cret"),
                new byte[] { 0x05, 0x02 }, new byte[] { 0x01, 0x00 }, "example.org", 80);

            runner.Check("P7 the handshake completed", result.Succeeded, result.Error);
            runner.Check("P7 an auth request was written", result.Written.Count >= 2);

            if (result.Written.Count < 2) return;

            var auth = result.Written[1];

            runner.EqualLong("P7 the auth version is 1", 0x01, auth[0]);
            runner.EqualLong("P7 the username length", 3, auth[1]);
            runner.EqualString("P7 the username bytes", "bob", Encoding.UTF8.GetString(auth, 2, 3));
            runner.EqualLong("P7 the secret length", 6, auth[5]);
            runner.EqualString("P7 the secret bytes", "s3cret", Encoding.UTF8.GetString(auth, 6, 6));
            // VER + ULEN + user + PLEN + secret = 1 + 1 + 3 + 1 + 6.
            runner.EqualLong("P7 the request length is exact", 1 + 1 + 3 + 1 + 6, auth.Length);

            // A non-ASCII credential must be sent as its UTF-8 bytes with a byte length.
            var unicode = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "用户", "密码"),
                new byte[] { 0x05, 0x02 }, new byte[] { 0x01, 0x00 }, "example.org", 80);

            if (unicode.Written.Count >= 2)
            {
                var unicodeAuth = unicode.Written[1];
                var nameBytes = Encoding.UTF8.GetBytes("用户");
                var secretBytes = Encoding.UTF8.GetBytes("密码");

                runner.EqualLong("P7 the username length counts bytes", nameBytes.Length, unicodeAuth[1]);
                runner.EqualString("P7 the username bytes are UTF-8", "用户",
                    Encoding.UTF8.GetString(unicodeAuth, 2, nameBytes.Length));
                runner.EqualLong("P7 the secret length counts bytes", secretBytes.Length,
                    unicodeAuth[2 + nameBytes.Length]);
            }
        }

        private static void ConnectRequestBytes(TestRunner runner)
        {
            runner.Section("P8. the CONNECT request byte order");

            var result = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 },
                null,
                new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
                "example.org", 8080);

            runner.Check("P8 the handshake completed", result.Succeeded, result.Error);

            if (result.Written.Count < 2) return;

            var request = result.Written[1];

            runner.EqualLong("P8 version byte is 5", 5, request[0]);
            runner.EqualLong("P8 the command is CONNECT", 0x01, request[1]);
            runner.EqualLong("P8 the reserved byte is 0", 0x00, request[2]);
            runner.EqualLong("P8 the address type is a domain name", 0x03, request[3]);
            runner.EqualLong("P8 the domain length", 11, request[4]);
            runner.EqualString("P8 the domain bytes", "example.org",
                Encoding.UTF8.GetString(request, 5, 11));

            // The port is big endian: 8080 = 0x1F90.
            runner.EqualLong("P8 the port high byte", 0x1F, request[16]);
            runner.EqualLong("P8 the port low byte", 0x90, request[17]);
            runner.EqualLong("P8 the request length is exact", 4 + 1 + 11 + 2, request.Length);

            // A port whose high byte is zero must still be sent as two bytes.
            var lowPort = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
                "a", 80);

            if (lowPort.Written.Count >= 2)
            {
                var lowRequest = lowPort.Written[1];
                runner.EqualLong("P8 a small port has a zero high byte", 0x00, lowRequest[6]);
                runner.EqualLong("P8 a small port keeps its low byte", 80, lowRequest[7]);
            }
        }

        private static void AddressEncoding(TestRunner runner)
        {
            runner.Section("P9. literal addresses are sent in binary form");

            var v4 = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
                "192.168.1.10", 80);

            if (v4.Written.Count >= 2)
            {
                var v4Request = v4.Written[1];
                runner.EqualLong("P9 an IPv4 literal uses address type 1", 0x01, v4Request[3]);
                runner.Check("P9 the four address bytes follow",
                    v4Request[4] == 192 && v4Request[5] == 168 && v4Request[6] == 1 && v4Request[7] == 10);
            }

            var v6 = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
                "::1", 443);

            if (v6.Written.Count >= 2)
            {
                var v6Request = v6.Written[1];
                runner.EqualLong("P9 an IPv6 literal uses address type 4", 0x04, v6Request[3]);
                runner.EqualLong("P9 the request carries 16 address bytes", 4 + 16 + 2, v6Request.Length);
                runner.EqualLong("P9 the last address byte of ::1 is 1", 1, v6Request[19]);
            }

            // A bracketed literal is accepted as well.
            var bracketed = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
                "[::1]", 443);

            if (bracketed.Written.Count >= 2)
            {
                runner.EqualLong("P9 a bracketed IPv6 literal also uses type 4", 0x04,
                    bracketed.Written[1][3]);
            }

            // A non-ASCII host name is sent as its UTF-8 bytes with a byte length.
            var unicodeHost = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
                "例え.テスト", 80);

            if (unicodeHost.Written.Count >= 2)
            {
                var nameBytes = Encoding.UTF8.GetBytes("例え.テスト");
                runner.EqualLong("P9 the domain length counts bytes", nameBytes.Length,
                    unicodeHost.Written[1][4]);
                runner.EqualString("P9 the domain bytes are UTF-8", "例え.テスト",
                    Encoding.UTF8.GetString(unicodeHost.Written[1], 5, nameBytes.Length));
            }
        }

        private static void ReplyHandling(TestRunner runner)
        {
            runner.Section("P10. the reply is validated and the bound address consumed");

            // A domain typed bound address must be consumed so the stream sits at the payload.
            var domainReply = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x00, 0x00, 0x03, 0x03, (byte)'a', (byte)'b', (byte)'c', 0x00, 0x50 },
                "example.org", 80);

            runner.Check("P10 a domain bound address is accepted", domainReply.Succeeded,
                domainReply.Error);
            runner.EqualLong("P10 nothing is left unread", 0, domainReply.UnreadBytes);

            var v4Reply = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x00, 0x00, 0x01, 10, 0, 0, 1, 0x00, 0x50 },
                "example.org", 80);

            runner.Check("P10 an IPv4 bound address is accepted", v4Reply.Succeeded, v4Reply.Error);
            runner.EqualLong("P10 nothing is left unread", 0, v4Reply.UnreadBytes);

            var v6Reply = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x00, 0x00, 0x04 }
                    .Concat(new byte[16]).Concat(new byte[] { 0x00, 0x50 }).ToArray(),
                "example.org", 80);

            runner.Check("P10 an IPv6 bound address is accepted", v6Reply.Succeeded, v6Reply.Error);
            runner.EqualLong("P10 nothing is left unread", 0, v6Reply.UnreadBytes);

            // A refused connection must surface as an error, not as a tunnel.
            var refused = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x05, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
                "example.org", 80);

            runner.Check("P10 a refused connection fails", !refused.Succeeded);
            runner.Check("P10 the failure mentions the reply",
                refused.Error != null && refused.Error.Contains("拒绝"));

            // A proxy that requires auth when none was offered must fail cleanly.
            var noAcceptable = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0xFF }, null, "example.org", 80);

            runner.Check("P10 no acceptable method fails", !noAcceptable.Succeeded);

            // Rejected credentials must fail.
            var badAuth = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "u", "p"),
                new byte[] { 0x05, 0x02 }, new byte[] { 0x01, 0x01 }, "example.org", 80);

            runner.Check("P10 rejected credentials fail", !badAuth.Succeeded);
            runner.Check("P10 the failure mentions the credentials",
                badAuth.Error != null && badAuth.Error.Contains("用户名密码"));

            // A wrong version must be rejected.
            var badVersion = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x04, 0x00 }, null, "example.org", 80);

            runner.Check("P10 a wrong protocol version fails", !badVersion.Succeeded);

            // An unknown address type in the reply must be rejected.
            var badAddressType = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x00, 0x00, 0x09, 0, 0, 0, 0, 0, 0 },
                "example.org", 80);

            runner.Check("P10 an unknown bound address type fails", !badAddressType.Succeeded);
        }

        private static void FailurePaths(TestRunner runner)
        {
            runner.Section("P11. truncated replies and invalid arguments");

            // A proxy that closes the connection mid-handshake must be reported. No further reply
            // is scripted, so the short greeting is followed by EOF rather than by the next
            // message: a real socket would not let a later reply complete an earlier read.
            var truncated = HandshakeWithoutConnectReply(
                new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05 }, null, "example.org", 80);

            runner.Check("P11 a truncated greeting reply fails", !truncated.Succeeded);
            runner.Check("P11 the failure mentions the closed connection",
                truncated.Error != null && truncated.Error.Contains("关闭"));

            var empty = HandshakeWithoutConnectReply(
                new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                Array.Empty<byte>(), null, "example.org", 80);

            runner.Check("P11 an empty reply fails", !empty.Succeeded);

            // An invalid target must be refused before anything is written.
            var badPort = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null, "example.org", 0);

            runner.Check("P11 a target port of 0 fails", !badPort.Succeeded);

            var badHost = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null, "", 80);

            runner.Check("P11 an empty target host fails", !badHost.Succeeded);

            var badPortHigh = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null, "example.org", 70000);

            runner.Check("P11 a target port above 65535 fails", !badPortHigh.Succeeded);

            // A secret beyond the RFC 1929 limit must be refused.
            var longSecret = Handshake(
                new ProxyEndpoint("socks5h", "proxy", 1080, "u", new string('x', 256)),
                new byte[] { 0x05, 0x02 }, new byte[] { 0x01, 0x00 }, "example.org", 80);

            runner.Check("P11 an over long secret fails", !longSecret.Succeeded);
            runner.Check("P11 the failure mentions the byte limit",
                longSecret.Error != null && longSecret.Error.Contains("255"));

            // A secret of exactly 255 bytes is still legal.
            var maxSecret = Handshake(
                new ProxyEndpoint("socks5h", "proxy", 1080, "u", new string('x', 255)),
                new byte[] { 0x05, 0x02 }, new byte[] { 0x01, 0x00 }, "example.org", 80);

            runner.Check("P11 a 255 byte secret is accepted", maxSecret.Succeeded, maxSecret.Error);

            // A host name beyond the RFC 1928 limit must be refused.
            var longHost = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
                new string('h', 256), 80);

            runner.Check("P11 an over long host name fails", !longHost.Succeeded);

            // A null connect callback is a programming error, not a silent no-op.
            var nullConnect = false;
            try
            {
                Socks5Client.ConnectAsync(new ProxyEndpoint("socks5", "p", 1, "", ""), "h", 80,
                    null, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (ArgumentNullException)
            {
                nullConnect = true;
            }
            catch (Exception)
            {
                // any other exception is a failure of this check
            }

            runner.Check("P11 a null connect callback is rejected", nullConnect);

            // The stream must be disposed when the handshake fails, so a failed attempt does not
            // leak the connection to the proxy.
            var failingStream = new ScriptedDuplexStream(new byte[] { 0x05, 0x00 }, null,
                new byte[] { 0x05, 0x05, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, new HandshakeResult());

            try
            {
                Socks5Client.ConnectAsync(new ProxyEndpoint("socks5", "p", 1080, "", ""), "h", 80,
                        (_, __) => Task.FromResult<Stream>(failingStream), CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // expected
            }

            runner.Check("P11 the stream is disposed when the handshake fails", failingStream.IsDisposed);
        }

        // ---------- helpers ----------

        /// <summary>
        /// The two spellings must not be the same thing: socks5h hands the host name to the proxy,
        /// socks5 resolves it here and sends the address. A socks5 URL that silently let the proxy
        /// resolve the name would be a lie, so it is an error instead.
        /// </summary>
        private static void SchemeSemantics(TestRunner runner)
        {
            runner.Section("P12. socks5 and socks5h differ in who resolves the name");

            ProxyUrlParser.TryParse("socks5h://proxy:1080", out var remote);
            ProxyUrlParser.TryParse("socks5://proxy:1080", out var local);

            runner.Check("P12 socks5h asks the proxy to resolve", remote.ResolvesRemotely);
            runner.Check("P12 socks5 resolves locally", !local.ResolvesRemotely);
            runner.Check("P12 both are socks5 endpoints", remote.IsSocks5 && local.IsSocks5);

            // socks5h sends the name as a domain name (ATYP 3).
            var viaProxy = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null, "example.org", 80);

            runner.Check("P12 socks5h completes", viaProxy.Succeeded, viaProxy.Error);

            if (viaProxy.Written.Count >= 2)
            {
                runner.EqualLong("P12 socks5h sends a domain name", 0x03, viaProxy.Written[1][3]);
                runner.EqualString("P12 socks5h sends the name itself", "example.org",
                    Encoding.UTF8.GetString(viaProxy.Written[1], 5, 11));
            }

            // socks5 must never hand a name to the proxy: whether the name resolves locally or not
            // depends on the host's DNS, so the assertion is the invariant rather than a
            // particular resolver outcome. A name that cannot be resolved fails; one that can is
            // sent as an address. What must never happen is a domain name reaching the proxy.
            var byName = Handshake(new ProxyEndpoint("socks5", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null, "example.org", 80);

            if (byName.Succeeded)
            {
                runner.Check("P12 socks5 never sends a domain name",
                    byName.Written.Count >= 2 && byName.Written[1][3] != 0x03,
                    "address type " + (byName.Written.Count >= 2 ? byName.Written[1][3].ToString() : "?"));
                runner.Check("P12 socks5 sends a resolved address",
                    byName.Written.Count >= 2 &&
                    (byName.Written[1][3] == 0x01 || byName.Written[1][3] == 0x04));
            }
            else
            {
                // The name could not be resolved here, which must be reported as such rather than
                // falling back to remote resolution.
                runner.Check("P12 socks5 explains the scheme difference",
                    byName.Error != null && byName.Error.Contains("socks5h"), byName.Error);
                runner.Check("P12 socks5 opened no connection for a bad name",
                    byName.Written.Count == 0);
            }

            // A literal address is already resolved, so socks5 sends it in binary form.
            var literal = Handshake(new ProxyEndpoint("socks5", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null, "192.168.1.10", 80);

            runner.Check("P12 socks5 accepts a literal address", literal.Succeeded, literal.Error);

            if (literal.Written.Count >= 2)
            {
                runner.EqualLong("P12 socks5 sends a literal address", 0x01, literal.Written[1][3]);
            }

            // The same literal under socks5h stays a name, because that spelling asks the proxy to
            // resolve it; only a literal address is sent in binary form under either scheme.
            var literalRemote = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x00 }, null, "192.168.1.10", 80);

            runner.Check("P12 socks5h also accepts a literal address", literalRemote.Succeeded,
                literalRemote.Error);
        }

        /// <summary>
        /// The method negotiation must match what the endpoint can actually do, and an
        /// authentication reply that is not RFC 1929 at all must not be read as a status byte.
        /// </summary>
        private static void AuthenticationEdgeCases(TestRunner runner)
        {
            runner.Section("P13. authentication negotiation edge cases");

            // A proxy that demands user/secret while the URL carries none must say so.
            var needsAuth = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0xFF }, null, "example.org", 80);

            runner.Check("P13 a missing credential is reported", !needsAuth.Succeeded);
            runner.Check("P13 the message names the missing credentials",
                needsAuth.Error != null && needsAuth.Error.Contains("凭据"), needsAuth.Error);

            // With credentials both methods are offered, so a proxy accepting either works.
            var both = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "u", "p"),
                new byte[] { 0x05, 0x00 }, null, "example.org", 80);

            runner.Check("P13 a no-auth proxy still works with credentials", both.Succeeded, both.Error);

            // An authentication reply whose version is not 1 is not an RFC 1929 answer.
            var badAuthVersion = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "u", "p"),
                new byte[] { 0x05, 0x02 }, new byte[] { 0x05, 0x00 }, "example.org", 80);

            runner.Check("P13 a wrong auth reply version fails", !badAuthVersion.Succeeded);
            runner.Check("P13 the message names the version",
                badAuthVersion.Error != null && badAuthVersion.Error.Contains("版本"),
                badAuthVersion.Error);

            // A rejected credential is a failure even though the version is right.
            var rejected = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "u", "p"),
                new byte[] { 0x05, 0x02 }, new byte[] { 0x01, 0x01 }, "example.org", 80);

            runner.Check("P13 rejected credentials fail", !rejected.Succeeded);

            // An unknown method that is neither 0x00, 0x02 nor 0xFF must be refused.
            var unknownMethod = Handshake(new ProxyEndpoint("socks5h", "proxy", 1080, "", ""),
                new byte[] { 0x05, 0x01 }, null, "example.org", 80);

            runner.Check("P13 an unsupported method fails", !unknownMethod.Succeeded);

            // The proxy connection must be released when the handshake fails.
            var stream = new ScriptedDuplexStream(new byte[] { 0x05, 0xFF }, null, null,
                new HandshakeResult());

            try
            {
                Socks5Client.ConnectAsync(new ProxyEndpoint("socks5h", "p", 1080, "", ""), "example.org",
                        80, (_, __) => Task.FromResult<Stream>(stream), CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // expected
            }

            runner.Check("P13 the stream is released when negotiation fails", stream.IsDisposed);
        }

        /// <summary>
        /// A proxy URL carries a secret, and both the invalid-URL log line and the options dump
        /// write it out; neither may put the secret in the log.
        /// </summary>
        private static void CredentialMasking(TestRunner runner)
        {
            runner.Section("P14. proxy credentials never reach a log");

            var masked = CommonUtility.MaskProxyUrl("socks5://alice:{{PASSWORD_e0n6su6i}}@proxy.example:1080");

            runner.Check("P14 the secret is gone", !masked.Contains("s3cr3t"), masked);
            runner.Check("P14 the user name is gone", !masked.Contains("alice"), masked);
            runner.Check("P14 the host stays", masked.Contains("proxy.example"), masked);
            runner.Check("P14 the port stays", masked.Contains("1080"), masked);
            runner.Check("P14 the scheme stays", masked.StartsWith("socks5://", StringComparison.Ordinal));

            // A URL whose secret contains an '@' must still be masked completely.
            var atSecret = CommonUtility.MaskProxyUrl("http://bob:p%40ss@proxy:8080");

            runner.Check("P14 an encoded @ secret is gone", !atSecret.Contains("p%40ss"), atSecret);
            runner.Check("P14 an encoded @ secret leaves no user info", !atSecret.Contains("bob"), atSecret);

            // A URL without credentials is unchanged apart from normalisation.
            runner.EqualString("P14 a URL without credentials is kept", "socks5://proxy:1080",
                CommonUtility.MaskProxyUrl("socks5://proxy:1080"));

            // Text that is not a URL at all must not be echoed.
            runner.EqualString("P14 a non-URL is hidden", "***", CommonUtility.MaskProxyUrl("not-a-url"));
            runner.EqualString("P14 an empty URL is reported as empty", "EMPTY",
                CommonUtility.MaskProxyUrl("   "));
            runner.EqualString("P14 a null URL is reported as empty", "EMPTY",
                CommonUtility.MaskProxyUrl(null));

            // The endpoint type must not print its secret through ToString either.
            ProxyUrlParser.TryParse("socks5://alice:{{PASSWORD_e0n6su6i}}@proxy:1080", out var endpoint);
            runner.Check("P14 the endpoint keeps the secret out of its text",
                !endpoint.ToString().Contains("s3cr3t"), endpoint.ToString());
        }

        private sealed class HandshakeResult
        {
            public List<byte[]> Written { get; } = new List<byte[]>();
            public bool Succeeded { get; set; }
            public string Error { get; set; }
            public int UnreadBytes { get; set; }
        }

        /// <summary>
        /// Drives the real <see cref="Socks5Client"/> against an in-memory duplex stream: the
        /// replies the proxy would send are pre-loaded, and every request the client writes is
        /// captured so its exact bytes can be asserted.
        /// </summary>
        private static HandshakeResult Handshake(ProxyEndpoint proxy, byte[] greetingReply,
            byte[] authReply, string targetHost, int targetPort)
        {
            return Handshake(proxy, greetingReply, authReply,
                new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, targetHost, targetPort);
        }

        /// <summary>
        /// Drives a handshake whose proxy never answers the CONNECT request, so that a truncated
        /// earlier reply ends in EOF instead of being completed by a later scripted message.
        /// </summary>
        private static HandshakeResult HandshakeWithoutConnectReply(ProxyEndpoint proxy,
            byte[] greetingReply, byte[] authReply, string targetHost, int targetPort)
        {
            return Handshake(proxy, greetingReply, authReply, null, targetHost, targetPort);
        }

        private static HandshakeResult Handshake(ProxyEndpoint proxy, byte[] greetingReply,
            byte[] authReply, byte[] connectReply, string targetHost, int targetPort)
        {
            var result = new HandshakeResult();
            var stream = new ScriptedDuplexStream(greetingReply, authReply, connectReply, result);

            try
            {
                Socks5Client.ConnectAsync(proxy, targetHost, targetPort,
                        (_, __) => Task.FromResult<Stream>(stream), CancellationToken.None)
                    .GetAwaiter().GetResult();

                result.Succeeded = true;
                result.UnreadBytes = stream.UnreadBytes;
            }
            catch (Exception e)
            {
                result.Succeeded = false;
                result.Error = e.Message;
            }

            return result;
        }

        /// <summary>
        /// A duplex stream whose read side replays the scripted proxy replies in order and whose
        /// write side records what the client sent. Each reply is consumed as a whole message so
        /// that a partially read greeting cannot be satisfied by the following reply.
        /// </summary>
        private sealed class ScriptedDuplexStream : Stream
        {
            private readonly Queue<byte[]> _replies = new Queue<byte[]>();
            private readonly HandshakeResult _result;
            private byte[] _current = Array.Empty<byte>();
            private int _offset;

            public ScriptedDuplexStream(byte[] greetingReply, byte[] authReply, byte[] connectReply,
                HandshakeResult result)
            {
                _result = result;

                if (greetingReply != null) _replies.Enqueue(greetingReply);
                if (authReply != null) _replies.Enqueue(authReply);
                if (connectReply != null) _replies.Enqueue(connectReply);
            }

            public bool IsDisposed { get; private set; }

            public int UnreadBytes => _current.Length - _offset + _replies.Sum(r => r.Length);

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (IsDisposed) throw new ObjectDisposedException(nameof(ScriptedDuplexStream));

                if (_offset >= _current.Length)
                {
                    if (_replies.Count == 0) return 0;

                    _current = _replies.Dequeue();
                    _offset = 0;
                }

                var available = _current.Length - _offset;
                var toCopy = Math.Min(count, available);

                Buffer.BlockCopy(_current, _offset, buffer, offset, toCopy);
                _offset += toCopy;

                return toCopy;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (IsDisposed) throw new ObjectDisposedException(nameof(ScriptedDuplexStream));

                var copy = new byte[count];
                Buffer.BlockCopy(buffer, offset, copy, 0, count);
                _result.Written.Add(copy);
            }

            public override void Flush()
            {
            }

            protected override void Dispose(bool disposing)
            {
                IsDisposed = true;
                base.Dispose(disposing);
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
