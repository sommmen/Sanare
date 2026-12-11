using System.Text;
using Sanare.Core.Scripting;

namespace Sanare.Sample;

/// <summary>Renders a <see cref="ScriptHealthReport"/> as the text <c>store health</c> prints.</summary>
internal static class HealthReportText
{
    public static string Render(ScriptHealthReport report)
    {
        if (report.ScriptCount == 0)
        {
            return "0 scripts stored, nothing to report.";
        }

        var text = new StringBuilder();
        foreach (var host in report.Hosts)
        {
            text.AppendLine($"{host.Host}: {Counts(host)}");
            foreach (var entry in host.Scripts)
            {
                text.AppendLine($"  {Status(entry),-13} {entry.Script.Key} ({entry.Script.File})");
                foreach (var reason in entry.Health?.Reasons ?? [])
                {
                    text.AppendLine($"    {reason}");
                }
            }
        }

        var decayed = report.Hosts.Sum(host => host.Decayed);
        var degraded = report.Hosts.Sum(host => host.Degraded);
        text.Append($"{report.ScriptCount} script{(report.ScriptCount == 1 ? string.Empty : "s")} on {report.Hosts.Count} host{(report.Hosts.Count == 1 ? string.Empty : "s")}: {decayed} decayed, {degraded} degraded.");
        return text.ToString();
    }

    private static string Status(ScriptHealthEntry entry) => entry.Status?.ToString() ?? "No health yet";

    private static string Counts(HostHealthReport host) =>
        $"{host.Scripts.Count} script{(host.Scripts.Count == 1 ? string.Empty : "s")}, " +
        $"{host.Healthy} healthy, {host.Degraded} degraded, {host.Decayed} decayed, {host.NoHealthYet} no health yet";
}
