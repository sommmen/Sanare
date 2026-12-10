using Sanare.Core.Browser;
using Sanare.Core.Throttling;
using Sanare.ScriptHost;

namespace Sanare.Core.Scripting;

/// <summary>
/// Decides the HTTP calls a script makes through its <c>Http</c> global. The script host is a separate process and its
/// request API never passes through the browser's navigation interception, so every call is brokered here: it claims a
/// turn on the shared <see cref="HostRateLimiter"/> before it is sent, and its response is recorded there and judged by
/// the <see cref="IChallengeDetector"/> afterwards.
/// </summary>
internal sealed class ScriptHttpBroker(HostRateLimiter? limiter, IChallengeDetector? detector)
{
    private readonly Lock _gate = new();
    private string? _blocked;
    private Uri? _challengeUrl;
    private long? _challengeToken;

    /// <summary>Gets why a call was refused or answered with a block, or <see langword="null"/> when none was.</summary>
    public string? Blocked
    {
        get
        {
            lock (_gate)
            {
                return _blocked;
            }
        }
    }

    /// <summary>Gets the URL of the challenge page when the first block was a challenge, or <see langword="null"/> otherwise.</summary>
    public Uri? ChallengeUrl
    {
        get
        {
            lock (_gate)
            {
                return _challengeUrl;
            }
        }
    }

    /// <summary>Gets the token the limiter issued for the challenge behind <see cref="ChallengeUrl"/>, or <see langword="null"/> when there is none.</summary>
    public long? ChallengeToken
    {
        get
        {
            lock (_gate)
            {
                return _challengeToken;
            }
        }
    }

    public async Task<string?> HandleAsync(HttpMessage message, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(message.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            return $"'{message.Url}' is not an absolute http or https URL.";
        }

        return message.Kind switch
        {
            HttpMessage.Admit => await AdmitAsync(url, cancellationToken).ConfigureAwait(false),
            HttpMessage.Report when message.Status is { } status => Report(url, status, message.Headers, message.Text),
            _ => "The script host sent an unknown HTTP message.",
        };
    }

    private async Task<string?> AdmitAsync(Uri url, CancellationToken cancellationToken)
    {
        if (limiter is null)
        {
            return null;
        }

        return await NavigationGate.AdmitAsync(limiter, url, cancellationToken).ConfigureAwait(false) is { } cooldown
            ? Block($"{url.Host} is paused for another {NavigationGate.RetrySeconds(cooldown)} seconds because the site asked Sanare to slow down; try again later.")
            : null;
    }

    private string? Report(Uri url, int status, IReadOnlyDictionary<string, string>? headers, string? text)
    {
        var responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            responseHeaders[name] = value;
        }

        responseHeaders.TryGetValue("retry-after", out var retryAfter);
        limiter?.RecordResponse(url, status, retryAfter);
        if (HostRateLimiter.IsThrottleStatus(status))
        {
            return Block($"The site answered {status} for {url}; it is rate limiting or failing, so try again later.");
        }

        if (detector?.Detect(new NavigationSnapshot(url, status, responseHeaders, null, text)) is { } reason)
        {
            long? challengeToken = null;
            if (limiter is not null)
            {
                limiter.RecordChallengeWithToken(url, retryAfter, out var token);
                challengeToken = token;
            }

            return Block($"The site answered {status} for {url} but served a challenge page instead of content ({reason}); it is blocking requests, so try again later.", url, challengeToken);
        }

        return null;
    }

    private string Block(string reason, Uri? challengeUrl = null, long? challengeToken = null)
    {
        lock (_gate)
        {
            if (_blocked is null)
            {
                _blocked = reason;
                _challengeUrl = challengeUrl;
                _challengeToken = challengeToken;
            }
        }

        return reason;
    }
}
