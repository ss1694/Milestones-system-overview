using Collector.Core;

namespace Collector.Core.Tests;

public class DailyReportTests
{
    static readonly DateTimeOffset Latest = new(2026, 10, 12, 12, 0, 0, TimeSpan.FromHours(2));

    [Fact]
    public void Window_is_the_24_hours_up_to_the_latest_snapshot()
    {
        Assert.Equal(Latest.AddHours(-24), DailyReport.WindowStart(Latest));
        Assert.True(DailyReport.InWindow(Latest, Latest));                       // latest included
        Assert.True(DailyReport.InWindow(Latest.AddHours(-24).AddTicks(1), Latest));
        Assert.False(DailyReport.InWindow(Latest.AddHours(-24), Latest));        // exactly 24h before excluded
        Assert.False(DailyReport.InWindow(Latest.AddHours(-30), Latest));
        Assert.False(DailyReport.InWindow(Latest.AddMinutes(1), Latest));        // after the latest snapshot
    }

    [Fact]
    public void Window_compares_instants_not_clock_times()
    {
        // 10:00 UTC is 12:00 at +02:00: the same moment as the latest snapshot.
        Assert.True(DailyReport.InWindow(new DateTimeOffset(2026, 10, 12, 10, 0, 0, TimeSpan.Zero), Latest));
        Assert.False(DailyReport.InWindow(new DateTimeOffset(2026, 10, 11, 10, 0, 0, TimeSpan.Zero), Latest));
    }

    [Fact]
    public void Filters_items_to_the_window()
    {
        var times = new[] { Latest, Latest.AddHours(-6), Latest.AddHours(-24), Latest.AddHours(-48) };
        Assert.Equal([Latest, Latest.AddHours(-6)], DailyReport.InWindow(times, t => t, Latest));
    }

    [Fact]
    public void Window_with_no_snapshots_does_not_overflow()
    {
        Assert.Equal(DateTimeOffset.MinValue, DailyReport.WindowStart(DateTimeOffset.MinValue));
        Assert.Empty(DailyReport.InWindow(new[] { DateTimeOffset.MinValue }, t => t, DateTimeOffset.MinValue));
    }

    [Fact]
    public void Count_by_type_lists_every_type_including_zeros()
    {
        var counts = DailyReport.CountByType([ChangeType.Added, ChangeType.Added, ChangeType.WentOffline]);
        Assert.Equal(Enum.GetValues<ChangeType>().Length, counts.Count);
        Assert.Equal(2, counts[ChangeType.Added]);
        Assert.Equal(1, counts[ChangeType.WentOffline]);
        Assert.Equal(0, counts[ChangeType.Moved]);
    }

    [Fact]
    public void Per_server_counts_changes_by_type_and_active_alerts()
    {
        var rows = DailyReport.PerManagementServer(
            ["MGMT-1", "MGMT-2", "MGMT-3"],
            [("MGMT-1", ChangeType.WentOffline), ("MGMT-1", ChangeType.WentOffline), ("MGMT-1", ChangeType.Added), ("MGMT-2", ChangeType.FirmwareChanged)],
            ["MGMT-1", "MGMT-3", "MGMT-3"]);

        Assert.Equal(["MGMT-1", "MGMT-2", "MGMT-3"], rows.Select(r => r.ManagementServerId));
        var m1 = rows[0];
        Assert.Equal(2, m1.Changes[ChangeType.WentOffline]);
        Assert.Equal(1, m1.Changes[ChangeType.Added]);
        Assert.Equal(0, m1.Changes[ChangeType.Removed]);
        Assert.Equal(3, m1.TotalChanges);
        Assert.Equal(1, m1.ActiveAlerts);
        Assert.Equal((1, 0), (rows[1].TotalChanges, rows[1].ActiveAlerts));
        Assert.Equal((0, 2), (rows[2].TotalChanges, rows[2].ActiveAlerts));
    }

    [Fact]
    public void Per_server_adds_servers_that_only_appear_in_changes_or_alerts()
    {
        var rows = DailyReport.PerManagementServer(["MGMT-1"], [("MGMT-GONE", ChangeType.Removed)], ["MGMT-X"]);
        Assert.Equal(["MGMT-1", "MGMT-GONE", "MGMT-X"], rows.Select(r => r.ManagementServerId));
        Assert.Equal(1, rows[1].Changes[ChangeType.Removed]);
        Assert.Equal(1, rows[2].ActiveAlerts);
        Assert.Equal((0, 0), (rows[0].TotalChanges, rows[0].ActiveAlerts));
    }
}
