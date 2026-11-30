using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Notifier.Models;

namespace Notifier.Services.Checkers
{
    public sealed class RenderedChecker : ISiteChecker
    {
        private const int NavigationTimeoutMs = 30000;
        private const int SelectorTimeoutMs = 15000;
        private const int NetworkIdleFallbackTimeoutMs = 5000;

        private const string ExtractScript = @"({ selector, trackAsList }) => {
            const roots = selector
                ? Array.from(document.querySelectorAll(selector))
                : [document.body || document.documentElement].filter(Boolean);

            if (roots.length === 0) {
                return { missingSelector: true, text: '', items: [] };
            }

            const stripNoise = (node) => {
                const clone = node.cloneNode(true);
                clone.querySelectorAll('script, style, noscript').forEach(n => n.remove());
                return clone;
            };

            const items = [];
            if (trackAsList) {
                let candidates = [];
                if (roots.length > 1) {
                    candidates = roots;
                } else {
                    const links = Array.from(roots[0].querySelectorAll('a[href]'));
                    const listItems = Array.from(roots[0].querySelectorAll('li'));
                    candidates = links.length > 1 ? links : (listItems.length > 1 ? listItems : roots);
                }

                for (const el of candidates) {
                    const clean = stripNoise(el);
                    const title = (clean.innerText || clean.textContent || '').replace(/\s+/g, ' ').trim();
                    const anchor = el.tagName === 'A' ? el : el.querySelector('a[href]');
                    const url = anchor && anchor.href && !anchor.href.startsWith('javascript:') ? anchor.href : '';
                    if (title || url) {
                        items.push({ title: title || url, url });
                    }
                }
            }

            const textParts = [];
            for (const root of roots) {
                const clean = stripNoise(root);
                const txt = (clean.innerText || clean.textContent || '').trim();
                if (txt) textParts.push(txt);
            }

            return {
                missingSelector: false,
                text: textParts.join('\n'),
                items
            };
        }";

        public CheckMode Mode => CheckMode.Rendered;

        public async Task<SiteCheckOutput> CheckAsync(
            SiteEntry site,
            SiteState? previousState,
            CancellationToken cancellationToken = default)
        {
            PlaywrightBrowserLease? lease = null;
            IBrowserContext? context = null;
            IPage? page = null;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var customHeaders = HttpClientProvider.ParseHeaders(site.CustomHeaders, out _, out bool hasUserAgent);
                string userAgent = hasUserAgent && customHeaders.TryGetValue("User-Agent", out string? ua)
                    ? ua
                    : HttpClientProvider.DefaultUserAgent;

                if (!string.IsNullOrWhiteSpace(site.CustomCookies))
                {
                    customHeaders["Cookie"] = site.CustomCookies.Trim();
                }

                Uri.TryCreate(site.Url, UriKind.Absolute, out Uri? targetUri);

                lease = await PlaywrightBrowserHost.Instance.AcquireBrowserAsync(cancellationToken).ConfigureAwait(false);
                context = await lease.Browser.NewContextAsync(new BrowserNewContextOptions
                {
                    UserAgent = userAgent
                }).WaitAsync(cancellationToken).ConfigureAwait(false);

                page = await context.NewPageAsync().WaitAsync(cancellationToken).ConfigureAwait(false);

                // Block heavy non-content assets and inject custom headers only for same-origin requests
                await page.RouteAsync("**/*", async route =>
                {
                    try
                    {
                        string resourceType = route.Request.ResourceType;
                        if (resourceType is "image" or "font" or "media")
                        {
                            await route.AbortAsync().ConfigureAwait(false);
                            return;
                        }

                        if (customHeaders.Count > 0 &&
                            targetUri != null &&
                            Uri.TryCreate(route.Request.Url, UriKind.Absolute, out var reqUri) &&
                            string.Equals(reqUri.Scheme, targetUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(reqUri.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase) &&
                            reqUri.Port == targetUri.Port)
                        {
                            var merged = new Dictionary<string, string>(route.Request.Headers, StringComparer.OrdinalIgnoreCase);
                            foreach (var kvp in customHeaders)
                            {
                                merged[kvp.Key] = kvp.Value;
                            }
                            await route.ContinueAsync(new RouteContinueOptions { Headers = merged }).ConfigureAwait(false);
                            return;
                        }

                        await route.ContinueAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore route callbacks fired during page teardown or cancellation
                    }
                }).WaitAsync(cancellationToken).ConfigureAwait(false);

                var response = await page.GotoAsync(site.Url, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = NavigationTimeoutMs
                }).WaitAsync(cancellationToken).ConfigureAwait(false);

                int? statusCode = response?.Status;
                if (statusCode.HasValue && statusCode.Value >= 400)
                {
                    bool transient = statusCode.Value == 429 || statusCode.Value >= 500;
                    return SiteCheckOutput.Failure(
                        $"HTTP {statusCode.Value}",
                        isTransient: transient,
                        statusCode: statusCode.Value);
                }

                if (!string.IsNullOrWhiteSpace(site.CssSelector))
                {
                    try
                    {
                        await page.WaitForSelectorAsync(site.CssSelector.Trim(), new PageWaitForSelectorOptions
                        {
                            State = WaitForSelectorState.Attached,
                            Timeout = SelectorTimeoutMs
                        }).WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        return SiteCheckOutput.Failure(
                            $"Timed out waiting for CSS selector: {site.CssSelector}",
                            isTransient: false,
                            statusCode: statusCode);
                    }
                }
                else
                {
                    // Allow client-side hydration requests to settle without fixed Task.Delay
                    try
                    {
                        await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions
                        {
                            Timeout = NetworkIdleFallbackTimeoutMs
                        }).WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // Long-polling / analytics pages may never hit NetworkIdle; proceed with rendered DOM
                    }
                }

                var payload = await page.EvaluateAsync<RenderedExtractDto>(
                    ExtractScript,
                    new
                    {
                        selector = string.IsNullOrWhiteSpace(site.CssSelector) ? null : site.CssSelector.Trim(),
                        trackAsList = site.TrackAsList
                    }).WaitAsync(cancellationToken).ConfigureAwait(false);

                if (payload == null || payload.MissingSelector)
                {
                    return SiteCheckOutput.Failure(
                        $"No element matched CSS selector: {site.CssSelector}",
                        isTransient: false,
                        statusCode: statusCode);
                }

                var items = payload.Items?
                    .Select(i => new SiteItem
                    {
                        Key = ContentNormalizer.BuildItemKey(i.Title, i.Url),
                        Title = ContentNormalizer.NormalizeWhitespace(i.Title),
                        Url = (i.Url ?? string.Empty).Trim()
                    })
                    .ToList();

                return ContentNormalizer.NormalizeRenderedPayload(
                    payload.Text,
                    items,
                    site.TrackAsList,
                    statusCode: statusCode);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TimeoutException)
            {
                return SiteCheckOutput.Failure("Rendered page navigation timed out.", isTransient: true);
            }
            catch (PlaywrightException ex)
            {
                string msg = RollingFileLogger.SanitizeText(ex.Message);
                bool transient = msg.Contains("net::ERR_", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("Timeout", StringComparison.OrdinalIgnoreCase);
                return SiteCheckOutput.Failure(msg, isTransient: transient);
            }
            catch (Exception ex)
            {
                return SiteCheckOutput.Failure(RollingFileLogger.SanitizeText(ex.Message), isTransient: false);
            }
            finally
            {
                if (page != null)
                {
                    try { await page.CloseAsync().ConfigureAwait(false); } catch { }
                }
                if (context != null)
                {
                    try { await context.DisposeAsync().ConfigureAwait(false); } catch { }
                }
                if (lease != null)
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private sealed class RenderedExtractDto
        {
            [JsonPropertyName("missingSelector")]
            public bool MissingSelector { get; set; }

            [JsonPropertyName("text")]
            public string Text { get; set; } = string.Empty;

            [JsonPropertyName("items")]
            public List<RenderedItemDto>? Items { get; set; }
        }

        private sealed class RenderedItemDto
        {
            [JsonPropertyName("title")]
            public string Title { get; set; } = string.Empty;

            [JsonPropertyName("url")]
            public string Url { get; set; } = string.Empty;
        }
    }
}
