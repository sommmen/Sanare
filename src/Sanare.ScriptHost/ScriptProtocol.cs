using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sanare.ScriptHost;

/// <summary>What the host was asked to run, sent as one JSON document on its standard input.</summary>
/// <param name="Endpoint">The DevTools HTTP endpoint of the browser to attach to; <see langword="null"/> when <paramref name="Firefox"/> is set.</param>
/// <param name="Url">The page the script extracts from.</param>
/// <param name="Script">The script source.</param>
/// <param name="TimeoutMilliseconds">How long the whole run, including attaching to or launching the browser, may take.</param>
/// <param name="Firefox">A Firefox to launch for this run, for browsers Playwright cannot attach to.</param>
/// <param name="InspectNavigation">Whether to read the last navigation's response headers and the page's title and text once the run ends.</param>
/// <param name="PaceNavigations">Whether the host paces every page navigation through the application's gate, for a browser that cannot be throttled from outside.</param>
/// <param name="Inputs">The values the script reads from <see cref="ScriptGlobals.Inputs"/>, a JSON object.</param>
/// <param name="Files">The files the script may attach to file inputs by name; bytes only, never a host path.</param>
/// <param name="CaptureHtml">Whether to return the page's DOM once the run ends, so the application can keep it as a fixture; ignored for a fixture run.</param>
/// <param name="Fixture">A recorded page to replay offline: the host answers it from memory and aborts every other request, and never paces or calls the application's gate.</param>
internal sealed record ScriptRequest(
    string? Endpoint,
    string Url,
    string Script,
    int TimeoutMilliseconds,
    FirefoxLaunch? Firefox = null,
    bool InspectNavigation = false,
    bool PaceNavigations = false,
    JsonElement? Inputs = null,
    IReadOnlyList<ScriptFilePayload>? Files = null,
    FixturePayload? Fixture = null,
    bool CaptureHtml = false);

/// <summary>A file handed to the script, held in memory.</summary>
/// <param name="Name">The name the script attaches it by.</param>
/// <param name="FileName">The file name the page sees.</param>
/// <param name="MimeType">The MIME type the page sees.</param>
/// <param name="Content">The file bytes.</param>
internal sealed record ScriptFilePayload(string Name, string FileName, string MimeType, byte[] Content);

/// <summary>A recorded page and its captured same-origin responses, answered from memory in place of the network.</summary>
/// <param name="Url">The URL the page was recorded at, which the script's navigation to it is answered for.</param>
/// <param name="Html">The page's HTML.</param>
/// <param name="Responses">Captured GET responses of the same origin, answered by exact URL.</param>
internal sealed record FixturePayload(string Url, string Html, IReadOnlyList<FixtureResponsePayload>? Responses = null);

/// <summary>One captured response of a <see cref="FixturePayload"/>.</summary>
/// <param name="Url">The exact URL, query included.</param>
/// <param name="ContentType">The <c>Content-Type</c> to answer with.</param>
/// <param name="Status">The status to answer with.</param>
/// <param name="Body">The body bytes, serialized as base64.</param>
internal sealed record FixtureResponsePayload(string Url, string ContentType, int Status, byte[] Body);

/// <summary>How to start a Firefox-based browser through Playwright's Firefox launcher.</summary>
/// <param name="ExecutablePath">The browser executable.</param>
/// <param name="Headless">Whether to run without a window.</param>
/// <param name="Env">Environment variables for the browser, added to the host's own.</param>
/// <param name="Prefs">Firefox preferences to set.</param>
/// <param name="GateUrl">
/// The rate-limit gate's address; the run waits until the browser's rate-limit extension acknowledges a handshake there,
/// so the script's first navigation cannot beat the extension.
/// </param>
internal sealed record FirefoxLaunch(
    string ExecutablePath,
    bool Headless,
    IReadOnlyDictionary<string, string> Env,
    IReadOnlyDictionary<string, JsonElement> Prefs,
    string GateUrl);

/// <summary>Why a run produced no output.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<HostFailure>))]
internal enum HostFailure
{
    Compilation,
    Runtime,
    Timeout,
}

/// <summary>
/// How a run ended, written as one JSON line after <see cref="ScriptProtocol.ResultMarker"/> on the host's standard output.
/// </summary>
/// <param name="Output">The script's return value, when it ran to the end.</param>
/// <param name="Failure">Why there is no output, otherwise <see langword="null"/>.</param>
/// <param name="Message">A description of the failure.</param>
/// <param name="NavigationStatus">The status of the last main-frame navigation response the page saw, if any.</param>
/// <param name="NavigationUrl">The URL that status belongs to.</param>
/// <param name="NavigationHeaders">The response headers of that navigation, when the request asked to inspect it.</param>
/// <param name="PageTitle">The page's title when the run ended, when the request asked to inspect the navigation.</param>
/// <param name="PageText">The first <see cref="ScriptProtocol.PageTextLimit"/> characters of the page's visible text when the run ended, when the request asked to inspect the navigation.</param>
/// <param name="AbortedRequests">How many browser requests a fixture run refused; zero for a live run.</param>
/// <param name="PageHtml">The page's DOM when the run ended, when the request asked for it and it is within <see cref="ScriptProtocol.PageHtmlLimit"/> characters.</param>
/// <param name="OfflineBlocked">Whether a fixture run tried to leave the fixture: a navigation elsewhere or an <c>Http</c> call, even one the script caught.</param>
internal sealed record ScriptResponse(
    string? Output,
    HostFailure? Failure,
    string? Message,
    int? NavigationStatus,
    string? NavigationUrl,
    IReadOnlyDictionary<string, string>? NavigationHeaders = null,
    string? PageTitle = null,
    string? PageText = null,
    int AbortedRequests = 0,
    bool OfflineBlocked = false,
    string? PageHtml = null);

/// <summary>
/// A script's HTTP call asking the host application for a decision, written as one JSON line after
/// <see cref="ScriptProtocol.HttpMarker"/> on the host's standard output; the application answers with an <see cref="HttpReply"/> line on standard input.
/// </summary>
/// <param name="Id">Matches the reply to the message.</param>
/// <param name="Kind"><see cref="Admit"/> before the request is sent, <see cref="Report"/> once the response is in.</param>
/// <param name="Url">The URL requested.</param>
/// <param name="Status">The response status of a report.</param>
/// <param name="Headers">The response headers of a report.</param>
/// <param name="Text">The first <see cref="ScriptProtocol.PageTextLimit"/> characters of the response body of a report.</param>
internal sealed record HttpMessage(
    int Id,
    string Kind,
    string Url,
    int? Status = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? Text = null)
{
    public const string Admit = "admit";

    public const string Report = "report";
}

/// <summary>The application's decision on an <see cref="HttpMessage"/>.</summary>
/// <param name="Id">The <see cref="HttpMessage.Id"/> answered.</param>
/// <param name="Blocked">Why the call must stop, or <see langword="null"/> to go on.</param>
internal sealed record HttpReply(int Id, string? Blocked);

internal static class ScriptProtocol
{
    public const string ResultMarker = "SANARE-SCRIPT-RESULT:";

    public const string HttpMarker = "SANARE-HTTP:";

    public const int PageTextLimit = 4000;

    public const int PageHtmlLimit = 8 * 1024 * 1024;

    public const string OfflineMessage = "blocked: no network in fixture mode";
}
