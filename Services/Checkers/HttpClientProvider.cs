using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notifier.Models;

namespace Notifier.Services.Checkers
{
    public static class HttpClientProvider
    {
        public const string DefaultUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        private const int MaxResponseBytes = 10 * 1024 * 1024; // 10 MB safety limit

        private static readonly SocketsHttpHandler Handler = new()
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        };

        public static HttpClient Client { get; } = new(Handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        public static HttpRequestMessage BuildRequest(
            SiteEntry site,
            SiteState? previousState,
            bool acceptJson,
            bool useConditionalHeaders)
        {
            var method = new HttpMethod(string.IsNullOrWhiteSpace(site.HttpMethod) ? "GET" : site.HttpMethod.Trim().ToUpperInvariant());
            var request = new HttpRequestMessage(method, site.Url);

            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

            if (acceptJson)
            {
                request.Headers.Accept.ParseAdd("application/json, text/plain;q=0.9, */*;q=0.8");
            }
            else
            {
                request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
            }

            var parsedHeaders = ParseHeaders(site.CustomHeaders, out string? contentType, out bool hasUserAgent);
            foreach (var kvp in parsedHeaders)
            {
                request.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
            }

            if (!hasUserAgent)
            {
                request.Headers.UserAgent.ParseAdd(DefaultUserAgent);
            }

            if (!string.IsNullOrWhiteSpace(site.CustomCookies))
            {
                request.Headers.TryAddWithoutValidation("Cookie", site.CustomCookies.Trim());
            }

            if (useConditionalHeaders && method == HttpMethod.Get && previousState != null && previousState.HasBaseline)
            {
                if (!string.IsNullOrWhiteSpace(previousState.ETag))
                {
                    request.Headers.TryAddWithoutValidation("If-None-Match", previousState.ETag);
                }
                if (!string.IsNullOrWhiteSpace(previousState.LastModified))
                {
                    request.Headers.TryAddWithoutValidation("If-Modified-Since", previousState.LastModified);
                }
            }

            if (method == HttpMethod.Post)
            {
                request.Content = new StringContent(
                    site.RequestBody ?? string.Empty,
                    Encoding.UTF8,
                    string.IsNullOrWhiteSpace(contentType) ? "application/json" : contentType);
            }

            return request;
        }

        public static Dictionary<string, string> ParseHeaders(
            string? rawHeaders,
            out string? contentType,
            out bool hasUserAgent)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            contentType = null;
            hasUserAgent = false;

            if (string.IsNullOrWhiteSpace(rawHeaders))
            {
                return result;
            }

            using var reader = new StringReader(rawHeaders);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                int colonIdx = line.IndexOf(':');
                if (colonIdx <= 0) continue;

                string key = line[..colonIdx].Trim();
                string val = line[(colonIdx + 1)..].Trim();
                if (string.IsNullOrEmpty(key)) continue;

                if (key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    hasUserAgent = true;
                }

                if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = val;
                    continue;
                }

                result[key] = val;
            }

            return result;
        }

        public static TimeSpan? ExtractRetryAfter(HttpResponseMessage response)
        {
            var retryAfter = response.Headers.RetryAfter;
            if (retryAfter == null) return null;

            if (retryAfter.Delta.HasValue && retryAfter.Delta.Value > TimeSpan.Zero)
            {
                return retryAfter.Delta.Value;
            }

            if (retryAfter.Date.HasValue)
            {
                var diff = retryAfter.Date.Value - DateTimeOffset.UtcNow;
                if (diff > TimeSpan.Zero) return diff;
            }

            return null;
        }

        public static async Task<string> ReadResponseBodyAsync(HttpResponseMessage response, CancellationToken ct)
        {
            if (response.Content.Headers.ContentLength is > MaxResponseBytes)
            {
                throw new InvalidOperationException($"Response body exceeded {MaxResponseBytes / (1024 * 1024)} MB limit.");
            }

            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            byte[] buffer = new byte[8192];
            int total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaxResponseBytes)
                {
                    throw new InvalidOperationException($"Response body exceeded {MaxResponseBytes / (1024 * 1024)} MB limit.");
                }
                ms.Write(buffer, 0, read);
            }

            Encoding encoding = Encoding.UTF8;
            string? charset = response.Content.Headers.ContentType?.CharSet;
            if (!string.IsNullOrWhiteSpace(charset))
            {
                try
                {
                    encoding = Encoding.GetEncoding(charset.Trim('"'));
                }
                catch
                {
                    encoding = Encoding.UTF8;
                }
            }

            return encoding.GetString(ms.ToArray());
        }
    }
}
