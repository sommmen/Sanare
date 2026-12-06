namespace Sanare.Core.Scripting;

/// <summary>
/// When <see cref="ScriptedExtractor"/> replaces a script through the agent, and how often. A script that fails hard (it does
/// not compile, returns invalid output, no data or an empty required field) is repaired at once within <see cref="MaxRewrites"/>
/// per <see cref="RewriteWindow"/>. A script that still returns data but has <see cref="ScriptHealthStatus.Decayed"/> is repaired on
/// the next extraction when <see cref="RepairOnDecay"/> is on, <see cref="RepairDelay"/> has passed since the decay was first seen and
/// <see cref="ShouldRepair"/> agrees, and it spends the same rewrite budget.
/// </summary>
public sealed class ScriptRepairPolicy
{
    /// <summary>
    /// Gets or sets how many times one script may be rewritten within <see cref="RewriteWindow"/> before a break is thrown
    /// as a <see cref="ScriptBrokenException"/> instead of calling the agent again, and a decay is left alone; <see langword="null"/> means no limit.
    /// A page that keeps changing, or a script that is wrong only some of the time, would otherwise cost a model call on every extraction.
    /// </summary>
    public int? MaxRewrites { get; set; } = 3;

    /// <summary>Gets or sets the period over which <see cref="MaxRewrites"/> counts rewrites of one script.</summary>
    public TimeSpan RewriteWindow { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Gets or sets whether a decayed script is rewritten. Turn it off to spend no model calls on decay; hard breaks are still repaired.</summary>
    public bool RepairOnDecay { get; set; } = true;

    /// <summary>
    /// Gets or sets how long a script may stay decayed before it is rewritten, for data that rarely goes stale, such as 60 days.
    /// Does not delay the repair of a hard break. Measured from when the decay was first seen on the health store's clock.
    /// </summary>
    public TimeSpan RepairDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Gets or sets a check that can veto a decay repair: it is given the script's health and returns <see langword="false"/> to leave the script alone. It never applies to a hard break.</summary>
    /// <remarks>An exception it throws is treated as <see langword="false"/>.</remarks>
    public Func<ScriptHealth, bool>? ShouldRepair { get; set; }
}
