using System.Text.Json;
using Microsoft.Playwright;

namespace Sanare.ScriptHost;

/// <summary>The globals an extraction script sees. Members are referenced directly, for example <c>Page.GotoAsync(Url)</c>.</summary>
public sealed class ScriptGlobals
{
    internal ScriptGlobals(IPage page, string url, CancellationToken cancellationToken, ScriptHttp http, JsonElement inputs, ScriptFiles files)
    {
        Inputs = inputs;
        Files = files;
        Page = page;
        Url = url;
        CancellationToken = cancellationToken;
        Http = http;
    }

    /// <summary>Gets the GET-JSON client: calls share the page's cookies and are paced like page loads.</summary>
    public ScriptHttp Http { get; }

    /// <summary>Gets a fresh Playwright page in the stealth browser. The script navigates it itself.</summary>
    public IPage Page { get; }

    // ReSharper disable UnusedAutoPropertyAccessor.Global - read only by the compiled extraction scripts
    /// <summary>Gets the values the caller passed with the extraction, a JSON object; <c>{}</c> without inputs.</summary>
    public JsonElement Inputs { get; }

    /// <summary>Gets the caller's files, which the script attaches to file inputs by name.</summary>
    public ScriptFiles Files { get; }
    // ReSharper restore UnusedAutoPropertyAccessor.Global

    /// <summary>Gets the URL to extract from.</summary>
    public string Url { get; }

    /// <summary>Gets a token that is cancelled when the run times out or is cancelled.</summary>
    public CancellationToken CancellationToken { get; }
}
