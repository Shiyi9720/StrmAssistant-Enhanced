using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace StrmAssistant.Common
{
    /// <summary>
    /// Small helpers that are shared by the whole plugin: URL validation, proxy probing and
    /// the few text utilities the option pages and the scheduled tasks rely on.
    /// </summary>
    public static class CommonUtility
    {
        private const string MovieDbApiKeyPattern = "^[a-fA-F0-9]{32}$";

        private static readonly Regex MovieDbApiKeyRegex = new Regex(MovieDbApiKeyPattern, RegexOptions.Compiled);

        public static bool IsValidHttpUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return false;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uriResult))
            {
                return false;
            }

            return IsHttpScheme(uriResult.Scheme);
        }

        public static bool IsValidMovieDbApiKey(string apiKey)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return false;
            }

            return MovieDbApiKeyRegex.IsMatch(apiKey);
        }

        public static bool IsValidProxyUrl(string proxyUrl)
        {
            // The shared parser accepts http, https, socks5 and socks5h and rejects everything
            // else, including a URL whose port or user info cannot be used. Uri is deliberately
            // not used for SOCKS5: it throws on a password that contains a raw '@'.
            if (ProxyUrlParser.TryParse(proxyUrl, out var endpoint))
            {
                return endpoint.Port > 0 && endpoint.Port <= 65535;
            }

            // The rejected text is logged with its credentials masked: a mistyped proxy URL is
            // exactly the case where a secret ends up in the log.
            Plugin.Instance?.Logger?.Debug("CommonUtility - 代理地址无效: " + MaskProxyUrl(proxyUrl));

            return false;
        }

        /// <summary>
        /// Renders a proxy URL without its credentials, so it can be written to a log. Anything
        /// before the last '@' is user info and is replaced by a fixed placeholder; when the text
        /// cannot be parsed at all, only the scheme and host part is kept and the rest dropped.
        /// </summary>
        public static string MaskProxyUrl(string proxyUrl)
        {
            if (string.IsNullOrWhiteSpace(proxyUrl)) return "EMPTY";

            var text = proxyUrl.Trim();
            var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);

            if (schemeEnd <= 0) return "***";

            var scheme = text.Substring(0, schemeEnd);
            var remainder = text.Substring(schemeEnd + 3);
            var authorityEnd = remainder.IndexOfAny(new[] { '/', '?', '#' });

            if (authorityEnd >= 0) remainder = remainder.Substring(0, authorityEnd);

            var atIndex = remainder.LastIndexOf('@');

            // The authority itself is kept: it is what makes a log line useful, and it never
            // carries credentials.
            return scheme + "://" + (atIndex >= 0 ? "***@" + remainder.Substring(atIndex + 1) : remainder);
        }

        public static bool TryParseProxyUrl(string proxyUrl, out string schema, out string host, out int port, out string username, out string password)
        {
            if (!ProxyUrlParser.TryParse(proxyUrl, out var endpoint))
            {
                schema = host = username = password = string.Empty;
                port = 0;

                return false;
            }

            schema = endpoint.Scheme;
            host = endpoint.Host;
            port = endpoint.Port;
            username = endpoint.Username;
            password = endpoint.Secret;

            return true;
        }

        /// <summary>
        /// True when the configured proxy speaks SOCKS5, which needs its own tunnel instead of an
        /// HTTP proxy. A malformed URL is not SOCKS5, so the caller keeps the existing behaviour.
        /// </summary>
        public static bool IsSocks5ProxyUrl(string proxyUrl)
        {
            return ProxyUrlParser.TryParse(proxyUrl, out var endpoint) && endpoint.IsSocks5;
        }

        /// <summary>Returns the parsed proxy endpoint, or null when the URL cannot be used.</summary>
        public static ProxyEndpoint? GetProxyEndpoint(string proxyUrl)
        {
            return ProxyUrlParser.TryParse(proxyUrl, out var endpoint) ? endpoint : (ProxyEndpoint?) null;
        }

        public static (bool isReachable, double? tcpPing) CheckProxyReachability(string host, int port)
        {
            try
            {
                var tcpPing = MeasureTcpConnect(host, port);
                if (tcpPing.HasValue)
                {
                    return (true, tcpPing);
                }
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Debug("CommonUtility - Timed network probe failed" +
                                               Environment.NewLine + e);
            }

            return (false, null);
        }

        public static (bool isReachable, double? httpPing) CheckProxyReachability(string scheme, string host, int port,
            string username, string password)
        {
            var httpPing = ProbeHttpConnect(scheme, host, port, username, password);

            return (httpPing.HasValue, httpPing);
        }

        /// <summary>Times a no-content probe through the proxy, or returns null on failure.</summary>
        private static double? ProbeHttpConnect(string scheme, string host, int port, string username,
            string password)
        {
            try
            {
                // A SOCKS5 proxy cannot be reached through HttpClientHandler.ProbeHttpConnect would
                // build an http:// WebProxy from it, which the proxy does not understand, so the
                // probe is skipped for that scheme rather than reporting a false failure.
                if (string.Equals(scheme, ProxyUrlParser.Socks5Scheme, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(scheme, ProxyUrlParser.Socks5HostScheme, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var proxyUrl = BuildProxyUri(scheme, host, port);

                using var handler = new HttpClientHandler
                {
                    Proxy = new WebProxy(proxyUrl)
                    {
                        Credentials = HasCredentials(username, password)
                            ? new NetworkCredential(username, password)
                            : null
                    },
                    UseProxy = true
                };

                using var client = new HttpClient(handler)
                {
                    Timeout = TimeSpan.FromMilliseconds(666)
                };

                var probes = new[]
                {
                    client.GetAsync("http://www.gstatic.com/generate_204"),
                    client.GetAsync("http://www.google.com/generate_204")
                };

                var stopwatch = Stopwatch.StartNew();
                var winner = Task.WhenAny(probes).Result;
                stopwatch.Stop();

                if (!IsNoContent(winner))
                {
                    winner = ReferenceEquals(winner, probes[0]) ? probes[1] : probes[0];
                }

                if (IsNoContent(winner))
                {
                    return stopwatch.Elapsed.TotalMilliseconds;
                }
            }
            catch (Exception e)
            {
                Plugin.Instance?.Logger?.Debug("CommonUtility - Ping probe failed" +
                                               Environment.NewLine + e);
            }

            return null;
        }

        public static string GenerateFixedCode(string input, string prefix, int length)
        {
            var hash = ComputeMd5Hex(input);
            var head = hash.Substring(0, length);

            return prefix + head.ToLower();
        }

        public static long Find(long x, Dictionary<long, long> parent)
        {
            var root = x;

            while (!IsRoot(parent, root))
            {
                root = parent[root];
            }

            var current = x;

            while (!IsRoot(parent, current))
            {
                var next = parent[current];
                parent[current] = root;
                current = next;
            }

            return root;
        }

        /// <summary>Builds the proxy uri the reachability probe connects through.</summary>
        private static Uri BuildProxyUri(string scheme, string host, int port)
        {
            return new UriBuilder(scheme, host, port).Uri;
        }

        /// <summary>True when the given id already is the representative of its set.</summary>
        private static bool IsRoot(Dictionary<long, long> parent, long id)
        {
            return parent[id] == id;
        }

        public static void Union(long x, long y, Dictionary<long, long> parent)
        {
            var first = Find(x, parent);
            var second = Find(y, parent);

            if (first != second)
            {
                parent[first] = second;
            }
        }

        public static bool IsDirectoryEmpty(string directoryPath)
        {
            if (!Directory.Exists(directoryPath))
            {
                return false;
            }

            using var entries = Directory.EnumerateFileSystemEntries(directoryPath).GetEnumerator();

            return !entries.MoveNext();
        }

        public static double LevenshteinDistance(string str1, string str2)
        {
            var editDistance = ComputeEditDistance(str1, str2);
            var longestSide = Math.Max(str1.Length, str2.Length);

            return 1.0 - editDistance / (double)longestSide;
        }

        /// <summary>True for the two schemes a plain HTTP URL may use.</summary>
        private static bool IsHttpScheme(string scheme)
        {
            return scheme == Uri.UriSchemeHttp || scheme == Uri.UriSchemeHttps;
        }

        private static bool HasCredentials(string username, string password)
        {
            return !string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password);
        }

        private static bool IsNoContent(Task<HttpResponseMessage> task)
        {
            return task.Status == TaskStatus.RanToCompletion && task.Result.IsSuccessStatusCode &&
                   task.Result.StatusCode == HttpStatusCode.NoContent;
        }

        /// <summary>Connects to the endpoint and returns the elapsed time, or null on timeout.</summary>
        private static double? MeasureTcpConnect(string host, int port)
        {
            using var tcpClient = new TcpClient();

            var stopwatch = Stopwatch.StartNew();
            if (!tcpClient.ConnectAsync(host, port).Wait(999)) return null;

            stopwatch.Stop();

            return stopwatch.Elapsed.TotalMilliseconds;
        }

        /// <summary>Returns the md5 of the input as an upper case hex string.</summary>
        private static string ComputeMd5Hex(string input)
        {
            using var md5 = MD5.Create();

            return BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(input))).Replace("-", "");
        }

        /// <summary>Number of single character edits needed to turn one string into the other.</summary>
        private static int ComputeEditDistance(string str1, string str2)
        {
            var previousRow = new int[str2.Length + 1];
            var currentRow = new int[str2.Length + 1];

            for (var j = 0; j <= str2.Length; j++)
            {
                previousRow[j] = j;
            }

            for (var i = 1; i <= str1.Length; i++)
            {
                currentRow[0] = i;

                for (var j = 1; j <= str2.Length; j++)
                {
                    var substitutionCost = str1[i - 1] == str2[j - 1] ? 0 : 1;

                    currentRow[j] = Math.Min(Math.Min(currentRow[j - 1] + 1, previousRow[j] + 1),
                        previousRow[j - 1] + substitutionCost);
                }

                var swap = previousRow;
                previousRow = currentRow;
                currentRow = swap;
            }

            return previousRow[str2.Length];
        }
    }
}
