namespace Sanare.Core.Throttling;

/// <summary>Recognises a challenge or interstitial page that a site serves instead of the requested content.</summary>
/// <remarks>
/// Sites often answer a bot check with a 200, so the status alone does not show the block. A detector sees the main
/// navigation of a script run once the script has ended; <see cref="Scripting.PlaywrightScriptRunner"/> then pauses the host
/// like a 429 and reports <see cref="Scripting.ScriptFailure.Throttled"/> instead of a changed page.
/// </remarks>
public interface IChallengeDetector
{
    /// <summary>Returns why <paramref name="navigation"/> is a challenge page, or <see langword="null"/> when it is real content.</summary>
    string? Detect(NavigationSnapshot navigation);
}

/// <summary>What a script's last main-frame navigation left behind: the response and the start of the page.</summary>
/// <param name="Url">The URL the response belongs to.</param>
/// <param name="Status">The HTTP status.</param>
/// <param name="Headers">The response headers, compared without regard to case.</param>
/// <param name="Title">The page's title when the script ended, if it could be read.</param>
/// <param name="Text">
/// The visible text of the page when the script ended, cut to its first characters, if it could be read.
/// </param>
public sealed record NavigationSnapshot(
    Uri Url,
    int Status,
    IReadOnlyDictionary<string, string> Headers,
    string? Title,
    string? Text);
