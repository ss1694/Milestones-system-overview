using System.Text;
using Collector.Core;
using Dashboard;
using Microsoft.AspNetCore.DataProtection;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService(); // runs as a Windows service when installed; a normal console app otherwise
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

// The dashboard's own data (comments, added servers, encryption keys). Not part of the repo.
var dataFolder = builder.Configuration["DataFolder"] ?? "data";
if (!Path.IsPathRooted(dataFolder)) dataFolder = Path.Combine(builder.Environment.ContentRootPath, dataFolder);

// Stored usernames/passwords are encrypted with keys kept in data/keys; on Windows those keys are
// themselves protected by Windows (DPAPI), so a copied data folder can't be decrypted on another machine.
var dp = builder.Services.AddDataProtection()
    .SetApplicationName("MilestoneOverview")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataFolder, "keys")));
if (OperatingSystem.IsWindows()) dp.ProtectKeysWithDpapi(protectToLocalMachine: true);
builder.Services.AddSingleton(sp => new LocalStore(dataFolder, sp.GetRequiredService<IDataProtectionProvider>()));

var app = builder.Build();
var store = app.Services.GetRequiredService<LocalStore>();

// Until the real Milestone collector exists, snapshots come from files ("fake Milestone").
var folder = app.Configuration["SnapshotFolder"] ?? "demo-data";
if (!Path.IsPathRooted(folder)) folder = Path.Combine(AppContext.BaseDirectory, folder);

var feed = new SnapshotFeed(folder, store, app.Configuration.GetValue("HistoryDays", 14), app.Logger);
Inventory Inv() => feed.Get();
_ = Task.Run(() => { try { feed.Get(); } catch (Exception e) { app.Logger.LogWarning("Reading snapshots failed: {Error}", e.Message); } }); // warm up while the server starts

// Defaults for how often data is collected and screens refresh; changed later in the dashboard under Settings.
var defaultSettings = new RefreshSettings(app.Configuration.GetValue("CollectEveryMinutes", 5), app.Configuration.GetValue("RefreshSeconds", 30)).Clamped();
RefreshSettings Settings() => store.Settings(defaultSettings);

// The dashboard can start the collector itself, on the interval above and from the "Collect now" button,
// by running the collector's Windows scheduled task. Leave CollectTaskName empty to switch this off
// (the collector then runs on its own schedule). The collector is what reads Milestone, read-only.
var collectTask = app.Configuration["CollectTaskName"];
var canCollect = OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(collectTask);
var collectCooldown = TimeSpan.FromSeconds(Math.Max(30, app.Configuration.GetValue("CollectCooldownSeconds", 60)));
DateTime lastCollect = DateTime.MinValue;
var collectGate = new object();

/// Starts the collector task, at most once per cooldown. Returns null when started, otherwise why not.
string? StartCollect()
{
    if (!canCollect) return "Collect now is not set up (CollectTaskName).";
    lock (collectGate)
    {
        var wait = lastCollect + collectCooldown - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) return $"A collection was just started. Try again in {Math.Ceiling(wait.TotalSeconds)} s.";
        lastCollect = DateTime.UtcNow;
    }
    try
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", ["/Run", "/TN", collectTask!])
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit(10_000);
        if (p.ExitCode == 0) { app.Logger.LogInformation("Started collector task {Task}", collectTask); return null; }
        app.Logger.LogWarning("Could not start collector task {Task}: {Error}", collectTask, err.Trim());
        return $"Could not start the collector task: {err.Trim()}";
    }
    catch (Exception e)
    {
        app.Logger.LogWarning("Could not start collector task {Task}: {Error}", collectTask, e.Message);
        return $"Could not start the collector task: {e.Message}";
    }
}

// Timed collection: when the newest snapshot is older than the interval, start the collector.
// Counting from the newest snapshot means the collector's own schedule (if still on) is never doubled up.
if (canCollect)
    _ = Task.Run(async () =>
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(app.Lifetime.ApplicationStopping))
        {
            try
            {
                var every = Settings().CollectEveryMinutes;
                if (every <= 0) continue;
                var newest = Inv().Latest.TakenAt.UtcDateTime;
                var since = DateTime.UtcNow - (newest > lastCollect ? newest : lastCollect);
                if (since >= TimeSpan.FromMinutes(every)) StartCollect();
            }
            catch (Exception e) { app.Logger.LogWarning("Timed collection failed: {Error}", e.Message); }
        }
    });

string CurrentUser(HttpContext ctx) => ctx.User.Identity?.IsAuthenticated == true ? ctx.User.Identity.Name! : Environment.UserName;

static bool Has(string? value, string? q) => !string.IsNullOrEmpty(value) && value.Contains(q!, StringComparison.OrdinalIgnoreCase);

static IResult Csv(string fileName, string header, IEnumerable<IEnumerable<object?>> rows)
{
    static string Cell(object? v) => v switch
    {
        null => "",
        DateTimeOffset t => t.ToString("yyyy-MM-dd HH:mm"),
        double d => d.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture),
        _ => v.ToString()!.IndexOfAny([';', '"', '\n']) >= 0 ? $"\"{v.ToString()!.Replace("\"", "\"\"")}\"" : v.ToString()!,
    };
    // Semicolons and a BOM so Excel with Norwegian/European settings opens it in columns.
    var csv = header + "\r\n" + string.Join("\r\n", rows.Select(r => string.Join(';', r.Select(Cell))));
    return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv", fileName);
}

app.UseDefaultFiles();
app.UseStaticFiles();
// API answers must never come from the browser's cache, or "refresh" would show old data.
app.Use((ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.Headers.CacheControl = "no-store";
    return next();
});

// ---------- refresh and settings
app.MapGet("/api/status", () =>
{
    var inv = Inv();
    var set = Settings();
    return Results.Ok(new
    {
        inv.Latest.TakenAt, inv.SnapshotCount, inv.FirstTakenAt, inv.AlertCount,
        set.ScreenRefreshSeconds, set.CollectEveryMinutes, CanCollect = canCollect,
        Demo = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) == "demo-data",
    });
});

app.MapPost("/api/collect", () => StartCollect() is { } why ? Results.Problem(why, statusCode: canCollect ? 429 : 404) : Results.Accepted());

app.MapGet("/api/settings", () => Results.Ok(new
{
    Settings = Settings(), CanCollect = canCollect, CollectTaskName = collectTask,
    Limits = new { RefreshSettings.MinCollectMinutes, RefreshSettings.MaxCollectMinutes, RefreshSettings.MinScreenSeconds, RefreshSettings.MaxScreenSeconds },
}));

app.MapPut("/api/settings", (RefreshSettings s) => Results.Ok(store.SaveSettings(s)));

// ---------- dashboard
app.MapGet("/api/dashboard", () =>
{
    var inv = Inv();
    var recs = inv.Servers.Where(s => s.Kind == "recording").ToList();
    var mgmts = inv.Servers.Where(s => s.Kind == "management").ToList();
    double? Avg(Func<ServerView, double?> f) => recs.Select(f).Where(v => v is not null).DefaultIfEmpty().Average();
    return Results.Ok(new
    {
        inv.Latest.TakenAt, inv.SnapshotCount, inv.FirstTakenAt,
        Management = new { Total = mgmts.Count, Online = mgmts.Count(s => s.Online), Versions = mgmts.Select(s => s.Version).Distinct().OrderByDescending(v => v) },
        Recording = new
        {
            Total = recs.Count, Online = recs.Count(s => s.Health == "online"), Warning = recs.Count(s => s.Health == "warning"),
            Offline = recs.Count(s => s.Health == "offline"), Versions = recs.Select(s => s.Version).Distinct().OrderByDescending(v => v),
        },
        Cameras = new
        {
            Total = inv.Cameras.Count, Online = inv.Cameras.Count(c => c.Status == "online"),
            Unstable = inv.Cameras.Count(c => c.Status == "unstable"), Offline = inv.Cameras.Count(c => c.Status == "offline"),
        },
        Resources = new { Cpu = Avg(s => s.Cpu), Ram = Avg(s => s.Ram), Disk = Avg(s => s.Disk) },
        AlertCount = inv.AlertCount,
        CriticalCount = inv.Alerts.Count(a => a.Severity == "critical"),
        Alerts = inv.Alerts.Take(8),
        Changes = inv.Changes.Take(8),
    });
});

// ---------- servers
IEnumerable<ServerView> AllServers(string kind)
{
    var inv = Inv();
    var list = inv.Servers.Where(s => s.Kind == kind);
    if (kind == "management")
        list = list.Concat(store.Connections().Select(c => new ServerView(c.Id, c.Address, "management", null, null, false, "pending",
            null, null, null, c.Address, null, null, null, null, null, null, null, 0, 0, 0, 0, 0, Pending: true, Address: c.Address)));
    return list;
}

IEnumerable<ServerView> FilterServers(string? kind, string? status, string? q, string? mgmt) =>
    AllServers(kind ?? "recording")
        .Where(s => string.IsNullOrEmpty(status) || s.Health == status)
        .Where(s => string.IsNullOrEmpty(mgmt) || s.ManagementServerId == mgmt)
        .Where(s => string.IsNullOrEmpty(q) || Has(s.Name, q) || Has(s.HostName, q) || Has(s.IpAddress, q) || Has(s.ManagementServerName, q));

app.MapGet("/api/servers", (string? kind, string? status, string? q, string? mgmt) =>
{
    var all = AllServers(kind ?? "recording").Where(s => string.IsNullOrEmpty(mgmt) || s.ManagementServerId == mgmt).ToList();
    return Results.Ok(new
    {
        Counts = new { All = all.Count, Online = all.Count(s => s.Health == "online"), Warning = all.Count(s => s.Health == "warning"), Offline = all.Count(s => s.Health == "offline") },
        Items = FilterServers(kind, status, q, mgmt),
    });
});

app.MapGet("/api/servers.csv", (string? kind, string? status, string? q, string? mgmt) =>
    (kind ?? "recording") == "management"
        ? Csv("management-servers.csv", "Name;Status;Milestone version;Uptime (days);CPU %;RAM %;Disk %;Hostname;IP;Windows version;Recording servers;Cameras",
            FilterServers(kind, status, q, mgmt).Select(s => new object?[] { s.Name, s.Health, s.Version, s.UptimeSeconds is { } u ? Math.Round(u / 86400, 1) : null,
                s.Cpu, s.Ram, s.Disk, s.HostName, s.IpAddress, s.WindowsVersion, s.RecordingServers, s.Cameras }))
        : Csv("recording-servers.csv", "Name;Management server;Status;Milestone version;Device pack;Legacy pack;Uptime (days);CPU %;RAM %;Disk %;Hostname;IP;Windows version;Cameras;Online;Unstable;Offline",
            FilterServers(kind, status, q, mgmt).Select(s => new object?[] { s.Name, s.ManagementServerName, s.Health, s.Version, s.DevicePack, s.LegacyPack,
                s.UptimeSeconds is { } u ? Math.Round(u / 86400, 1) : null, s.Cpu, s.Ram, s.Disk, s.HostName, s.IpAddress, s.WindowsVersion,
                s.Cameras, s.CamerasOnline, s.CamerasUnstable, s.CamerasOffline })));

app.MapGet("/api/servers/{id}", (string id) =>
{
    var inv = Inv();
    var s = inv.Servers.FirstOrDefault(x => x.Id == id);
    if (s is null) return Results.NotFound();
    var isMgmt = s.Kind == "management";
    return Results.Ok(new
    {
        Server = s,
        inv.Latest.TakenAt,
        Alerts = inv.Alerts.Where(a => isMgmt ? a.Id == id : a.RecordingServerId == id),
        Changes = inv.Changes.Where(c => c.Kind != ItemKind.Camera ? c.Id == id : !isMgmt && c.RecordingServerId == id)
            .Concat(isMgmt ? inv.Changes.Where(c => c.Kind == ItemKind.RecordingServer && c.ManagementServerId == id) : [])
            .OrderByDescending(c => c.DetectedAt).Take(60),
        RecordingServers = isMgmt ? inv.Servers.Where(r => r.ManagementServerId == id) : [],
    });
});

app.MapDelete("/api/servers/{id}", (string id) =>
{
    if (store.RemoveConnection(id)) return Results.NoContent();
    if (!Inv().Servers.Any(s => s.Id == id && s.Kind == "management")) return Results.NotFound();
    store.SetRemoved(id, true);
    return Results.NoContent();
});

app.MapGet("/api/servers/removed", () =>
{
    var removed = store.RemovedServers();
    if (removed.Count == 0) return [];
    var newest = FileSnapshotSource.Files(folder).OrderBy(f => f).LastOrDefault();
    var names = newest is null ? [] : FileSnapshotSource.Load(newest).ManagementServers.ToDictionary(m => m.Id, m => m.Name);
    return removed.Select(id => new { Id = id, Name = names.GetValueOrDefault(id, id) }).ToList();
});
app.MapPost("/api/servers/{id}/restore", (string id) => { store.SetRemoved(id, false); return Results.NoContent(); });

app.MapPost("/api/servers", (NewServer req, HttpContext ctx) =>
{
    if (string.IsNullOrWhiteSpace(req.Address)) return Results.BadRequest("Server address is missing");
    if (req.AuthType != "windows-current" && string.IsNullOrWhiteSpace(req.Username)) return Results.BadRequest("User name is missing");
    var c = store.AddConnection(req.Address, req.AuthType ?? "windows-current", req.AuthType == "windows-current" ? null : req.Username,
        req.AuthType == "windows-current" ? null : req.Password, req.SecureCommunication, req.RememberPassword, req.AutoLogin, CurrentUser(ctx));
    return Results.Ok(new { c.Id, c.Address, c.AuthType, UsernameStored = c.UsernameProtected is not null, PasswordStored = c.PasswordProtected is not null });
});

// ---------- cameras
IEnumerable<CameraView> FilterCameras(string? status, string? mgmt, string? rec, string? q) =>
    Inv().Cameras
        .Where(c => string.IsNullOrEmpty(status) || c.Status == status)
        .Where(c => string.IsNullOrEmpty(mgmt) || c.ManagementServerId == mgmt)
        .Where(c => string.IsNullOrEmpty(rec) || c.RecordingServerId == rec)
        .Where(c => string.IsNullOrEmpty(q) || Has(c.Name, q) || Has(c.IpAddress, q) || Has(c.MacAddress, q) || Has(c.Model, q) || Has(c.RecordingServerName, q))
        .OrderBy(c => c.Name);

app.MapGet("/api/cameras", (string? status, string? mgmt, string? rec, string? q, int? page, int? pageSize) =>
{
    var scope = FilterCameras(null, mgmt, rec, q).ToList();
    var filtered = string.IsNullOrEmpty(status) ? scope : scope.Where(c => c.Status == status).ToList();
    var size = Math.Clamp(pageSize ?? 100, 1, 1000);
    var p = Math.Max(1, page ?? 1);
    return Results.Ok(new
    {
        Counts = new { All = scope.Count, Online = scope.Count(c => c.Status == "online"), Unstable = scope.Count(c => c.Status == "unstable"), Offline = scope.Count(c => c.Status == "offline") },
        Total = filtered.Count, Page = p, PageSize = size,
        Items = filtered.Skip((p - 1) * size).Take(size),
    });
});

app.MapGet("/api/cameras.csv", (string? status, string? mgmt, string? rec, string? q) =>
    Csv("cameras.csv", "Name;Status;Model;IP;MAC;Firmware;Resolution;Recording server;Management server;Last seen online",
        FilterCameras(status, mgmt, rec, q).Select(c => new object?[] { c.Name, c.Status, c.Model, c.IpAddress, c.MacAddress, c.Firmware,
            c.Resolution, c.RecordingServerName, c.ManagementServerName, c.LastSeenOnline })));

app.MapGet("/api/cameras/{id}", (string id) =>
{
    var inv = Inv();
    var cam = inv.Cameras.FirstOrDefault(c => c.Id == id) ?? inv.FormerCameras.GetValueOrDefault(id);
    if (cam is null) return Results.NotFound();
    return Results.Ok(new
    {
        Camera = cam,
        inv.Latest.TakenAt, inv.FirstTakenAt,
        Alerts = inv.Alerts.Where(a => a.Id == cam.RecordingServerId || a.Id == cam.ManagementServerId),
        Changes = inv.Changes.Where(c => c.Id == id || c.ReplacedId == id),
    });
});

// ---------- changes and alerts
IEnumerable<ChangeView> FilterChanges(string? type, string? kind, string? mgmt, string? q) =>
    Inv().Changes
        .Where(c => string.IsNullOrEmpty(type) || c.Type.ToString() == type || (type == "Replaced" && c.Type == ChangeType.PossibleReplacement))
        .Where(c => string.IsNullOrEmpty(kind) || c.Kind.ToString() == kind)
        .Where(c => string.IsNullOrEmpty(mgmt) || c.ManagementServerId == mgmt)
        .Where(c => string.IsNullOrEmpty(q) || Has(c.Name, q) || Has(c.RecordingServerName, q) || Has(c.ManagementServerName, q));

app.MapGet("/api/changes", (string? type, string? kind, string? mgmt, string? q, int? page, int? pageSize) =>
{
    var list = FilterChanges(type, kind, mgmt, q).ToList();
    var size = Math.Clamp(pageSize ?? 100, 1, 1000);
    var p = Math.Max(1, page ?? 1);
    return Results.Ok(new { Total = list.Count, Page = p, PageSize = size, Items = list.Skip((p - 1) * size).Take(size) });
});

app.MapGet("/api/changes.csv", (string? type, string? kind, string? mgmt, string? q) =>
    Csv("changes.csv", "Time;Type;Unit;Name;Recording server;Management server;Detail",
        FilterChanges(type, kind, mgmt, q).Select(c => new object?[] { c.DetectedAt, c.Type, c.Kind, c.Name, c.RecordingServerName,
            c.ManagementServerName, c.DetailName ?? c.Detail })));

app.MapGet("/api/alerts", (string? severity) => Inv().Alerts.Where(a => string.IsNullOrEmpty(severity) || a.Severity == severity));

// ---------- comments (with edit history)
app.MapGet("/api/comments", (string? target) =>
    store.Comments().Where(c => string.IsNullOrEmpty(target) || c.Target == target || c.Target.StartsWith(target + ":")));

app.MapPost("/api/comments", (NewComment req, HttpContext ctx) =>
    string.IsNullOrWhiteSpace(req.Target) || string.IsNullOrWhiteSpace(req.Text)
        ? Results.BadRequest("Comment is empty")
        : Results.Ok(store.AddComment(req.Target, req.Text.Trim(), CurrentUser(ctx))));

app.MapPut("/api/comments/{id}", (string id, NewComment req, HttpContext ctx) =>
    string.IsNullOrWhiteSpace(req.Text) ? Results.BadRequest("Comment is empty")
        : store.EditComment(id, req.Text.Trim(), CurrentUser(ctx)) is { } c ? Results.Ok(c) : Results.NotFound());

app.MapDelete("/api/comments/{id}", (string id) => store.DeleteComment(id) ? Results.NoContent() : Results.NotFound());

app.Run();

record NewComment(string? Target, string? Text);
record NewServer(string? Address, string? AuthType, string? Username, string? Password, bool SecureCommunication, bool RememberPassword, bool AutoLogin);
