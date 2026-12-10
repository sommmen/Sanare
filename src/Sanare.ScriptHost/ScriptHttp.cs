using System.Text;
using System.Text.Json;

namespace Sanare.ScriptHost;

/// <summary>The answer to <see cref="ScriptHttp.GetJsonAsync"/>.</summary>
/// <param name="Status">The HTTP status code.</param>
/// <param name="Body">The parsed JSON body; undefined when a non-2xx answer carried no JSON.</param>
public sealed record HttpJson(int Status, JsonElement Body);

/// <summary>
/// The only way a script makes HTTP calls: GET requests that return JSON, sent through the browser context's request
/// API so its cookies apply, and paced and judged by the host application's rate limiter like page loads.
/// </summary>
public sealed class ScriptHttp
{
    /// <summary>The largest response body, in bytes, a call accepts.</summary>
    public const int MaxBodyBytes = 2 * 1024 * 1024;

    private const int MaxRedirects = 5;

    private readonly HttpFetcher _fetch;
    private readonly IHttpGate _gate;
    private readonly CancellationToken _cancellationToken;

    internal ScriptHttp(HttpFetcher fetch, IHttpGate gate, CancellationToken cancellationToken)
    {
        _fetch = fetch;
        _gate = gate;
        _cancellationToken = cancellationToken;
    }

    /// <summary>
    /// Sends a GET request to <paramref name="url"/> and returns the status and the parsed JSON body. Redirects are
    /// followed, each hop paced on its own host. The call fails when the host is rate limiting or serving a challenge page.
    /// </summary>
    /// <param name="url">An absolute <c>http</c> or <c>https</c> URL.</param>
    public async Task<HttpJson> GetJsonAsync(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var current = Parse(url);
        for (var redirects = 0; ; redirects++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (await _gate.AdmitAsync(current, _cancellationToken).ConfigureAwait(false) is { } refused)
            {
                throw new InvalidOperationException(refused);
            }

            var fetched = await _fetch(current, _cancellationToken).WaitAsync(_cancellationToken).ConfigureAwait(false);
            var oversized = fetched.Body.Length > MaxBodyBytes;
            var text = Encoding.UTF8.GetString(fetched.Body, 0, oversized ? Math.Min(fetched.Body.Length, ScriptProtocol.PageTextLimit * 4) : fetched.Body.Length);
            var blocked = await _gate.ReportAsync(current, fetched.Status, fetched.Headers, Truncate(text), _cancellationToken).ConfigureAwait(false);
            if (blocked is not null)
            {
                throw new InvalidOperationException(blocked);
            }

            if (oversized)
            {
                throw new InvalidOperationException($"The response from {current} is larger than {MaxBodyBytes} bytes.");
            }

            if (fetched.Status is 301 or 302 or 303 or 307 or 308 && fetched.Headers.TryGetValue("location", out var location))
            {
                current = redirects < MaxRedirects
                    ? Parse(new Uri(current, location).AbsoluteUri)
                    : throw new InvalidOperationException($"More than {MaxRedirects} redirects from {url}.");
                continue;
            }

            return new HttpJson(fetched.Status, Body(current, fetched.Status, text));
        }
    }

    private static Uri Parse(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri
            : throw new ArgumentException($"'{url}' is not an absolute http or https URL.", nameof(url));

    private static JsonElement Body(Uri url, int status, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            return status is >= 200 and < 300
                ? throw new InvalidOperationException($"The {status} response from {url} is not JSON: {exception.Message}", exception)
                : default;
        }
    }

    private static string Truncate(string text)
    {
        var length = ScriptProtocol.PageTextLimit;
        return text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    }
}

/// <summary>One response as the request API returned it, without following redirects.</summary>
internal sealed record HttpFetch(int Status, IReadOnlyDictionary<string, string> Headers, byte[] Body);

internal delegate Task<HttpFetch> HttpFetcher(Uri url, CancellationToken cancellationToken);

/// <summary>
/// The host application's say over every script HTTP call: it admits a request (waiting for the host's turn) and
/// judges the response, which pauses the host for every surface when it is a block.
/// </summary>
internal interface IHttpGate
{
    /// <summary>Returns <see langword="null"/> when the request may be sent, otherwise why it must not be.</summary>
    Task<string?> AdmitAsync(Uri url, CancellationToken cancellationToken);

    /// <summary>Returns <see langword="null"/> when the response is content, otherwise why it is a block.</summary>
    Task<string?> ReportAsync(Uri url, int status, IReadOnlyDictionary<string, string> headers, string text, CancellationToken cancellationToken);
}
