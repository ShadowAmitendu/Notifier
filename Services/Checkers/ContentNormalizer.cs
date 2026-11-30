using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Notifier.Models;

namespace Notifier.Services.Checkers
{
    public static class ContentNormalizer
    {
        private static readonly Regex HorizontalWhitespaceRegex = new(@"[ \t\u00A0]+", RegexOptions.Compiled);
        private static readonly Regex AnyWhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
        private static readonly Regex JsonIndexSegmentRegex = new(@"^([^\[\]]+)\[(\d+)\]$", RegexOptions.Compiled);

        private static readonly HashSet<string> BlockTagNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "ADDRESS", "ARTICLE", "ASIDE", "BLOCKQUOTE", "DD", "DETAILS", "DIALOG", "DIV",
            "DL", "DT", "FIELDSET", "FIGCAPTION", "FIGURE", "FOOTER", "FORM",
            "H1", "H2", "H3", "H4", "H5", "H6", "HEADER", "HGROUP", "HR",
            "LI", "MAIN", "NAV", "OL", "P", "PRE", "SECTION", "TABLE", "TR", "UL"
        };

        private static readonly string[] PreferredArrayKeys =
        {
            "items", "data", "results", "entries", "posts", "articles", "releases",
            "records", "list", "events", "updates", "notifications", "stories"
        };

        private static readonly string[] PreferredTitleKeys =
        {
            "title", "name", "headline", "subject", "label", "summary",
            "tag_name", "version", "message", "text", "description", "id"
        };

        private static readonly string[] PreferredUrlKeys =
        {
            "url", "link", "html_url", "href", "permalink", "uri", "web_url", "canonical_url"
        };

        public static async Task<SiteCheckOutput> NormalizeHtmlAsync(
            string html,
            string? cssSelector,
            Uri? baseUri,
            bool extractItems,
            string? eTag = null,
            string? lastModified = null,
            int? statusCode = null,
            CancellationToken cancellationToken = default)
        {
            var parser = new HtmlParser();
            using var document = await parser.ParseDocumentAsync(html ?? string.Empty, cancellationToken).ConfigureAwait(false);

            List<IElement> scopedElements;
            if (!string.IsNullOrWhiteSpace(cssSelector))
            {
                try
                {
                    scopedElements = document.QuerySelectorAll(cssSelector.Trim()).ToList();
                }
                catch (DomException ex)
                {
                    return SiteCheckOutput.Failure($"Invalid CSS selector '{cssSelector}': {ex.Message}", statusCode: statusCode);
                }

                if (scopedElements.Count == 0)
                {
                    return SiteCheckOutput.Failure($"No element matched CSS selector: {cssSelector}", statusCode: statusCode);
                }
            }
            else
            {
                IElement? root = document.Body ?? document.DocumentElement;
                if (root == null)
                {
                    return new SiteCheckOutput
                    {
                        StatusCode = statusCode,
                        ETag = eTag,
                        LastModified = lastModified,
                        NormalizedText = string.Empty,
                        ContentHash = ComputeSha256(string.Empty)
                    };
                }
                scopedElements = new List<IElement> { root };
            }

            foreach (var el in scopedElements)
            {
                StripNoiseNodes(el);
            }

            if (extractItems)
            {
                var items = ExtractHtmlItems(scopedElements, baseUri);
                if (items.Count > 0)
                {
                    string formatted = FormatItemsText(items);
                    return new SiteCheckOutput
                    {
                        StatusCode = statusCode,
                        ETag = eTag,
                        LastModified = lastModified,
                        Items = items,
                        NormalizedText = formatted,
                        ContentHash = ComputeSha256(formatted)
                    };
                }
            }

            var sb = new StringBuilder();
            foreach (var el in scopedElements)
            {
                string part = NormalizeWhitespace(ExtractBlockAwareText(el));
                if (!string.IsNullOrEmpty(part))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(part);
                }
            }

            string normalized = sb.ToString();
            return new SiteCheckOutput
            {
                StatusCode = statusCode,
                ETag = eTag,
                LastModified = lastModified,
                NormalizedText = normalized,
                ContentHash = ComputeSha256(normalized)
            };
        }

        public static SiteCheckOutput NormalizeRenderedPayload(
            string extractedText,
            IReadOnlyList<SiteItem>? items,
            bool trackAsList,
            string? eTag = null,
            string? lastModified = null,
            int? statusCode = null)
        {
            if (trackAsList && items != null && items.Count > 0)
            {
                var deduped = DeduplicateItems(items);
                string formatted = FormatItemsText(deduped);
                return new SiteCheckOutput
                {
                    StatusCode = statusCode,
                    ETag = eTag,
                    LastModified = lastModified,
                    Items = deduped,
                    NormalizedText = formatted,
                    ContentHash = ComputeSha256(formatted)
                };
            }

            string normalized = NormalizeWhitespace(extractedText);
            return new SiteCheckOutput
            {
                StatusCode = statusCode,
                ETag = eTag,
                LastModified = lastModified,
                NormalizedText = normalized,
                ContentHash = ComputeSha256(normalized)
            };
        }

        public static SiteCheckOutput NormalizeJson(
            string json,
            string? selectorPath,
            string? eTag = null,
            string? lastModified = null,
            int? statusCode = null)
        {
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
                JsonElement target = doc.RootElement;

                if (!string.IsNullOrWhiteSpace(selectorPath))
                {
                    if (!TryResolveJsonPath(target, selectorPath.Trim(), out target))
                    {
                        return SiteCheckOutput.Failure($"JSON path not found: {selectorPath}", statusCode: statusCode);
                    }
                }

                List<SiteItem> items = ExtractJsonItems(target);
                if (items.Count > 0)
                {
                    string formatted = FormatItemsText(items);
                    return new SiteCheckOutput
                    {
                        StatusCode = statusCode,
                        ETag = eTag,
                        LastModified = lastModified,
                        Items = items,
                        NormalizedText = formatted,
                        ContentHash = ComputeSha256(formatted)
                    };
                }

                string canonicalJson = JsonSerializer.Serialize(target, new JsonSerializerOptions { WriteIndented = true });
                string normalized = NormalizeWhitespace(canonicalJson);
                return new SiteCheckOutput
                {
                    StatusCode = statusCode,
                    ETag = eTag,
                    LastModified = lastModified,
                    NormalizedText = normalized,
                    ContentHash = ComputeSha256(normalized)
                };
            }
            catch (JsonException ex)
            {
                return SiteCheckOutput.Failure($"Invalid JSON response: {ex.Message}", statusCode: statusCode);
            }
        }

        public static string NormalizeWhitespace(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;

            var rawLines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            var sb = new StringBuilder();
            foreach (string rawLine in rawLines)
            {
                string collapsed = HorizontalWhitespaceRegex.Replace(rawLine, " ").Trim();
                if (!string.IsNullOrEmpty(collapsed))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(collapsed);
                }
            }
            return sb.ToString();
        }

        public static string ComputeSha256(string input)
        {
            byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input ?? string.Empty));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        public static string BuildItemKey(string title, string url)
        {
            string normTitle = NormalizeWhitespace(title);
            string normUrl = (url ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(normUrl) && !string.IsNullOrEmpty(normTitle))
            {
                return $"{normUrl}\n{normTitle}";
            }
            return !string.IsNullOrEmpty(normUrl) ? normUrl : normTitle;
        }

        private static string ExtractBlockAwareText(IElement root)
        {
            var sb = new StringBuilder();
            AppendElementText(root, sb, inPre: false);
            return sb.ToString();
        }

        private static void AppendElementText(INode node, StringBuilder sb, bool inPre)
        {
            if (node is IText textNode)
            {
                string raw = textNode.Text;
                if (string.IsNullOrEmpty(raw)) return;

                if (inPre)
                {
                    sb.Append(raw);
                    return;
                }

                string collapsed = AnyWhitespaceRegex.Replace(raw, " ");
                if (collapsed == " ")
                {
                    if (sb.Length > 0 && sb[^1] != ' ' && sb[^1] != '\n')
                    {
                        sb.Append(' ');
                    }
                    return;
                }

                if (collapsed.StartsWith(' ') && (sb.Length == 0 || sb[^1] == ' ' || sb[^1] == '\n'))
                {
                    collapsed = collapsed[1..];
                }
                sb.Append(collapsed);
                return;
            }

            if (node is not IElement element) return;

            string tag = element.TagName;
            if (tag.Equals("SCRIPT", StringComparison.OrdinalIgnoreCase) ||
                tag.Equals("STYLE", StringComparison.OrdinalIgnoreCase) ||
                tag.Equals("NOSCRIPT", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (tag.Equals("BR", StringComparison.OrdinalIgnoreCase))
            {
                AppendNewLine(sb);
                return;
            }

            bool isBlock = BlockTagNames.Contains(tag);
            bool isCell = tag.Equals("TD", StringComparison.OrdinalIgnoreCase) ||
                          tag.Equals("TH", StringComparison.OrdinalIgnoreCase);

            if (isBlock) AppendNewLine(sb);
            else if (isCell && sb.Length > 0 && sb[^1] != ' ' && sb[^1] != '\n') sb.Append(' ');

            bool childPre = inPre || tag.Equals("PRE", StringComparison.OrdinalIgnoreCase);
            foreach (var child in element.ChildNodes)
            {
                AppendElementText(child, sb, childPre);
            }

            if (isBlock) AppendNewLine(sb);
            else if (isCell && sb.Length > 0 && sb[^1] != ' ' && sb[^1] != '\n') sb.Append(' ');
        }

        private static void AppendNewLine(StringBuilder sb)
        {
            while (sb.Length > 0 && sb[^1] == ' ')
            {
                sb.Length--;
            }
            if (sb.Length > 0 && sb[^1] != '\n')
            {
                sb.Append('\n');
            }
        }

        private static void StripNoiseNodes(IElement root)
        {
            foreach (var noise in root.QuerySelectorAll("script, style, noscript").ToList())
            {
                noise.Remove();
            }

            var comments = root.Descendants<IComment>().ToList();
            foreach (var comment in comments)
            {
                comment.RemoveFromParent();
            }
        }

        private static List<SiteItem> ExtractHtmlItems(List<IElement> scopedElements, Uri? baseUri)
        {
            var rawItems = new List<SiteItem>();

            IEnumerable<IElement> candidates;
            if (scopedElements.Count > 1)
            {
                candidates = scopedElements;
            }
            else
            {
                var single = scopedElements[0];
                var links = single.QuerySelectorAll("a[href]").ToList();
                var listItems = single.QuerySelectorAll("li").ToList();
                if (links.Count > 1)
                {
                    candidates = links;
                }
                else if (listItems.Count > 1)
                {
                    candidates = listItems;
                }
                else
                {
                    candidates = scopedElements;
                }
            }

            foreach (var element in candidates)
            {
                string title = NormalizeWhitespace(element.TextContent);
                string? rawHref = element.TagName.Equals("A", StringComparison.OrdinalIgnoreCase)
                    ? element.GetAttribute("href")
                    : element.QuerySelector("a[href]")?.GetAttribute("href");

                string resolvedUrl = ResolveHref(rawHref, baseUri);
                if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(resolvedUrl))
                {
                    continue;
                }

                if (string.IsNullOrEmpty(title))
                {
                    title = resolvedUrl;
                }

                rawItems.Add(new SiteItem
                {
                    Key = BuildItemKey(title, resolvedUrl),
                    Title = title,
                    Url = resolvedUrl
                });
            }

            return DeduplicateItems(rawItems);
        }

        private static string ResolveHref(string? href, Uri? baseUri)
        {
            if (string.IsNullOrWhiteSpace(href)) return string.Empty;
            string trimmed = href.Trim();
            if (trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) return string.Empty;

            if (baseUri != null && Uri.TryCreate(baseUri, trimmed, out var absolute))
            {
                return absolute.ToString();
            }
            return trimmed;
        }

        private static List<SiteItem> ExtractJsonItems(JsonElement target)
        {
            JsonElement? arrayElement = null;

            if (target.ValueKind == JsonValueKind.Array)
            {
                arrayElement = target;
            }
            else if (target.ValueKind == JsonValueKind.Object)
            {
                foreach (string key in PreferredArrayKeys)
                {
                    if (TryGetPropertyCaseInsensitive(target, key, out var prop) && prop.ValueKind == JsonValueKind.Array)
                    {
                        arrayElement = prop;
                        break;
                    }
                }

                if (arrayElement == null)
                {
                    foreach (var prop in target.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0)
                        {
                            arrayElement = prop.Value;
                            break;
                        }
                    }
                }
            }

            if (arrayElement == null || arrayElement.Value.ValueKind != JsonValueKind.Array)
            {
                return new List<SiteItem>();
            }

            var items = new List<SiteItem>();
            foreach (var elem in arrayElement.Value.EnumerateArray())
            {
                if (elem.ValueKind == JsonValueKind.Object)
                {
                    string title = ExtractBestPropertyString(elem, PreferredTitleKeys);
                    string url = ExtractBestPropertyString(elem, PreferredUrlKeys);
                    if (string.IsNullOrWhiteSpace(title))
                    {
                        title = elem.GetRawText();
                        if (title.Length > 140) title = title[..140] + "...";
                    }
                    items.Add(new SiteItem
                    {
                        Key = BuildItemKey(title, url),
                        Title = NormalizeWhitespace(title),
                        Url = url.Trim()
                    });
                }
                else if (elem.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                {
                    string val = NormalizeWhitespace(elem.ToString());
                    if (!string.IsNullOrEmpty(val))
                    {
                        items.Add(new SiteItem
                        {
                            Key = val,
                            Title = val,
                            Url = string.Empty
                        });
                    }
                }
            }

            return DeduplicateItems(items);
        }

        private static bool TryResolveJsonPath(JsonElement root, string path, out JsonElement resolved)
        {
            resolved = root;
            string clean = path.Trim();
            if (clean.StartsWith("$.", StringComparison.Ordinal)) clean = clean[2..];
            else if (clean.StartsWith("$", StringComparison.Ordinal)) clean = clean[1..];
            if (string.IsNullOrEmpty(clean)) return true;

            foreach (string segment in clean.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                var match = JsonIndexSegmentRegex.Match(segment);
                if (match.Success)
                {
                    string propName = match.Groups[1].Value;
                    int index = int.Parse(match.Groups[2].Value);
                    if (resolved.ValueKind != JsonValueKind.Object ||
                        !TryGetPropertyCaseInsensitive(resolved, propName, out var arr) ||
                        arr.ValueKind != JsonValueKind.Array ||
                        index < 0 || index >= arr.GetArrayLength())
                    {
                        return false;
                    }
                    resolved = arr[index];
                }
                else
                {
                    if (resolved.ValueKind != JsonValueKind.Object ||
                        !TryGetPropertyCaseInsensitive(resolved, segment, out resolved))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
        {
            if (obj.TryGetProperty(name, out value)) return true;
            foreach (var prop in obj.EnumerateObject())
            {
                if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        private static string ExtractBestPropertyString(JsonElement obj, string[] candidateKeys)
        {
            foreach (string key in candidateKeys)
            {
                if (TryGetPropertyCaseInsensitive(obj, key, out var val))
                {
                    if (val.ValueKind == JsonValueKind.String)
                    {
                        string s = val.GetString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(s)) return s;
                    }
                    else if (val.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    {
                        return val.ToString();
                    }
                }
            }
            return string.Empty;
        }

        private static List<SiteItem> DeduplicateItems(IEnumerable<SiteItem> items)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deduped = new List<SiteItem>();
            foreach (var item in items)
            {
                string key = string.IsNullOrWhiteSpace(item.Key)
                    ? BuildItemKey(item.Title, item.Url)
                    : item.Key;
                if (string.IsNullOrWhiteSpace(key)) continue;

                if (seen.Add(key))
                {
                    deduped.Add(new SiteItem
                    {
                        Key = key,
                        Title = item.Title,
                        Url = item.Url
                    });
                }
            }
            return deduped;
        }

        private static string FormatItemsText(List<SiteItem> items)
        {
            var sb = new StringBuilder();
            foreach (var item in items)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append("- ").Append(item.Title);
                if (!string.IsNullOrWhiteSpace(item.Url))
                {
                    sb.Append(" (").Append(item.Url).Append(')');
                }
            }
            return sb.ToString();
        }
    }
}
