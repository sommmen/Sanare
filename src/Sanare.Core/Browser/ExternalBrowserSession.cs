namespace Sanare.Core.Browser;

/// <summary>
/// A browser Sanare did not start, such as Lightpanda served from WSL, a SeleniumBase CDP-mode Chrome, or any other
/// browser with a CDP or WebDriver BiDi endpoint. Disposing it leaves the browser running.
/// </summary>
public sealed class ExternalBrowserSession : IBrowserSession
{
    /// <summary>The environment variable holding the endpoint <see cref="FromEnvironment"/> attaches to.</summary>
    public const string EndpointVariable = "SANARE_BROWSER_ENDPOINT";

    /// <summary>Initializes a new instance of the <see cref="ExternalBrowserSession"/> class.</summary>
    /// <param name="endpoint">
    /// An <c>http://</c> DevTools endpoint or a bare port for CDP, or a <c>ws://</c> URL; <c>ws://</c> URLs with a
    /// <c>devtools</c> query (Firefox) are treated as WebDriver BiDi, other <c>ws://</c> URLs as CDP.
    /// </param>
    public ExternalBrowserSession(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        Endpoint = endpoint;
        Protocol = endpoint.Scheme is "ws" or "wss" && endpoint.Query.Contains("devtools=", StringComparison.Ordinal)
            ? BrowserProtocol.WebDriverBiDi
            : BrowserProtocol.Cdp;
    }

    /// <inheritdoc />
    public BrowserProtocol Protocol { get; }

    /// <inheritdoc />
    public Uri Endpoint { get; }

    /// <summary>Creates a session for the endpoint in <c>SANARE_BROWSER_ENDPOINT</c>.</summary>
    /// <exception cref="InvalidOperationException">The variable is unset or not a valid endpoint.</exception>
    public static ExternalBrowserSession FromEnvironment() =>
        new(ParseEndpoint(Environment.GetEnvironmentVariable(EndpointVariable))
            ?? throw new InvalidOperationException($"{EndpointVariable} must hold a port or an http(s)/ws(s) URL."));

    /// <summary>Leaves the external browser running.</summary>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    internal static Uri? ParseEndpoint(string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (int.TryParse(value, out var port))
        {
            return port is > 0 and <= 65535 ? DevTools.Endpoint(port) : null;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "ws" or "wss" ? uri : null;
    }
}
