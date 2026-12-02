namespace Sanare.Core.Tests.Integration.Throttling;

/// <summary>Throttle tests assert on request timing, so they run one at a time to keep the machine quiet.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ChromiumCollection
{
    public const string Name = "Chromium";
}
