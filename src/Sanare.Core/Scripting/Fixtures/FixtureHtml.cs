using System.Text;

namespace Sanare.Core.Scripting;

/// <summary>Shrinks a page to what a script selects on: markup and text, without code, styling, embedded media or comments.</summary>
internal static class FixtureHtml
{
    internal const string TruncatedMarker = "<!-- sanare:truncated -->";

    private static readonly HashSet<string> DroppedWithContent = new(["script", "style", "noscript", "svg"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> DroppedVoid = new(["link", "meta"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Drops script, style, noscript and svg elements with their content, link and meta tags, comments, data: URIs and the style, on* and data-* attributes except data-test*.</summary>
    internal static string Trim(string html)
    {
        var output = new StringBuilder(html.Length);
        var index = 0;
        while (index < html.Length)
        {
            var start = html.IndexOf('<', index);
            if (start < 0)
            {
                output.Append(html, index, html.Length - index);
                break;
            }

            output.Append(html, index, start - index);
            index = start;

            if (string.CompareOrdinal(html, start, "<!--", 0, 4) == 0)
            {
                var end = html.IndexOf("-->", start + 4, StringComparison.Ordinal);
                index = end < 0 ? html.Length : end + 3;
                continue;
            }

            if (start + 1 >= html.Length || (html[start + 1] is not ('!' or '?' or '/') && !char.IsAsciiLetter(html[start + 1])))
            {
                output.Append('<');
                index = start + 1;
                continue;
            }

            if (html[start + 1] is '!' or '?' or '/')
            {
                var close = html.IndexOf('>', start);
                var stop = close < 0 ? html.Length : close + 1;
                output.Append(html, start, stop - start);
                index = stop;
                continue;
            }

            var tag = ParseTag(html, start);
            index = tag.End;

            if (DroppedVoid.Contains(tag.Name))
            {
                continue;
            }

            if (DroppedWithContent.Contains(tag.Name))
            {
                if (!(tag.SelfClosing && tag.Name.Equals("svg", StringComparison.OrdinalIgnoreCase)))
                {
                    index = SkipContent(html, tag);
                }

                continue;
            }

            output.Append('<').Append(tag.Name);
            foreach (var attribute in tag.Attributes.Where(attribute => !IsDropped(attribute)))
            {
                output.Append(' ').Append(attribute.Raw);
            }

            output.Append(tag.SelfClosing ? " />" : ">");
        }

        return output.ToString();
    }

    /// <summary>Cuts <paramref name="html"/> to at most <paramref name="maxBytes"/> UTF-8 bytes at a tag boundary and ends it with <see cref="TruncatedMarker"/>; a page within the limit is returned as is.</summary>
    internal static string Truncate(string html, int maxBytes, out bool truncated)
    {
        truncated = Encoding.UTF8.GetByteCount(html) > maxBytes;
        if (!truncated)
        {
            return html;
        }

        var budget = maxBytes - Encoding.UTF8.GetByteCount(TruncatedMarker);
        var bytes = 0;
        var end = 0;
        while (end < html.Length)
        {
            var width = char.IsHighSurrogate(html[end]) && end + 1 < html.Length && char.IsLowSurrogate(html[end + 1]) ? 2 : 1;
            var size = Encoding.UTF8.GetByteCount(html.AsSpan(end, width));
            if (bytes + size > budget)
            {
                break;
            }

            bytes += size;
            end += width;
        }

        var cut = end < html.Length && html[end] == '<' ? end : end > 0 ? html.LastIndexOf('<', end - 1) : -1;
        return string.Concat(html.AsSpan(0, cut > 0 ? cut : end), TruncatedMarker);
    }

    private static bool IsDropped(HtmlAttribute attribute)
    {
        var name = attribute.Name;
        if (name.Equals("style", StringComparison.OrdinalIgnoreCase)
            || (name.Length > 2 && name.StartsWith("on", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (name.StartsWith("data-", StringComparison.OrdinalIgnoreCase))
        {
            return !name.StartsWith("data-test", StringComparison.OrdinalIgnoreCase);
        }

        var value = attribute.Value.AsSpan().TrimStart();
        return value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || (name.EndsWith("srcset", StringComparison.OrdinalIgnoreCase) && attribute.Value.Contains("data:", StringComparison.OrdinalIgnoreCase));
    }

    private static int SkipContent(string html, HtmlTag tag)
    {
        if (!tag.Name.Equals("svg", StringComparison.OrdinalIgnoreCase))
        {
            var close = html.IndexOf($"</{tag.Name}", tag.End, StringComparison.OrdinalIgnoreCase);
            return close < 0 ? html.Length : EndOfTag(html, close);
        }

        // Inline svg may nest svg, so count the opening and closing tags.
        var depth = 1;
        var index = tag.End;
        while (index < html.Length)
        {
            var next = html.IndexOf('<', index);
            if (next < 0)
            {
                return html.Length;
            }

            if (string.Compare(html, next, "</svg", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
            {
                index = EndOfTag(html, next);
                if (--depth == 0)
                {
                    return index;
                }
            }
            else if (string.Compare(html, next, "<svg", 0, 4, StringComparison.OrdinalIgnoreCase) == 0 && next + 4 < html.Length && !char.IsAsciiLetterOrDigit(html[next + 4]))
            {
                var nested = ParseTag(html, next);
                index = nested.End;
                if (!nested.SelfClosing)
                {
                    depth++;
                }
            }
            else
            {
                index = next + 1;
            }
        }

        return html.Length;
    }

    private static int EndOfTag(string html, int from)
    {
        var close = html.IndexOf('>', from);
        return close < 0 ? html.Length : close + 1;
    }

    private static HtmlTag ParseTag(string html, int start)
    {
        var index = start + 1;
        while (index < html.Length && !char.IsWhiteSpace(html[index]) && html[index] is not ('/' or '>'))
        {
            index++;
        }

        var name = html[(start + 1)..index];
        List<HtmlAttribute> attributes = [];
        var selfClosing = false;
        while (index < html.Length)
        {
            if (char.IsWhiteSpace(html[index]))
            {
                index++;
            }
            else if (html[index] == '>')
            {
                index++;
                break;
            }
            else if (html[index] == '/')
            {
                selfClosing = index + 1 < html.Length && html[index + 1] == '>';
                index++;
            }
            else
            {
                var attributeStart = index;
                while (index < html.Length && !char.IsWhiteSpace(html[index]) && html[index] is not ('=' or '>' or '/'))
                {
                    index++;
                }

                var attributeName = html[attributeStart..index];
                var value = "";
                var afterName = index;
                while (afterName < html.Length && char.IsWhiteSpace(html[afterName]))
                {
                    afterName++;
                }

                if (afterName < html.Length && html[afterName] == '=')
                {
                    index = afterName + 1;
                    while (index < html.Length && char.IsWhiteSpace(html[index]))
                    {
                        index++;
                    }

                    var valueStart = index;
                    if (index < html.Length && html[index] is '"' or '\'')
                    {
                        var closeQuote = html.IndexOf(html[index], index + 1);
                        index = closeQuote < 0 ? html.Length : closeQuote + 1;
                        value = html[(valueStart + 1)..(closeQuote < 0 ? index : closeQuote)];
                    }
                    else
                    {
                        while (index < html.Length && !char.IsWhiteSpace(html[index]) && html[index] != '>')
                        {
                            index++;
                        }

                        value = html[valueStart..index];
                    }
                }

                attributes.Add(new HtmlAttribute(attributeName, value, html[attributeStart..index]));
            }
        }

        return new HtmlTag(name, attributes, selfClosing, index);
    }

    private readonly record struct HtmlAttribute(string Name, string Value, string Raw);

    private readonly record struct HtmlTag(string Name, List<HtmlAttribute> Attributes, bool SelfClosing, int End);
}
