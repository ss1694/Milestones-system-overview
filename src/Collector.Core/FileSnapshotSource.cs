using System.IO.Compression;
using System.Text.Json;

namespace Collector.Core;

/// <summary>
/// "Fake Milestone": reads snapshots saved as JSON files (optionally gzipped). Used until the real
/// Milestone collector exists, and later for importing snapshots exported from Bjørn-Ove's scripts.
/// </summary>
public static class FileSnapshotSource
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static Snapshot Load(string path)
    {
        using var file = File.OpenRead(path);
        using Stream stream = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new GZipStream(file, CompressionMode.Decompress) : file;
        return JsonSerializer.Deserialize<Snapshot>(stream, Json)
            ?? throw new InvalidDataException($"Empty snapshot file: {path}");
    }

    /// <summary>The snapshot-*.json and snapshot-*.json.gz files in a folder.</summary>
    public static string[] Files(string folder) =>
        Directory.Exists(folder)
            ? [.. Directory.GetFiles(folder, "snapshot-*.json"), .. Directory.GetFiles(folder, "snapshot-*.json.gz")]
            : [];

    /// <summary>All snapshots in a folder, oldest first.</summary>
    public static List<Snapshot> LoadFolder(string folder) =>
        Files(folder)
            .Select(Load)
            .OrderBy(s => s.TakenAt)
            .ToList();
}
