using System;
using System.Threading.Tasks;
using Notifier.Services.Checkers;
using Xunit;

namespace Notifier.Tests
{
    public class ContentNormalizerTests
    {
        [Fact]
        public async Task NormalizeHtmlAsync_StripsScriptStyleNoscriptAndNormalizesWhitespace()
        {
            const string htmlA = @"
                <html>
                  <head>
                    <style>.x { color: red; }</style>
                    <script>window.__ts = 12345;</script>
                  </head>
                  <body>
                    <!-- dynamic comment -->
                    <noscript>Enable JS</noscript>
                    <div id='app'>  Hello   World  </div>
                  </body>
                </html>";

            const string htmlB = @"
                <html>
                  <head>
                    <style>.x { color: blue; }</style>
                    <script>window.__ts = 99999;</script>
                  </head>
                  <body>
                    <!-- changed comment -->
                    <noscript>No JS here either</noscript>
                    <div id='app'>
                      Hello
                      World
                    </div>
                  </body>
                </html>";

            var resultA = await ContentNormalizer.NormalizeHtmlAsync(htmlA, null, new Uri("https://example.com"), false);
            var resultB = await ContentNormalizer.NormalizeHtmlAsync(htmlB, null, new Uri("https://example.com"), false);

            Assert.False(resultA.IsError);
            Assert.False(resultB.IsError);
            Assert.Equal("Hello World", resultA.NormalizedText);
            Assert.Equal(resultA.NormalizedText, resultB.NormalizedText);
            Assert.Equal(resultA.ContentHash, resultB.ContentHash);
        }

        [Fact]
        public async Task NormalizeHtmlAsync_PreservesBlockLineBreaksWhileCollapsingInlineWraps()
        {
            const string html = "<html><body><h1>Header</h1><p>First\n  line</p><p>Second<br/>part</p></body></html>";

            var result = await ContentNormalizer.NormalizeHtmlAsync(html, null, new Uri("https://example.com"), false);

            Assert.False(result.IsError);
            Assert.Equal("Header\nFirst line\nSecond\npart", result.NormalizedText);
        }

        [Fact]
        public async Task NormalizeHtmlAsync_RespectsCssSelectorScope()
        {
            const string html1 = "<html><body><div class='ad'>Ad 1</div><main><span class='price'>$42</span></main></body></html>";
            const string html2 = "<html><body><div class='ad'>Ad 999</div><main><span class='price'>$42</span></main></body></html>";

            var r1 = await ContentNormalizer.NormalizeHtmlAsync(html1, "main .price", new Uri("https://example.com"), false);
            var r2 = await ContentNormalizer.NormalizeHtmlAsync(html2, "main .price", new Uri("https://example.com"), false);

            Assert.False(r1.IsError);
            Assert.Equal("$42", r1.NormalizedText);
            Assert.Equal(r1.ContentHash, r2.ContentHash);
        }

        [Fact]
        public async Task NormalizeHtmlAsync_ReturnsErrorWhenSelectorMissing()
        {
            const string html = "<html><body><p>Content</p></body></html>";

            var result = await ContentNormalizer.NormalizeHtmlAsync(html, "#does-not-exist", new Uri("https://example.com"), false);

            Assert.True(result.IsError);
            Assert.Contains("No element matched CSS selector", result.ErrorMessage);
        }

        [Fact]
        public async Task NormalizeHtmlAsync_ExtractsListItemsWithResolvedLinks()
        {
            const string html = @"
                <html><body>
                  <ul class='feed'>
                    <li><a href='/posts/1'>First Post</a></li>
                    <li><a href='https://cdn.example.com/posts/2'>Second Post</a></li>
                  </ul>
                </body></html>";

            var result = await ContentNormalizer.NormalizeHtmlAsync(html, ".feed li", new Uri("https://example.com/news"), extractItems: true);

            Assert.False(result.IsError);
            Assert.Equal(2, result.Items.Count);
            Assert.Equal("First Post", result.Items[0].Title);
            Assert.Equal("https://example.com/posts/1", result.Items[0].Url);
            Assert.Equal("Second Post", result.Items[1].Title);
            Assert.Equal("https://cdn.example.com/posts/2", result.Items[1].Url);
        }

        [Fact]
        public void NormalizeJson_ExtractsItemsWithOptionalPathAndFallsBackForScalarObject()
        {
            const string listJson = @"{
                ""meta"": { ""count"": 2 },
                ""data"": {
                    ""entries"": [
                        { ""title"": ""Release v2.0"", ""html_url"": ""https://example.com/r/2"" },
                        { ""title"": ""Release v1.0"", ""html_url"": ""https://example.com/r/1"" }
                    ]
                }
            }";

            var listResult = ContentNormalizer.NormalizeJson(listJson, "data.entries");
            Assert.False(listResult.IsError);
            Assert.Equal(2, listResult.Items.Count);
            Assert.Equal("Release v2.0", listResult.Items[0].Title);
            Assert.Equal("https://example.com/r/2", listResult.Items[0].Url);

            const string scalarJson = @"{ ""status"": ""healthy"", ""version"": ""1.2.3"" }";
            var scalarResult = ContentNormalizer.NormalizeJson(scalarJson, null);
            Assert.False(scalarResult.IsError);
            Assert.Empty(scalarResult.Items);
            Assert.Contains("\"status\": \"healthy\"", scalarResult.NormalizedText);
        }
    }
}
