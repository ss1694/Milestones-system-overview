using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Dashboard;

public record CommentVersion(string Text, DateTimeOffset ChangedAt, string ChangedBy);

/// <param name="Target">What the comment belongs to, e.g. "camera-offline:{cameraId}" or "change:{changeKey}".</param>
/// <param name="History">Earlier versions of the text, oldest first. Nothing is ever overwritten without a trace.</param>
public record Comment(string Id, string Target, string Text, DateTimeOffset CreatedAt, string CreatedBy,
    DateTimeOffset? UpdatedAt, string? UpdatedBy, List<CommentVersion> History);

/// <summary>A management server added in the dashboard. Username and password are stored encrypted.</summary>
public record Connection(string Id, string Address, string AuthType, string? UsernameProtected, string? PasswordProtected,
    bool SecureCommunication, bool RememberPassword, bool AutoLogin, DateTimeOffset AddedAt, string AddedBy);

/// <summary>How often data is collected and how often open screens refresh. Changed in the dashboard under Settings.</summary>
/// <param name="CollectEveryMinutes">Start the collector this often (0 = off: rely on the collector's own schedule).</param>
/// <param name="ScreenRefreshSeconds">How often open browsers check for a new snapshot.</param>
public record RefreshSettings(int CollectEveryMinutes, int ScreenRefreshSeconds)
{
    public const int MinCollectMinutes = 1, MaxCollectMinutes = 1440, MinScreenSeconds = 5, MaxScreenSeconds = 3600;
    public RefreshSettings Clamped() => new(
        CollectEveryMinutes <= 0 ? 0 : Math.Clamp(CollectEveryMinutes, MinCollectMinutes, MaxCollectMinutes),
        Math.Clamp(ScreenRefreshSeconds, MinScreenSeconds, MaxScreenSeconds));
}

/// <summary>
/// The dashboard's own data (comments, added servers, removed servers), kept as JSON files in the data folder.
/// Will move into the local database once that choice is made.
/// </summary>
public class LocalStore(string folder, IDataProtectionProvider protection)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    readonly IDataProtector protector = protection.CreateProtector("MilestoneOverview.Credentials.v1");
    readonly object gate = new();

    public int Version { get; private set; }

    T Read<T>(string name) where T : new()
    {
        var path = Path.Combine(folder, name);
        return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? new T() : new T();
    }

    void Write<T>(string name, T value)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, Json));
        File.Move(path + ".tmp", path, overwrite: true);
        Version++;
    }

    // ---- comments
    public List<Comment> Comments() { lock (gate) return Read<List<Comment>>("comments.json"); }

    public Comment AddComment(string target, string text, string user)
    {
        lock (gate)
        {
            var all = Read<List<Comment>>("comments.json");
            var c = new Comment(Guid.NewGuid().ToString("N"), target, text, DateTimeOffset.Now, user, null, null, []);
            all.Add(c);
            Write("comments.json", all);
            return c;
        }
    }

    public Comment? EditComment(string id, string text, string user)
    {
        lock (gate)
        {
            var all = Read<List<Comment>>("comments.json");
            var i = all.FindIndex(c => c.Id == id);
            if (i < 0) return null;
            var old = all[i];
            var previous = new CommentVersion(old.Text, old.UpdatedAt ?? old.CreatedAt, old.UpdatedBy ?? old.CreatedBy);
            all[i] = old with { Text = text, UpdatedAt = DateTimeOffset.Now, UpdatedBy = user, History = [.. old.History, previous] };
            Write("comments.json", all);
            return all[i];
        }
    }

    public bool DeleteComment(string id)
    {
        lock (gate)
        {
            var all = Read<List<Comment>>("comments.json");
            if (all.RemoveAll(c => c.Id == id) == 0) return false;
            Write("comments.json", all);
            return true;
        }
    }

    // ---- added management servers
    public List<Connection> Connections() { lock (gate) return Read<List<Connection>>("servers.json"); }

    public Connection AddConnection(string address, string authType, string? username, string? password,
        bool secure, bool remember, bool autoLogin, string user)
    {
        lock (gate)
        {
            var all = Read<List<Connection>>("servers.json");
            var c = new Connection(Guid.NewGuid().ToString("N"), address.Trim(), authType,
                string.IsNullOrEmpty(username) ? null : protector.Protect(username),
                remember && !string.IsNullOrEmpty(password) ? protector.Protect(password) : null,
                secure, remember, autoLogin, DateTimeOffset.Now, user);
            all.Add(c);
            Write("servers.json", all);
            return c;
        }
    }

    public bool RemoveConnection(string id)
    {
        lock (gate)
        {
            var all = Read<List<Connection>>("servers.json");
            if (all.RemoveAll(c => c.Id == id) == 0) return false;
            Write("servers.json", all);
            return true;
        }
    }

    /// <summary>For the collector only. Never sent to the browser.</summary>
    public (string? Username, string? Password) Credentials(Connection c) =>
        (c.UsernameProtected is null ? null : protector.Unprotect(c.UsernameProtected),
         c.PasswordProtected is null ? null : protector.Unprotect(c.PasswordProtected));

    // ---- decommissioned management servers (hidden with everything under them)
    public HashSet<string> RemovedServers() { lock (gate) return Read<HashSet<string>>("removed-servers.json"); }

    public void SetRemoved(string id, bool removed)
    {
        lock (gate)
        {
            var all = Read<HashSet<string>>("removed-servers.json");
            if (removed ? all.Add(id) : all.Remove(id)) Write("removed-servers.json", all);
        }
    }

    // ---- refresh settings (defaults come from appsettings.json until someone changes them in the dashboard)
    public RefreshSettings Settings(RefreshSettings defaults)
    {
        var path = Path.Combine(folder, "settings.json");
        lock (gate)
            return File.Exists(path) ? JsonSerializer.Deserialize<RefreshSettings>(File.ReadAllText(path), Json)?.Clamped() ?? defaults : defaults;
    }

    public RefreshSettings SaveSettings(RefreshSettings s)
    {
        s = s.Clamped();
        lock (gate) Write("settings.json", s);
        return s;
    }
}
