namespace Sanare.Core.Scripting;

/// <summary>The health of every script in a <see cref="ScriptStore"/>, grouped by host; see <see cref="ScriptHealthStore.GetReport"/>.</summary>
/// <param name="Hosts">One entry per host, ordered by host name.</param>
public sealed record ScriptHealthReport(IReadOnlyList<HostHealthReport> Hosts)
{
    /// <summary>Gets how many scripts the report covers.</summary>
    public int ScriptCount => Hosts.Sum(host => host.Scripts.Count);

    /// <summary>Gets whether any script is <see cref="ScriptHealthStatus.Decayed"/>.</summary>
    public bool HasDecay => Hosts.Any(host => host.Decayed > 0);
}

/// <summary>The scripts of one host and how healthy they are.</summary>
/// <param name="Host">The host name.</param>
/// <param name="Scripts">The host's scripts, unhealthiest first.</param>
public sealed record HostHealthReport(string Host, IReadOnlyList<ScriptHealthEntry> Scripts)
{
    /// <summary>Gets how many scripts with recorded health are <see cref="ScriptHealthStatus.Healthy"/>.</summary>
    public int Healthy => Count(ScriptHealthStatus.Healthy);

    /// <summary>Gets how many scripts are <see cref="ScriptHealthStatus.Degraded"/>.</summary>
    public int Degraded => Count(ScriptHealthStatus.Degraded);

    /// <summary>Gets how many scripts are <see cref="ScriptHealthStatus.Decayed"/>.</summary>
    public int Decayed => Count(ScriptHealthStatus.Decayed);

    /// <summary>Gets how many scripts have no recorded health yet.</summary>
    public int NoHealthYet => Scripts.Count(script => script.Health is null);

    private int Count(ScriptHealthStatus status) => Scripts.Count(script => script.Status == status);
}

/// <summary>One script and its recorded health.</summary>
/// <param name="Script">The stored script.</param>
/// <param name="Health">Its health, or <see langword="null"/> when nothing has been recorded for it yet.</param>
public sealed record ScriptHealthEntry(StoredScriptInfo Script, ScriptHealth? Health)
{
    /// <summary>Gets the script's status, or <see langword="null"/> when it has no recorded health yet.</summary>
    public ScriptHealthStatus? Status => Health?.Status;
}
