namespace Sanare.Core.Scripting;

/// <summary>Why an extraction script stopped producing data.</summary>
public enum ScriptFailure
{
    /// <summary>The script does not compile.</summary>
    Compilation,

    /// <summary>The script threw, for example because a selector no longer matches.</summary>
    Runtime,

    /// <summary>The script did not finish within its time limit.</summary>
    Timeout,

    /// <summary>The script returned something that is not JSON matching the schema.</summary>
    InvalidOutput,

    /// <summary>The script ran but every extracted value was empty, which usually means its selectors no longer match.</summary>
    NoData,

    /// <summary>The script still returns data but fills a field far less often than it used to; only ever the <see cref="ScriptedExtraction{T}.Breakage"/> of a repaired decay, never thrown.</summary>
    Decayed,

    /// <summary>
    /// The page answered 429, 403 or a 5xx error, or served a challenge page that an <see cref="Throttling.IChallengeDetector"/>
    /// recognised even with a 200, so the site is rate limiting or blocking; the script may well still work.
    /// </summary>
    Throttled,

    /// <summary>
    /// A field the schema lists in <c>required</c> came back <c>null</c>, blank or as an empty array, so the record is
    /// incomplete and the page has probably changed.
    /// </summary>
    RequiredFieldEmpty,

    /// <summary>The script ran, but the consumer rejected its data and reported it with <see cref="ScriptedExtractor.ReportRejected(System.Uri, System.Text.Json.JsonElement, string?, string)"/>; only ever the <see cref="ScriptedExtraction{T}.Breakage"/> of a repaired script, never thrown.</summary>
    Rejected,

    /// <summary>
    /// A script run on a <see cref="FixtureReplay"/> tried to leave the recorded page: it navigated elsewhere or called <c>Http</c>,
    /// which is refused in fixture mode even when the script caught the error. The script is not broken by the site; it needs the network.
    /// </summary>
    FixtureNetworkBlocked,
}

/// <summary>Thrown when an extraction script no longer produces data for its schema.</summary>
public sealed class ScriptBrokenException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ScriptBrokenException"/> class.</summary>
    public ScriptBrokenException(ScriptFailure failure, string message, Exception? innerException = null, Uri? challengeUrl = null, long? challengeToken = null, int? abortedRequests = null)
        : base(message, innerException)
    {
        Failure = failure;
        ChallengeUrl = challengeUrl;
        ChallengeToken = challengeToken;
        AbortedRequests = abortedRequests;
    }

    /// <summary>The start of the message of a <see cref="ScriptFailure.FixtureNetworkBlocked"/> failure.</summary>
    public const string FixtureNetworkBlockedMessage = Sanare.ScriptHost.ScriptProtocol.OfflineMessage;

    /// <summary>Gets why the script stopped producing data.</summary>
    public ScriptFailure Failure { get; }

    /// <summary>
    /// Gets the URL of the challenge or interstitial page an <see cref="Throttling.IChallengeDetector"/> recognised behind a
    /// <see cref="ScriptFailure.Throttled"/> failure, which a stealthier browser backend may get past; <see langword="null"/> for
    /// any other failure, including a plain 429 or 5xx status, which another browser would meet as well.
    /// </summary>
    public Uri? ChallengeUrl { get; }

    /// <summary>
    /// Gets the token <see cref="Throttling.HostRateLimiter.RecordChallengeWithToken"/> returned for the challenge behind
    /// <see cref="ChallengeUrl"/>, which ties an escalation to that challenge; <see langword="null"/> when no limiter recorded it.
    /// </summary>
    public long? ChallengeToken { get; }

    /// <summary>Gets how many browser requests a run on a <see cref="FixtureReplay"/> refused before it failed; <see langword="null"/> for a live run.</summary>
    public int? AbortedRequests { get; }

    internal string? PageHtml { get; set; }

    /// <summary>Gets a value indicating whether the failure was a challenge page; see <see cref="ChallengeUrl"/>.</summary>
    public bool Challenged => ChallengeUrl is not null;
}
