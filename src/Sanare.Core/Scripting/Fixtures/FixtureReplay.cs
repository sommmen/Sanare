using System.Text.Json;

namespace Sanare.Core.Scripting;

/// <summary>
/// A recorded page to run a script against with no network: the main navigation is answered from <see cref="Html"/> at
/// <see cref="Url"/>, so <c>Page.Url</c> and relative links resolve as they did when the page was recorded.
/// </summary>
/// <param name="Url">The absolute <c>http</c> or <c>https</c> URL the page was recorded at, which the script navigates to; a fragment is ignored when matching.</param>
/// <param name="Html">The page's HTML.</param>
/// <param name="Responses">
/// Captured GET responses of the same origin as <paramref name="Url"/> that the page may fetch, answered by exact URL, query included;
/// <see langword="null"/> for none. No request outside the page and these responses is answered.
/// </param>
public sealed record FixtureReplay(Uri Url, string Html, IReadOnlyList<FixtureResponse>? Responses = null)
{
    /// <summary>The most bytes a fixture's HTML and response bodies may hold together.</summary>
    public const int MaxTotalBytes = 20 * 1024 * 1024;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Url);
        ArgumentNullException.ThrowIfNull(Html);
        RequireHttp(Url, nameof(Url));
        var total = (long)System.Text.Encoding.UTF8.GetByteCount(Html);
        var seen = new HashSet<string>(StringComparer.Ordinal) { WithoutFragment(Url) };
        foreach (var response in Responses ?? [])
        {
            ArgumentNullException.ThrowIfNull(response);
            response.Validate();
            if (!SameOrigin(Url, response.Url))
            {
                throw new ArgumentException($"The response {response.Url} is not of the page's origin {Url.GetLeftPart(UriPartial.Authority)}; a fixture replays one origin.", nameof(Responses));
            }

            if (!seen.Add(WithoutFragment(response.Url)))
            {
                throw new ArgumentException($"The URL {response.Url} is listed twice or is the page itself; every fixture URL needs one answer.", nameof(Responses));
            }

            total += response.Body.Length;
        }

        if (total > MaxTotalBytes)
        {
            throw new ArgumentException($"The fixture holds {total} bytes; the limit is {MaxTotalBytes}.", nameof(Responses));
        }
    }

    internal static void RequireHttp(Uri url, string name)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException($"'{url}' is not an absolute http or https URL.", name);
        }
    }

    internal static string WithoutFragment(Uri url) => url.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.Fragment, UriFormat.UriEscaped);

    private static bool SameOrigin(Uri left, Uri right) =>
        string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase)
        && left.Port == right.Port;
}

/// <summary>A captured same-origin GET response a <see cref="FixtureReplay"/> answers with.</summary>
/// <param name="Url">The absolute <c>http</c> or <c>https</c> URL, query included, without a fragment.</param>
/// <param name="ContentType">The <c>Content-Type</c> to answer with, such as <c>application/json</c>.</param>
/// <param name="Body">The response body.</param>
/// <param name="Status">The status to answer with, 100 to 599; 200 by default. A redirect is not followed, the status and body are served as given.</param>
public sealed record FixtureResponse(Uri Url, string ContentType, byte[] Body, int Status = 200)
{
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Url);
        ArgumentNullException.ThrowIfNull(Body);
        FixtureReplay.RequireHttp(Url, nameof(Url));
        if (!string.IsNullOrEmpty(Url.Fragment))
        {
            throw new ArgumentException($"The response URL {Url} has a fragment, which no request carries.", nameof(Url));
        }

        if (string.IsNullOrWhiteSpace(ContentType) || ContentType.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("A response needs a content type on one line.", nameof(ContentType));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(Status, 100);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Status, 599);
    }
}

/// <summary>What a script returned on a <see cref="FixtureReplay"/>.</summary>
/// <param name="Data">The script's output, checked against the schema.</param>
/// <param name="AbortedRequests">How many other browser requests were refused, including subresources the recorded page asked for; zero when the page was self-contained.</param>
public sealed record FixtureRun(JsonElement Data, int AbortedRequests);
