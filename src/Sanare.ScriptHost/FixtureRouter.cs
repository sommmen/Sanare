using System.Text;
using Microsoft.Playwright;

namespace Sanare.ScriptHost;

/// <summary>How a request of a fixture run is answered: from memory, or refused.</summary>
/// <param name="Fulfil">Whether the request is answered; otherwise it is aborted.</param>
/// <param name="Status">The status to answer with.</param>
/// <param name="ContentType">The <c>Content-Type</c> to answer with.</param>
/// <param name="Body">The body to answer with.</param>
internal readonly record struct FixtureDecision(bool Fulfil, int Status = 0, string ContentType = "", byte[]? Body = null)
{
    public static FixtureDecision Abort => default;
}

/// <summary>A browser request as a fixture run sees it.</summary>
/// <param name="Url">The requested URL.</param>
/// <param name="Method">The HTTP method.</param>
/// <param name="IsNavigation">Whether the request is a navigation.</param>
/// <param name="IsMainFrame">Whether the request comes from the main frame.</param>
internal readonly record struct FixtureRequest(string Url, string Method, bool IsNavigation, bool IsMainFrame)
{
    public bool IsMainFrameNavigation => IsNavigation && IsMainFrame;
}

/// <summary>
/// Decides every browser request of a fixture run: the recorded page and its captured responses are answered from memory
/// and anything else is aborted and counted, so nothing reaches the network. A main-frame navigation that is aborted, or an
/// <c>Http</c> call, flags the run as blocked for good, because a script can catch the error that follows.
/// </summary>
internal sealed class FixtureRouter
{
    private const string HtmlContentType = "text/html; charset=utf-8";

    private readonly string _page;
    private readonly Dictionary<string, FixtureResponsePayload> _responses = new(StringComparer.Ordinal);
    private readonly string _html;
    private int _aborted;
    private volatile bool _blocked;

    public FixtureRouter(FixturePayload fixture)
    {
        _page = Normalize(fixture.Url) ?? throw new ArgumentException($"'{fixture.Url}' is not an absolute URL.", nameof(fixture));
        _html = fixture.Html;
        foreach (var response in fixture.Responses ?? [])
        {
            if (Normalize(response.Url) is { } url)
            {
                _responses[url] = response;
            }
        }
    }

    public int AbortedRequests => Volatile.Read(ref _aborted);

    public bool OfflineBlocked => _blocked;

    public FixtureDecision Decide(string url, string method, bool isNavigation, bool isMainFrame) =>
        Decide(new FixtureRequest(url, method, isNavigation, isMainFrame));

    public FixtureDecision Decide(FixtureRequest request)
    {
        if (TryAnswer(request, out var answer))
        {
            return answer;
        }

        Interlocked.Increment(ref _aborted);
        if (request.IsMainFrameNavigation)
        {
            _blocked = true;
        }

        return FixtureDecision.Abort;
    }

    private bool TryAnswer(FixtureRequest request, out FixtureDecision answer)
    {
        answer = default;
        if (Normalize(request.Url) is not { } normalized || !string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (request.IsNavigation && normalized == _page)
        {
            answer = new FixtureDecision(true, 200, HtmlContentType, Encoding.UTF8.GetBytes(_html));
            return true;
        }

        if (!request.IsMainFrameNavigation && _responses.TryGetValue(normalized, out var response))
        {
            answer = new FixtureDecision(true, response.Status, response.ContentType, response.Body);
            return true;
        }

        return false;
    }
    public void Block() => _blocked = true;

    public void CountAbort() => Interlocked.Increment(ref _aborted);

    public async Task RouteAsync(IRoute route)
    {
        try
        {
            var request = route.Request;
            var decision = Decide(new FixtureRequest(request.Url, request.Method, request.IsNavigationRequest, request.Frame.ParentFrame is null));
            if (decision.Fulfil)
            {
                await route.FulfillAsync(new RouteFulfillOptions { Status = decision.Status, ContentType = decision.ContentType, BodyBytes = decision.Body }).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception exception) when (exception is PlaywrightException or ObjectDisposedException or TaskCanceledException)
        {
            CountAbort();
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            CountAbort();
            Block();
        }

        await AbortQuietlyAsync(route).ConfigureAwait(false);
    }

    public async Task RouteWebSocketAsync(IWebSocketRoute route)
    {
        CountAbort();
        await IgnoreFailureAsync(() => route.CloseAsync()).ConfigureAwait(false);
    }

    // The page may be closing; a request must never be left held or continued to the network.
    private static Task AbortQuietlyAsync(IRoute route) => IgnoreFailureAsync(() => route.AbortAsync());

    private static async Task IgnoreFailureAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
        }
    }
    private static string? Normalize(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri.GetComponents(UriComponents.AbsoluteUri & ~UriComponents.Fragment, UriFormat.UriEscaped)
            : null;
}
