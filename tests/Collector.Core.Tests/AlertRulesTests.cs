using Collector.Core;

namespace Collector.Core.Tests;

public class AlertRulesTests
{
    static Snapshot With(params RecordingServer[] recs) =>
        new(DateTimeOffset.UnixEpoch, [new("MGMT-1", "MGMT-1", Cpu: 20, Ram: 30, Disk: 40)], [.. recs], []);

    static RecordingServer Rec(bool online = true, double cpu = 20, double ram = 30, double disk = 40) =>
        new("REC-1", "REC-1", "MGMT-1", online, Cpu: cpu, Ram: ram, Disk: disk);

    [Fact]
    public void Healthy_servers_give_no_alerts() => Assert.Empty(AlertRules.Evaluate(With(Rec())));

    [Fact]
    public void Offline_server_is_one_critical_alert_and_ignores_metrics()
    {
        var a = Assert.Single(AlertRules.Evaluate(With(Rec(online: false, cpu: 99))));
        Assert.Equal("critical", a.Severity);
        Assert.Equal("REC-1|offline", a.Key);
        Assert.Equal("MGMT-1", a.ManagementServerId);
    }

    [Theory]
    [InlineData(84, null)]
    [InlineData(85, "warning")]
    [InlineData(94.9, "warning")]
    [InlineData(95, "critical")]
    public void High_disk_is_warning_then_critical(double disk, string? severity)
    {
        var alerts = AlertRules.Evaluate(With(Rec(disk: disk)));
        if (severity is null) Assert.Empty(alerts);
        else Assert.Equal(severity, Assert.Single(alerts).Severity);
    }

    [Fact]
    public void Each_high_metric_is_its_own_alert()
    {
        var alerts = AlertRules.Evaluate(With(Rec(cpu: 90, ram: 91)));
        Assert.Equal(["CPU", "RAM"], alerts.Select(a => a.Metric));
    }

    [Theory]
    [InlineData(false, 10, "offline")]
    [InlineData(true, 10, "online")]
    [InlineData(true, 88, "warning")]
    public void Server_health_traffic_light(bool online, double cpu, string expected) =>
        Assert.Equal(expected, AlertRules.ServerHealth(online, cpu, null, null));

    [Fact]
    public void Health_counts_use_traffic_light_not_online_flag()
    {
        // Six servers reachable, one of them with high CPU: 5 online + 1 warning, not "6 online".
        var healths = Enumerable.Repeat(AlertRules.ServerHealth(true, 20, 30, 40), 5)
            .Append(AlertRules.ServerHealth(true, 95, 30, 40))
            .Append("pending");
        Assert.Equal(new HealthCounts(7, 5, 1, 0), AlertRules.CountHealth(healths));
    }

    [Fact]
    public void Health_counts_of_empty_list_are_zero() =>
        Assert.Equal(new HealthCounts(0, 0, 0, 0), AlertRules.CountHealth([]));
}
