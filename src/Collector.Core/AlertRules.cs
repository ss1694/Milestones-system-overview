namespace Collector.Core;

/// <summary>Server counts per traffic-light health, shared by the dashboard and the server list.</summary>
public record HealthCounts(int Total, int Online, int Warning, int Offline);

/// <summary>An active problem in the latest snapshot.</summary>
/// <param name="Key">Stable key for the same problem across snapshots, used to work out "since when".</param>
public record Alert(
    string Key,
    string Severity,
    ItemKind Kind,
    string Id,
    string Name,
    string ManagementServerId,
    string? RecordingServerId,
    string Message,
    string? Metric = null,
    double? Value = null);

/// <summary>
/// Turns a snapshot into alerts: a server that is offline, or a server using a lot of CPU, RAM or disk.
/// Cameras are not alerted one by one (thousands would drown the list); they are counted on the dashboard.
/// </summary>
public static class AlertRules
{
    public const double WarningAt = 85;
    public const double CriticalAt = 95;

    public static List<Alert> Evaluate(Snapshot s)
    {
        var alerts = new List<Alert>();
        foreach (var m in s.ManagementServers)
            alerts.AddRange(ForServer(ItemKind.ManagementServer, m.Id, m.Name, m.Id, null, m.Online, m.Cpu, m.Ram, m.Disk));
        foreach (var r in s.RecordingServers)
            alerts.AddRange(ForServer(ItemKind.RecordingServer, r.Id, r.Name, r.ManagementServerId, r.Id, r.Online, r.Cpu, r.Ram, r.Disk));
        return alerts;
    }

    /// <summary>"online", "warning" or "offline": the traffic light for one server.</summary>
    public static string ServerHealth(bool online, double? cpu, double? ram, double? disk) =>
        !online ? "offline" : new[] { cpu, ram, disk }.Any(v => v >= WarningAt) ? "warning" : "online";

    /// <summary>Counts servers per <see cref="ServerHealth"/> value. Total includes servers with any other health (e.g. "pending").</summary>
    public static HealthCounts CountHealth(IEnumerable<string> healths)
    {
        var list = healths.ToList();
        return new(list.Count, list.Count(h => h == "online"), list.Count(h => h == "warning"), list.Count(h => h == "offline"));
    }

    static IEnumerable<Alert> ForServer(ItemKind kind, string id, string name, string mgmtId, string? recId,
        bool online, double? cpu, double? ram, double? disk)
    {
        if (!online)
        {
            yield return new Alert($"{id}|offline", "critical", kind, id, name, mgmtId, recId, "Server offline");
            yield break;
        }
        foreach (var (metric, value) in new[] { ("CPU", cpu), ("RAM", ram), ("Disk", disk) })
            if (value >= WarningAt)
                yield return new Alert($"{id}|{metric}", value >= CriticalAt ? "critical" : "warning", kind, id, name,
                    mgmtId, recId, $"High {metric} usage: {value:0}%", metric, value);
    }
}
