using System.Text.RegularExpressions;

namespace Sanare.Core.Throttling;

/// <summary>
/// Recognises the usual bot-check pages by their wording and by the <c>cf-mitigated</c> header: a title such as
/// "Just a moment..." or "Access Denied", or a short page that asks to verify you are human.
/// </summary>
/// <remarks>
/// The wording is only trusted in a title or in a short body. A long page that merely mentions a captcha is real content.
/// Write your own <see cref="IChallengeDetector"/> for a site with a different interstitial.
/// </remarks>
public sealed partial class TextChallengeDetector : IChallengeDetector
{
    /// <summary>The longest page text, in characters, in which challenge wording still counts as a challenge page.</summary>
    public const int MaxChallengeTextLength = 2000;

    /// <summary>Gets a shared instance.</summary>
    public static TextChallengeDetector Default { get; } = new();

    /// <inheritdoc />
    public string? Detect(NavigationSnapshot navigation)
    {
        ArgumentNullException.ThrowIfNull(navigation);

        if (navigation.Headers.TryGetValue("cf-mitigated", out var mitigated) && !string.IsNullOrWhiteSpace(mitigated))
        {
            return $"the response carries cf-mitigated: {mitigated.Trim()}";
        }

        if (!string.IsNullOrWhiteSpace(navigation.Title) && TitleWording().Match(navigation.Title) is { Success: true } inTitle)
        {
            return $"the page title says '{inTitle.Value}'";
        }

        if (navigation.Text is { Length: > 0 and <= MaxChallengeTextLength } text && BodyWording().Match(text) is { Success: true } inText)
        {
            return $"the short page says '{inText.Value}'";
        }

        return null;
    }

    [GeneratedRegex(@"access denied|just a moment|attention required|captcha|are you a (robot|human)|pardon our interruption|request (unsuccessful|blocked)|verify you are|rate limited|toegang geweigerd", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TitleWording();

    // The bare "captcha" and "rate limited" are left out: a short login, contact or API docs page legitimately uses them.
    [GeneratedRegex(@"access denied|just a moment|attention required|are you a (robot|human)|pardon our interruption|request (unsuccessful|blocked)|verify you are|toegang geweigerd", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BodyWording();
}
