using Collector.Core;

namespace Dashboard;

public record ServerView(
    string Id, string Name, string Kind, string? ManagementServerId, string? ManagementServerName,
    bool Online, string Health, string? Version, string? DevicePack, string? LegacyPack,
    string? HostName, string? IpAddress, string? WindowsVersion, DateTimeOffset? BootTime, double? UptimeSeconds,
    double? Cpu, double? Ram, double? Disk, int RecordingServers, int Cameras, int CamerasOnline, int CamerasUnstable, int CamerasOffline,
    bool Pending = false, string? Address = null, DateTimeOffset? LastSeenOnline = null);

public record CameraView(
    string Id, string Name, string Status, string? Model, string? IpAddress, string? MacAddress, string? Firmware, string? Resolution,
    string RecordingServerId, string? RecordingServerName, string ManagementServerId, string? ManagementServerName,
    DateTimeOffset? LastSeenOnline);

public record ChangeView(
    string Key, ChangeType Type, ItemKind Kind, string Id, string Name, string ManagementServerId, string? ManagementServerName,
    string? RecordingServerId, string? RecordingServerName, DateTimeOffset DetectedAt,
    string? ReplacedId, string? Detail, string? DetailName);

public record AlertView(
    string Key, string Severity, ItemKind Kind, string Id, string Name, string ManagementServerId, string? ManagementServerName,
    string? RecordingServerId, string Message, string? Metric, double? Value, DateTimeOffset Since);

/// <summary>
/// Everything the screens need, worked out once from the snapshot files and cached until a file
/// changes or a management server is removed.
/// </summary>
public class Inventory
{
    public required Snapshot Latest { get; init; }
    public required int SnapshotCount { get; init; }
    public required DateTimeOffset FirstTakenAt { get; init; }
    public required List<ServerView> Servers { get; init; }
    public required List<CameraView> Cameras { get; init; }
    public required List<ChangeView> Changes { get; init; }
    public required List<AlertView> Alerts { get; init; }
    /// <summary>Cameras that exist only in older snapshots (removed or replaced), for their detail page.</summary>
    public required Dictionary<string, CameraView> FormerCameras { get; init; }

    public static Inventory Build(List<Snapshot> snapshots)
    {
        var latest = snapshots.LastOrDefault() ?? new Snapshot(DateTimeOffset.MinValue, [], [], []);
        var names = new Dictionary<string, string>();
        foreach (var s in snapshots)
        {
            foreach (var m in s.ManagementServers) names[m.Id] = m.Name;
            foreach (var r in s.RecordingServers) names[r.Id] = r.Name;
        }
        string? Name(string? id) => id is null ? null : names.GetValueOrDefault(id, id);

        // Last time each item was seen online, walking the history.
        var lastSeen = new Dictionary<string, DateTimeOffset>();
        foreach (var s in snapshots)
        {
            foreach (var c in s.Cameras.Where(c => c.Online)) lastSeen[c.Id] = s.TakenAt;
            foreach (var r in s.RecordingServers.Where(r => r.Online)) lastSeen[r.Id] = s.TakenAt;
            foreach (var m in s.ManagementServers.Where(m => m.Online)) lastSeen[m.Id] = s.TakenAt;
        }
        DateTimeOffset? Seen(string id) => lastSeen.TryGetValue(id, out var t) ? t : null;

        CameraView View(Camera c) => new(c.Id, c.Name, c.EffectiveStatus, c.Model, c.IpAddress, c.MacAddress, c.Firmware, c.Resolution,
            c.RecordingServerId, Name(c.RecordingServerId), c.ManagementServerId, Name(c.ManagementServerId), Seen(c.Id));

        var cameras = latest.Cameras.Select(View).ToList();
        var former = new Dictionary<string, CameraView>();
        foreach (var s in snapshots)
            foreach (var c in s.Cameras)
                former[c.Id] = View(c) with { Status = "removed" };
        foreach (var c in cameras) former.Remove(c.Id);

        var camsByRec = cameras.ToLookup(c => c.RecordingServerId);
        var camsByMgmt = cameras.ToLookup(c => c.ManagementServerId);
        double? Uptime(bool online, DateTimeOffset? boot) => online && boot is { } b ? (latest.TakenAt - b).TotalSeconds : null;

        var servers = new List<ServerView>();
        foreach (var m in latest.ManagementServers.OrderBy(m => m.Name))
        {
            var cams = camsByMgmt[m.Id].ToList();
            servers.Add(new ServerView(m.Id, m.Name, "management", null, null, m.Online, AlertRules.ServerHealth(m.Online, m.Cpu, m.Ram, m.Disk),
                m.Version, null, null, m.HostName, m.IpAddress, m.WindowsVersion, m.BootTime, Uptime(m.Online, m.BootTime), m.Cpu, m.Ram, m.Disk,
                latest.RecordingServers.Count(r => r.ManagementServerId == m.Id), cams.Count, cams.Count(c => c.Status == "online"),
                cams.Count(c => c.Status == "unstable"), cams.Count(c => c.Status == "offline"), LastSeenOnline: Seen(m.Id)));
        }
        foreach (var r in latest.RecordingServers.OrderBy(r => Name(r.ManagementServerId)).ThenBy(r => r.Name))
        {
            var cams = camsByRec[r.Id].ToList();
            servers.Add(new ServerView(r.Id, r.Name, "recording", r.ManagementServerId, Name(r.ManagementServerId), r.Online,
                AlertRules.ServerHealth(r.Online, r.Cpu, r.Ram, r.Disk), r.Version, r.DevicePack, r.LegacyPack, r.HostName, r.IpAddress,
                r.WindowsVersion, r.BootTime, Uptime(r.Online, r.BootTime), r.Cpu, r.Ram, r.Disk, 0, cams.Count,
                cams.Count(c => c.Status == "online"), cams.Count(c => c.Status == "unstable"), cams.Count(c => c.Status == "offline"),
                LastSeenOnline: Seen(r.Id)));
        }

        var changes = snapshots.Zip(snapshots.Skip(1), SnapshotDiff.Compare).SelectMany(e => e)
            .OrderByDescending(e => e.DetectedAt).ThenBy(e => e.Kind).ThenBy(e => e.Name)
            .Select(e => new ChangeView($"{e.DetectedAt:yyyyMMddHHmmss}-{e.Type}-{e.Id}", e.Type, e.Kind, e.Id, e.Name,
                e.ManagementServerId, Name(e.ManagementServerId), e.RecordingServerId, Name(e.RecordingServerId), e.DetectedAt,
                e.ReplacedId, e.Detail, e.Type == ChangeType.Moved ? Name(e.Detail) : null))
            .ToList();

        // An alert is "since" the first snapshot in the unbroken run of snapshots that had it.
        var perSnapshot = snapshots.Select(s => AlertRules.Evaluate(s).Select(a => a.Key).ToHashSet()).ToList();
        var alerts = AlertRules.Evaluate(latest).Select(a =>
        {
            var i = snapshots.Count - 1;
            while (i > 0 && perSnapshot[i - 1].Contains(a.Key)) i--;
            return new AlertView(a.Key, a.Severity, a.Kind, a.Id, a.Name, a.ManagementServerId, Name(a.ManagementServerId),
                a.RecordingServerId, a.Message, a.Metric, a.Value, snapshots[i].TakenAt);
        }).OrderByDescending(a => a.Since).ThenBy(a => a.Severity).ThenBy(a => a.Name).ToList();

        return new Inventory
        {
            Latest = latest,
            SnapshotCount = snapshots.Count,
            FirstTakenAt = snapshots.FirstOrDefault()?.TakenAt ?? latest.TakenAt,
            Servers = servers,
            Cameras = cameras,
            Changes = changes,
            Alerts = alerts,
            FormerCameras = former,
        };
    }

    /// <summary>Hides decommissioned management servers and everything under them, in every snapshot.</summary>
    public static Snapshot Without(Snapshot s, IReadOnlySet<string> removedMgmt) =>
        removedMgmt.Count == 0 ? s : s with
        {
            ManagementServers = s.ManagementServers.Where(m => !removedMgmt.Contains(m.Id)).ToList(),
            RecordingServers = s.RecordingServers.Where(r => !removedMgmt.Contains(r.ManagementServerId)).ToList(),
            Cameras = s.Cameras.Where(c => !removedMgmt.Contains(c.ManagementServerId)).ToList(),
        };
}
