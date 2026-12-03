using System.Text;
using System.Text.RegularExpressions;

namespace Sanare.Core.Scripting;

/// <summary>
/// Resolves the template a caller names for a page. A template containing <c>*</c> is a URL pattern over host and path
/// (<c>*</c> matches within one path segment, <c>**</c> across segments, scheme, port, query and fragment are ignored)
/// and must match the page; any other text is an opaque key the caller chose.
/// </summary>
internal static class ScriptTemplate
{
    /// <summary>Returns the normalized template key for <paramref name="url"/>, or <see langword="null"/> when no template is used.</summary>
    /// <exception cref="ArgumentException">The template is a pattern that does not match <paramref name="url"/>, or is empty.</exception>
    public static string? KeyFor(Uri url, string? template)
    {
        if (template is null)
        {
            return null;
        }

        var key = Normalize(template);
        if (key.Length == 0)
        {
            throw new ArgumentException("A template must not be empty.", nameof(template));
        }

        if (key.Contains('*', StringComparison.Ordinal) && !Matches(key, url))
        {
            throw new ArgumentException($"The template pattern '{template}' does not match {url}.", nameof(template));
        }

        return key;
    }

    internal static bool Matches(string pattern, Uri url)
    {
        var target = $"{url.Host}{url.AbsolutePath}".TrimEnd('/');
        return PatternRegex(pattern).IsMatch(target);
    }

    private static string Normalize(string template)
    {
        var key = template.Trim();
        var scheme = key.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            key = key[(scheme + 3)..];
        }

        // A plain key is opaque; only a URL or pattern has a port, query and fragment to ignore.
        if (scheme >= 0 || key.Contains('*', StringComparison.Ordinal))
        {
            var suffix = key.IndexOfAny(['?', '#']);
            if (suffix >= 0)
            {
                key = key[..suffix];
            }

            var authorityEnd = key.IndexOf('/', StringComparison.Ordinal);
            var authority = authorityEnd < 0 ? key : key[..authorityEnd];
            var port = authority.LastIndexOf(':');
            if (port >= 0 && authority.AsSpan(port + 1).IndexOfAnyExceptInRange('0', '9') < 0)
            {
                key = authority[..port] + (authorityEnd < 0 ? string.Empty : key[authorityEnd..]);
            }
        }

        return key.TrimEnd('/');
    }

    private static Regex PatternRegex(string pattern)
    {
        var expression = new StringBuilder("^");
        for (var index = 0; index < pattern.Length; index++)
        {
            if (pattern[index] != '*')
            {
                expression.Append(Regex.Escape(pattern[index].ToString()));
            }
            else if (index + 1 < pattern.Length && pattern[index + 1] == '*')
            {
                index++;
                expression.Append(".*");
            }
            else
            {
                expression.Append("[^/]*");
            }
        }

        // "tablets/**" also covers "tablets" itself, because the target has no trailing slash.
        expression.Append('$').Replace("/.*$", "(?:/.*)?$");
        return new Regex(expression.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}
