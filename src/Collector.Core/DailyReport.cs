namespace Collector.Core;

/// <summary>Changes and active alerts for one management server in the daily report.</summary>
/// <param name="Changes">Every <see cref="ChangeType"/> is present, with 0 when nothing happened.</param>
public record ServerDayCounts(string ManagementServerId, Dictionary<ChangeType, int> Changes, int ActiveAlerts)
{
    public int TotalChanges => Changes.Values.Sum();
}

/// <summary>
/// "Siste 24 timer": what happened in the 24 hours up to the latest snapshot.
/// The window is (end − 24h, end]: a change exactly 24 hours old belongs to the day before.
/// </summary>
public static class DailyReport
{
    public static readonly TimeSpan Length = TimeSpan.FromHours(24);

    /// <summary>Start of the window (exclusive).</summary>
    public static DateTimeOffset WindowStart(DateTimeOffset end) =>
        end.UtcTicks - DateTimeOffset.MinValue.UtcTicks < Length.Ticks ? DateTimeOffset.MinValue : end - Length;

    public static bool InWindow(DateTimeOffset at, DateTimeOffset end) => at > WindowStart(end) && at <= end;

    public static List<T> InWindow<T>(IEnumerable<T> items, Func<T, DateTimeOffset> at, DateTimeOffset end) =>
        items.Where(i => InWindow(at(i), end)).ToList();

    public static Dictionary<ChangeType, int> CountByType(IEnumerable<ChangeType> types)
    {
        var counts = Enum.GetValues<ChangeType>().ToDictionary(t => t, _ => 0);
        foreach (var t in types) counts[t]++;
        return counts;
    }

    /// <summary>
    /// One row per management server: the given servers first (also those with nothing to report),
    /// then any other server that only shows up in the changes or alerts (e.g. one removed during the day).
    /// </summary>
    public static List<ServerDayCounts> PerManagementServer(
        IEnumerable<string> managementServerIds,
        IEnumerable<(string ManagementServerId, ChangeType Type)> changes,
        IEnumerable<string> alertManagementServerIds)
    {
        var changesBy = changes.ToLookup(c => c.ManagementServerId, c => c.Type);
        var alertsBy = alertManagementServerIds.ToLookup(id => id);
        return managementServerIds.Concat(changesBy.Select(g => g.Key)).Concat(alertsBy.Select(g => g.Key)).Distinct()
            .Select(id => new ServerDayCounts(id, CountByType(changesBy[id]), alertsBy[id].Count()))
            .ToList();
    }
}
