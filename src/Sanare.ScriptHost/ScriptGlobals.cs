using Microsoft.Playwright;

namespace Sanare.ScriptHost;

/// <summary>The globals an extraction script sees. Members are referenced directly, for example <c>Page.GotoAsync(Url)</c>.</summary>
public sealed class ScriptGlobals
{
    internal ScriptGlobals(IPage page, string url, CancellationToken cancellationToken, ScriptHttp http)
    {
        Page = page;
        Url = url;
        CancellationToken = cancellationToken;
        Http = http;
    }

    /// <summary>Gets the GET-JSON client: calls share the page's cookies and are paced like page loads.</summary>
    public ScriptHttp Http { get; }

    /// <summary>Gets a fresh Playwright page in the stealth browser. The script navigates it itself.</summary>
    public IPage Page { get; }

    /// <summary>Gets the URL to extract from.</summary>
    public string Url { get; }

    /// <summary>Gets a token that is cancelled when the run times out or is cancelled.</summary>
    public CancellationToken CancellationToken { get; }
}
