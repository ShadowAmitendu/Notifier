using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Notifier.Models;
using Notifier.Services;
using Notifier.Services.Checkers;
using Xunit;

namespace Notifier.Tests
{
    public class CheckerAndSchedulerTests
    {
        [Fact]
        public void ComputeIntervalWithJitter_RespectsPlusMinusTwentyPercent()
        {
            var min = MonitoringEngine.ComputeIntervalWithJitter(baseMinutes: 10, jitterPercent: 20, randomUnit: 0.0);
            var mid = MonitoringEngine.ComputeIntervalWithJitter(baseMinutes: 10, jitterPercent: 20, randomUnit: 0.5);
            var max = MonitoringEngine.ComputeIntervalWithJitter(baseMinutes: 10, jitterPercent: 20, randomUnit: 1.0);

            Assert.Equal(TimeSpan.FromMinutes(8), min);
            Assert.Equal(TimeSpan.FromMinutes(10), mid);
            Assert.Equal(TimeSpan.FromMinutes(12), max);
        }

        [Fact]
        public void ComputeErrorBackoff_ScalesExponentiallyAndCaps()
        {
            var e1 = MonitoringEngine.ComputeErrorBackoff(2, consecutiveErrors: 1, jitterPercent: 0);
            var e2 = MonitoringEngine.ComputeErrorBackoff(2, consecutiveErrors: 2, jitterPercent: 0);
            var e3 = MonitoringEngine.ComputeErrorBackoff(2, consecutiveErrors: 3, jitterPercent: 0);
            var e6 = MonitoringEngine.ComputeErrorBackoff(2, consecutiveErrors: 6, jitterPercent: 0);
            var retryAfter = MonitoringEngine.ComputeErrorBackoff(2, consecutiveErrors: 1, retryAfter: TimeSpan.FromMinutes(15), jitterPercent: 0);

            Assert.Equal(TimeSpan.FromMinutes(2), e1);
            Assert.Equal(TimeSpan.FromMinutes(4), e2);
            Assert.Equal(TimeSpan.FromMinutes(8), e3);
            Assert.Equal(TimeSpan.FromMinutes(60), e6);
            Assert.Equal(TimeSpan.FromMinutes(15), retryAfter);
        }

        [Fact]
        public void RollingFileLogger_RedactsSecretsFromUrlsAndText()
        {
            string url = "https://user:pass@api.example.com/feed?token=secret123&page=2&api_key=abc999";
            string safeUrl = RollingFileLogger.SanitizeUrl(url);

            Assert.DoesNotContain("secret123", safeUrl);
            Assert.DoesNotContain("abc999", safeUrl);
            Assert.DoesNotContain("pass", safeUrl);
            Assert.Contains("page=2", safeUrl);

            string rawMsg = "Authorization: Bearer super_secret_jwt\nCookie: session=xyz";
            string safeMsg = RollingFileLogger.SanitizeText(rawMsg);
            Assert.DoesNotContain("super_secret_jwt", safeMsg);
            Assert.DoesNotContain("session=xyz", safeMsg);
            Assert.Contains("[REDACTED]", safeMsg);
        }

        [Fact]
        public async Task StaticChecker_HandlesConditionalGet304AndTransient429()
        {
            int port = GetFreePort();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            int requestNo = 0;
            var serverTask = Task.Run(async () =>
            {
                for (int i = 0; i < 3; i++)
                {
                    var ctx = await listener.GetContextAsync();
                    requestNo++;

                    if (requestNo == 1)
                    {
                        ctx.Response.StatusCode = 200;
                        ctx.Response.AddHeader("ETag", "\"v1\"");
                        byte[] body = Encoding.UTF8.GetBytes("<html><body><div id='main'>Hello Static</div></body></html>");
                        await ctx.Response.OutputStream.WriteAsync(body);
                    }
                    else if (requestNo == 2)
                    {
                        string? ifNoneMatch = ctx.Request.Headers["If-None-Match"];
                        ctx.Response.StatusCode = ifNoneMatch == "\"v1\"" ? 304 : 200;
                    }
                    else
                    {
                        ctx.Response.StatusCode = 429;
                        ctx.Response.AddHeader("Retry-After", "45");
                    }

                    ctx.Response.Close();
                }
            });

            var checker = new StaticChecker();
            var site = new SiteEntry
            {
                Id = "static-test",
                Name = "Local",
                Url = $"http://127.0.0.1:{port}/",
                CheckMode = CheckMode.Static,
                CssSelector = "#main"
            };

            // 1. Initial 200 OK
            var r1 = await checker.CheckAsync(site, null);
            Assert.False(r1.IsError);
            Assert.Equal("Hello Static", r1.NormalizedText);
            Assert.Equal("\"v1\"", r1.ETag);

            // 2. Conditional GET -> 304
            var prevState = new SiteState { SiteId = site.Id, LastContentHash = r1.ContentHash, ETag = r1.ETag };
            var r2 = await checker.CheckAsync(site, prevState);
            Assert.False(r2.IsError);
            Assert.True(r2.IsNotModified);

            // 3. 429 Too Many Requests -> transient + RetryAfter
            var r3 = await checker.CheckAsync(site, prevState);
            Assert.True(r3.IsError);
            Assert.True(r3.IsTransientError);
            Assert.Equal(429, r3.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(45), r3.RetryAfter);

            await serverTask;
        }

        [Fact]
        public async Task ApiChecker_SendsCustomHeadersAndParsesJsonItems()
        {
            int port = GetFreePort();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();

            string? capturedHeader = null;
            var serverTask = Task.Run(async () =>
            {
                var ctx = await listener.GetContextAsync();
                capturedHeader = ctx.Request.Headers["X-Custom-Auth"];
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                byte[] body = Encoding.UTF8.GetBytes(@"{""items"":[{""title"":""Item One"",""url"":""https://example.com/1""}]}");
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            });

            var checker = new ApiChecker();
            var site = new SiteEntry
            {
                Id = "api-test",
                Name = "Local API",
                Url = $"http://127.0.0.1:{port}/",
                CheckMode = CheckMode.Api,
                CustomHeaders = "X-Custom-Auth: secret-token-value"
            };

            var res = await checker.CheckAsync(site, null);
            await serverTask;

            Assert.Equal("secret-token-value", capturedHeader);
            Assert.False(res.IsError);
            Assert.Single(res.Items);
            Assert.Equal("Item One", res.Items[0].Title);
            Assert.Equal("https://example.com/1", res.Items[0].Url);
        }

        private static int GetFreePort()
        {
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            return ((IPEndPoint)socket.LocalEndpoint).Port;
        }
    }
}
