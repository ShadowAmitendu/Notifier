using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Notifier.Models;

namespace Notifier.Services.Checkers
{
    public sealed class StaticChecker : ISiteChecker
    {
        public CheckMode Mode => CheckMode.Static;

        public async Task<SiteCheckOutput> CheckAsync(
            SiteEntry site,
            SiteState? previousState,
            CancellationToken cancellationToken = default)
        {
            try
            {
                using var request = HttpClientProvider.BuildRequest(
                    site,
                    previousState,
                    acceptJson: false,
                    useConditionalHeaders: true);

                using var response = await HttpClientProvider.Client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                string? eTag = response.Headers.ETag?.ToString() ?? previousState?.ETag;
                string? lastModified = response.Content.Headers.LastModified?.ToString("R") ?? previousState?.LastModified;

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    return SiteCheckOutput.NotModified(eTag, lastModified);
                }

                int statusCode = (int)response.StatusCode;
                if (!response.IsSuccessStatusCode)
                {
                    bool transient = statusCode == 429 || statusCode >= 500;
                    var retryAfter = HttpClientProvider.ExtractRetryAfter(response);
                    return SiteCheckOutput.Failure(
                        $"HTTP {statusCode} ({response.ReasonPhrase})",
                        isTransient: transient,
                        statusCode: statusCode,
                        retryAfter: retryAfter);
                }

                string html = await HttpClientProvider.ReadResponseBodyAsync(response, cancellationToken).ConfigureAwait(false);
                return await ContentNormalizer.NormalizeHtmlAsync(
                    html,
                    site.CssSelector,
                    request.RequestUri,
                    site.TrackAsList,
                    eTag,
                    lastModified,
                    statusCode,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return SiteCheckOutput.Failure("Request timed out.", isTransient: true);
            }
            catch (HttpRequestException ex)
            {
                return SiteCheckOutput.Failure(RollingFileLogger.SanitizeText(ex.Message), isTransient: true);
            }
            catch (Exception ex)
            {
                return SiteCheckOutput.Failure(RollingFileLogger.SanitizeText(ex.Message), isTransient: false);
            }
        }
    }
}
