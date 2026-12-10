namespace Sanare.Core.Throttling;

/// <summary>What <see cref="HostRateLimiter"/> has seen of one host, or of all hosts together, since it was created.</summary>
/// <param name="Requests">
/// The page loads admitted: every document request (top-level pages and frames) that claimed a turn, whoever made it, so
/// the loads an agent makes while it writes or repairs a script count as well. A load answered locally with a 429 because
/// the host was paused is not admitted and not counted. A script's <c>Http.GetJsonAsync</c> call claims a turn too and counts as one.
/// </param>
/// <param name="ThrottleResponses">How often each throttle status (429, 403 or a 5xx) was answered, by status code.</param>
/// <param name="Challenges">
/// The challenge or interstitial pages served with a non-throttle status that were reported through
/// <see cref="HostRateLimiter.RecordChallenge"/>.
/// </param>
/// <param name="Pauses">
/// The pauses applied to the host: blocks that pushed the pause further out. A block that fell inside a longer pause
/// already running is a block but not a new pause.
/// </param>
/// <param name="Retries">The retries reported through <see cref="HostRateLimiter.RecordRetry"/>.</param>
/// <param name="Escalations">
/// The challenged runs that were retried on the next browser backend, reported through <see cref="HostRateLimiter.RecordEscalation"/>.
/// Each also counts as a challenge.
/// </param>
public sealed record HostStatistics(
    int Requests,
    IReadOnlyDictionary<int, int> ThrottleResponses,
    int Challenges,
    int Pauses,
    int Retries,
    int Escalations = 0)
{
    /// <summary>Gets statistics with every count at zero.</summary>
    public static HostStatistics Empty { get; } = new(0, new Dictionary<int, int>(), 0, 0, 0, 0);

    /// <summary>Gets the throttle responses and the challenge pages together: every time the host blocked a request.</summary>
    public int Blocks => ThrottleResponses.Values.Sum() + Challenges;
}
