using Collector.Core;

namespace Dashboard;

/// <summary>
/// Watches the snapshot folder and keeps the <see cref="Inventory"/> up to date.
/// A new snapshot file is read once and added on top of what is already known; the whole history
/// is only re-read at start-up, or if an older file was changed or deleted.
/// Never talks to Milestone: it only reads the files the collector writes.
/// </summary>
public class SnapshotFeed(string folder, LocalStore store, int historyDays, ILogger log)
{
    /// <summary>How often the folder is listed at most. Many browsers polling cost one listing per interval.</summary>
    static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(2);
    /// <summary>A file written this recently may still be half-written by the collector; it is picked up on the next check.</summary>
    static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(2);

    readonly object gate = new();
    InventoryBuilder builder = new();
    readonly HashSet<string> added = new();   // "path|lastWriteTicks" of files already in the builder
    readonly HashSet<string> broken = new();  // same key, for files that could not be read (retried when they change)
    Inventory? cached;
    int cachedStoreVersion = -1;
    bool dirty = true;
    DateTime lastCheck = DateTime.MinValue;

    public string Folder => folder;

    public Inventory Get()
    {
        lock (gate)
        {
            if (cached is not null && DateTime.UtcNow - lastCheck < CheckEvery && cachedStoreVersion == store.Version) return cached;
            lastCheck = DateTime.UtcNow;
            Update();
            if (cached is null || dirty || cachedStoreVersion != store.Version)
            {
                cachedStoreVersion = store.Version;
                cached = builder.Build(store.RemovedServers());
                dirty = false;
            }
            return cached;
        }
    }

    void Update()
    {
        var cutoff = historyDays > 0 ? DateTime.UtcNow.AddDays(-historyDays) : DateTime.MinValue;
        var files = FileSnapshotSource.Files(folder)
            .Select(f => (Path: f, Written: File.GetLastWriteTimeUtc(f)))
            .Where(f => f.Written >= cutoff)
            .OrderBy(f => Path.GetFileName(f.Path), StringComparer.Ordinal)
            .ToList();
        var keys = files.Select(f => Key(f.Path, f.Written)).ToHashSet();

        // An already-read file changed or disappeared (or fell out of the history window): start over.
        if (added.Any(k => !keys.Contains(k)))
        {
            log.LogInformation("Snapshot history changed; re-reading {Count} files", files.Count);
            builder = new InventoryBuilder();
            added.Clear();
            dirty = true;
        }

        foreach (var (path, written) in files)
        {
            var key = Key(path, written);
            if (added.Contains(key) || broken.Contains(key)) continue;
            if (DateTime.UtcNow - written < SettleTime) continue;
            Snapshot snap;
            try { snap = FileSnapshotSource.Load(path); }
            catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                log.LogWarning("Skipping snapshot {File}: {Error}", Path.GetFileName(path), e.Message);
                broken.Add(key);
                continue;
            }
            added.Add(key);
            if (builder.LatestTakenAt is { } last && snap.TakenAt <= last)
            {
                log.LogWarning("Skipping snapshot {File}: taken at {TakenAt}, not after the newest one ({Last}). File names must sort in time order.",
                    Path.GetFileName(path), snap.TakenAt, last);
                continue;
            }
            builder.Add(snap);
            dirty = true;
        }
    }

    static string Key(string path, DateTime written) => $"{path}|{written.Ticks}";
}
