namespace Collector.Core;

/// <summary>Everything read from all management servers in one collection run.</summary>
public record Snapshot(
    DateTimeOffset TakenAt,
    List<ManagementServer> ManagementServers,
    List<RecordingServer> RecordingServers,
    List<Camera> Cameras);

/// <summary>
/// Cpu/Ram/Disk are percentages (0–100), read from Windows on the server. Null when unknown
/// (server offline, or the collector could not read them). BootTime gives the uptime.
/// </summary>
public record ManagementServer(
    string Id,
    string Name,
    string? Version = null,
    bool Online = true,
    string? HostName = null,
    string? IpAddress = null,
    string? WindowsVersion = null,
    DateTimeOffset? BootTime = null,
    double? Cpu = null,
    double? Ram = null,
    double? Disk = null);

public record RecordingServer(
    string Id,
    string Name,
    string ManagementServerId,
    bool Online,
    string? HostName = null,
    string? IpAddress = null,
    string? WindowsVersion = null,
    string? Version = null,
    string? DevicePack = null,
    string? LegacyPack = null,
    DateTimeOffset? BootTime = null,
    double? Cpu = null,
    double? Ram = null,
    double? Disk = null);

/// <summary>
/// Online = the camera responds. Status can refine that to "unstable" (responds, but drops
/// out now and then). If Status is missing it is derived from Online.
/// </summary>
public record Camera(
    string Id,
    string Name,
    string RecordingServerId,
    string ManagementServerId,
    bool Online,
    string? Model = null,
    string? IpAddress = null,
    string? MacAddress = null,
    string? Firmware = null,
    string? Status = null,
    string? Resolution = null)
{
    public string EffectiveStatus => !Online ? "offline" : Status == "unstable" ? "unstable" : "online";
}
