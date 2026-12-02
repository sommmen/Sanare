namespace Sanare.Core.Tests.Integration;

/// <summary>
/// Tests that launch CloakBrowser. They run one at a time because the free CloakBrowser key allows a single
/// browser session.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CloakBrowserCollection
{
    public const string Name = "CloakBrowser";
}
