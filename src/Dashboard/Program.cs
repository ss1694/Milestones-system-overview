using System.Text;
using Collector.Core;
using Dashboard;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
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
builder.Services.AddSingleton(new UserStore(dataFolder));

// Local logins with a cookie. The cookie is encrypted with the Data Protection keys above, so it survives restarts.
// The API answers 401/403 as JSON instead of redirecting; the browser app sends the user to the login page itself.
static Task JsonStatus(HttpContext ctx, int status, string message)
{
    ctx.Response.StatusCode = status;
    return ctx.Response.WriteAsJsonAsync(new { Error = message });
}
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.Cookie.Name = "MilestoneOverview.Auth";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    o.ExpireTimeSpan = TimeSpan.FromHours(8);
    o.SlidingExpiration = true;
    o.LoginPath = "/login.html";
    o.Events.OnRedirectToLogin = ctx => ctx.Request.Path.StartsWithSegments("/api")
        ? JsonStatus(ctx.HttpContext, 401, "Not logged in") : Redirect(ctx);
    o.Events.OnRedirectToAccessDenied = ctx => JsonStatus(ctx.HttpContext, 403, "No access (requires Admin)");
    // A deleted user, a changed role or a reset password ends existing logins at the next request.
    o.Events.OnValidatePrincipal = async ctx =>
    {
        var users = ctx.HttpContext.RequestServices.GetRequiredService<UserStore>();
        var u = users.Find(ctx.Principal?.Identity?.Name);
        if (u is null || !ctx.Principal!.IsInRole(u.Role) || ctx.Principal.FindFirst("stamp")?.Value != u.Stamp)
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    };
    static Task Redirect(RedirectContext<CookieAuthenticationOptions> ctx) { ctx.Response.Redirect(ctx.RedirectUri); return Task.CompletedTask; }
});
builder.Services.AddAuthorization(o =>
{
    o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    o.AddPolicy(Roles.Admin, p => p.RequireAuthenticatedUser().RequireRole(Roles.Admin));
});

var app = builder.Build();
var store = app.Services.GetRequiredService<LocalStore>();
var users = app.Services.GetRequiredService<UserStore>();

// Until the real Milestone collector exists, snapshots come from files ("fake Milestone").
var folder = app.Configuration["SnapshotFolder"] ?? "demo-data";
if (!Path.IsPathRooted(folder)) folder = Path.Combine(AppContext.BaseDirectory, folder);

var feed = new SnapshotFeed(folder, store, app.Configuration.GetValue("HistoryDays", 0), app.Logger);
Inventory Inv() => feed.Get();
_ = Task.Run(() => { try { feed.Get(); } catch (Exception e) { app.Logger.LogWarning("Reading snapshots failed: {Error}", e.Message); } }); // warm up while the server starts

// Defaults for how often data is collected and screens refresh; changed later in the dashboard under Settings.
var defaultSettings = new RefreshSettings(app.Configuration.GetValue("CollectEveryMinutes", 5), app.Configuration.GetValue("RefreshSeconds", 30)).Clamped();
RefreshSettings Settings() => store.Settings(defaultSettings);

// The dashboard runs the read-only collector script itself on the interval set under Settings (no scheduled task needed).
var collector = new CollectorRunner(app.Configuration, folder, Settings, () => Inv().Latest.TakenAt, app.Logger);
_ = collector.Loop(app.Lifetime.ApplicationStopping);

// Every endpoint that records a user requires a login, so there is always a dashboard user here (never the OS account).
static string CurrentUser(HttpContext ctx) => ctx.User.Identity is { IsAuthenticated: true, Name: { } name }
    ? name : throw new InvalidOperationException("No logged-in user");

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

// ---------- login gate
// Without users, everything leads to first-time setup. Without a login, only the login page (and setup) with its own
// files can be reached. Mutating API calls must be JSON, which a cross-site form can't send (with the SameSite=Strict cookie, our CSRF protection).
string[] publicFiles = ["/login.html", "/setup.html", "/auth.js", "/app.css", "/favicon.ico", "/favicon.svg"];
app.UseAuthentication();
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path;
    var isApi = path.StartsWithSegments("/api");
    if (isApi && !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
        && ctx.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
    {
        await JsonStatus(ctx, 415, "The request must be sent as application/json");
        return;
    }
    if (!users.Any())
    {
        if (path.StartsWithSegments("/api/setup") || (publicFiles.Contains(path.Value) && path != "/login.html")) { await next(); return; }
        if (isApi) await JsonStatus(ctx, 401, "First-time setup is not complete");
        else ctx.Response.Redirect("/setup.html");
        return;
    }
    var loggedIn = ctx.User.Identity?.IsAuthenticated == true;
    if (path == "/setup.html" || (loggedIn && path == "/login.html")) { ctx.Response.Redirect(loggedIn ? "/" : "/login.html"); return; }
    if (loggedIn || publicFiles.Contains(path.Value) || path.StartsWithSegments("/api/login") || path.StartsWithSegments("/api/setup")) { await next(); return; }
    if (isApi) await JsonStatus(ctx, 401, "Not logged in");
    else ctx.Response.Redirect("/login.html");
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthorization();
// API answers must never come from the browser's cache, or a refresh would show old data.
app.Use((ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.Headers.CacheControl = "no-store";
    return next();
});

// ---------- refresh, collection and settings
object CollectorStatus() => new
{
    Running = collector.Current, collector.Last, collector.NextRun,
    Available = collector.NotAvailableReason is null, Reason = collector.NotAvailableReason,
    collector.ScriptPath, collector.ConfigPath,
};

app.MapGet("/api/status", () =>
{
    var inv = Inv();
    var set = Settings();
    return Results.Ok(new
    {
        inv.Latest.TakenAt, inv.SnapshotCount, inv.FirstTakenAt, inv.AlertCount,
        set.ScreenRefreshSeconds, set.CollectEveryMinutes,
        Collecting = collector.Current is not null, CanCollect = collector.NotAvailableReason is null,
        Demo = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) == "demo-data",
    });
});

app.MapPost("/api/collect", (HttpContext ctx) => collector.TryStart(CurrentUser(ctx)) is { } why
    ? Results.Json(new { Error = why }, statusCode: 409) : Results.Accepted())
    .RequireAuthorization(Roles.Admin);

app.MapGet("/api/settings", () => Results.Ok(new
{
    Settings = Settings(), Collector = CollectorStatus(),
    Limits = new { RefreshSettings.MinCollectMinutes, RefreshSettings.MaxCollectMinutes, RefreshSettings.MinScreenSeconds, RefreshSettings.MaxScreenSeconds },
}));

app.MapPut("/api/settings", (RefreshSettings s, HttpContext ctx) =>
{
    var saved = store.SaveSettings(s);
    app.Logger.LogInformation("{User} set collection to every {Minutes} min and screen refresh to {Seconds} s",
        CurrentUser(ctx), saved.CollectEveryMinutes, saved.ScreenRefreshSeconds);
    return Results.Ok(saved);
}).RequireAuthorization(Roles.Admin);


// ---------- login, setup, users
async Task SignIn(HttpContext ctx, AppUser u) =>
    await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, u.Username), new Claim(ClaimTypes.Role, u.Role), new Claim("stamp", u.Stamp)],
        CookieAuthenticationDefaults.AuthenticationScheme)));

app.MapPost("/api/setup", async (SetupRequest req, HttpContext ctx) =>
{
    if (users.Any()) return Results.Conflict(new { Error = "First-time setup is already complete" });
    if (req.Password != req.Confirm) return Results.BadRequest(new { Error = "The passwords do not match" });
    if (UserStore.Validate(req.Username, req.Password) is { } error) return Results.BadRequest(new { Error = error });
    var u = users.CreateFirstAdmin(req.Username!, req.Password!);
    if (u is null) return Results.Conflict(new { Error = "First-time setup is already complete" });
    app.Logger.LogInformation("First admin {User} created in first-time setup", u.Username);
    await SignIn(ctx, u);
    return Results.Ok(new { u.Username, u.Role });
}).AllowAnonymous();

app.MapPost("/api/login", async (LoginRequest req, HttpContext ctx) =>
{
    var u = users.Verify(req.Username, req.Password);
    if (u is null)
    {
        app.Logger.LogWarning("Failed login for {User}", req.Username);
        return Results.Json(new { Error = "Wrong user name or password" }, statusCode: 401);
    }
    await SignIn(ctx, u);
    return Results.Ok(new { u.Username, u.Role });
}).AllowAnonymous();

app.MapPost("/api/logout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.NoContent();
});

app.MapGet("/api/me", (HttpContext ctx) => Results.Ok(new { Username = CurrentUser(ctx), Role = ctx.User.FindFirstValue(ClaimTypes.Role) }));

var adminOnly = app.MapGroup("/api/users").RequireAuthorization(Roles.Admin);
adminOnly.MapGet("", () => users.All().OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase).Select(u => new { u.Username, u.Role, u.CreatedAt, u.CreatedBy }));

adminOnly.MapPost("", (NewUser req, HttpContext ctx) =>
{
    if (users.Find(req.Username) is not null) return Results.Conflict(new { Error = "The user name already exists" });
    var (u, error) = users.Create(req.Username, req.Password, req.Role, CurrentUser(ctx));
    if (u is null) return Results.BadRequest(new { Error = error });
    app.Logger.LogInformation("{Admin} created user {User} ({Role})", CurrentUser(ctx), u.Username, u.Role);
    return Results.Ok(new { u.Username, u.Role, u.CreatedAt, u.CreatedBy });
});

adminOnly.MapDelete("/{name}", (string name, HttpContext ctx) => users.Delete(name, CurrentUser(ctx)) switch
{
    DeleteUserResult.Deleted => Results.NoContent(),
    DeleteUserResult.Self => Results.BadRequest(new { Error = "You cannot delete yourself" }),
    DeleteUserResult.LastAdmin => Results.BadRequest(new { Error = "Cannot delete the last administrator" }),
    _ => Results.NotFound(),
});

adminOnly.MapPut("/{name}/password", (string name, NewPassword req) =>
    users.Find(name) is null ? Results.NotFound()
        : users.SetPassword(name, req.Password) is { } error ? Results.BadRequest(new { Error = error }) : Results.NoContent());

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
        Management = ServerSummary(mgmts),
        Recording = ServerSummary(recs),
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

object ServerSummary(List<ServerView> servers)
{
    var k = AlertRules.CountHealth(servers.Select(s => s.Health));
    return new { k.Total, k.Online, k.Warning, k.Offline, Versions = servers.Select(s => s.Version).Distinct().OrderByDescending(v => v) };
}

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
    var k = AlertRules.CountHealth(AllServers(kind ?? "recording").Where(s => string.IsNullOrEmpty(mgmt) || s.ManagementServerId == mgmt).Select(s => s.Health));
    return Results.Ok(new
    {
        Counts = new { All = k.Total, k.Online, k.Warning, k.Offline },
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
}).RequireAuthorization(Roles.Admin);

app.MapGet("/api/servers/removed", () =>
{
    var removed = store.RemovedServers();
    if (removed.Count == 0) return [];
    var newest = FileSnapshotSource.Files(folder).OrderBy(f => f).LastOrDefault();
    var names = newest is null ? [] : FileSnapshotSource.Load(newest).ManagementServers.ToDictionary(m => m.Id, m => m.Name);
    return removed.Select(id => new { Id = id, Name = names.GetValueOrDefault(id, id) }).ToList();
});
app.MapPost("/api/servers/{id}/restore", (string id) => { store.SetRemoved(id, false); return Results.NoContent(); }).RequireAuthorization(Roles.Admin);

app.MapPost("/api/servers", (NewServer req, HttpContext ctx) =>
{
    if (string.IsNullOrWhiteSpace(req.Address)) return Results.BadRequest("Server address is missing");
    if (req.AuthType != "windows-current" && string.IsNullOrWhiteSpace(req.Username)) return Results.BadRequest("User name is missing");
    var c = store.AddConnection(req.Address, req.AuthType ?? "windows-current", req.AuthType == "windows-current" ? null : req.Username,
        req.AuthType == "windows-current" ? null : req.Password, req.SecureCommunication, req.RememberPassword, req.AutoLogin, CurrentUser(ctx));
    return Results.Ok(new { c.Id, c.Address, c.AuthType, c.AddedBy, UsernameStored = c.UsernameProtected is not null, PasswordStored = c.PasswordProtected is not null });
}).RequireAuthorization(Roles.Admin);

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

// ---------- last 24 hours (daily report)
DayReport Last24h()
{
    var inv = Inv();
    var end = inv.Latest.TakenAt;
    var changes = DailyReport.InWindow(inv.Changes, c => c.DetectedAt, end);
    var names = inv.Servers.Where(s => s.Kind == "management").ToDictionary(s => s.Id, s => s.Name);
    foreach (var c in changes) names.TryAdd(c.ManagementServerId, c.ManagementServerName ?? c.ManagementServerId);
    foreach (var a in inv.Alerts) names.TryAdd(a.ManagementServerId, a.ManagementServerName ?? a.ManagementServerId);
    var servers = DailyReport.PerManagementServer(names.Keys, changes.Select(c => (c.ManagementServerId, c.Type)), inv.Alerts.Select(a => a.ManagementServerId))
        .Select(s => new DayServer(s.ManagementServerId, names[s.ManagementServerId], s.Changes, s.TotalChanges, s.ActiveAlerts)).ToList();
    return new DayReport(DailyReport.WindowStart(end), end, DailyReport.CountByType(changes.Select(c => c.Type)), servers, inv.Alerts, changes);
}

app.MapGet("/api/last24h", () => Results.Ok(Last24h()));

var typeNames = new Dictionary<ChangeType, string>
{
    [ChangeType.Added] = "Added", [ChangeType.Removed] = "Removed", [ChangeType.WentOffline] = "Went offline", [ChangeType.BackOnline] = "Back online",
    [ChangeType.PossibleReplacement] = "Possibly replaced", [ChangeType.Moved] = "Moved", [ChangeType.FirmwareChanged] = "New firmware",
};
var kindNames = new Dictionary<ItemKind, string> { [ItemKind.Camera] = "Camera", [ItemKind.RecordingServer] = "Recording server", [ItemKind.ManagementServer] = "Management server" };
var severityNames = new Dictionary<string, string> { ["critical"] = "Critical", ["warning"] = "Warning" };

// One table with a "Section" column so Excel opens it as is: summary per management server, then the changes, then the active alerts.
app.MapGet("/api/last24h.csv", () =>
{
    var r = Last24h();
    var types = Enum.GetValues<ChangeType>();
    var blanks = new object?[types.Length + 2];
    object?[] Summary(string name, Dictionary<ChangeType, int> counts, int total, int alerts) =>
        [ "Summary", r.To, name, null, null, null, null, null, null, .. types.Select(t => (object?)counts[t]), total, alerts ];
    var rows = new List<object?[]>();
    rows.AddRange(r.Servers.Select(s => Summary(s.Name, s.Changes, s.TotalChanges, s.ActiveAlerts)));
    rows.Add(Summary("All management servers", r.ByType, r.Changes.Count, r.Alerts.Count));
    rows.AddRange(r.Changes.Select(c => (object?[])[ "Change", c.DetectedAt, c.ManagementServerName, c.RecordingServerName, kindNames[c.Kind], c.Name,
        typeNames[c.Type], c.Type == ChangeType.PossibleReplacement ? $"May have replaced {c.ReplacedId}" : c.DetailName ?? c.Detail, null, .. blanks ]));
    rows.AddRange(r.Alerts.Select(a => (object?[])[ "Alert", a.Since, a.ManagementServerName, a.Kind == ItemKind.RecordingServer ? a.Name : null,
        kindNames[a.Kind], a.Name, null, a.Message, severityNames.GetValueOrDefault(a.Severity, a.Severity), .. blanks ]));
    return Csv($"daily-report-{r.To:yyyy-MM-dd}.csv",
        "Section;Time;Management server;Recording server;Unit;Name;Type;Detail;Severity;" + string.Join(';', types.Select(t => typeNames[t])) + ";Total changes;Active alerts",
        rows);
});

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

public partial class Program { } // for WebApplicationFactory<Program> in Dashboard.Tests

record SetupRequest(string? Username, string? Password, string? Confirm);
record LoginRequest(string? Username, string? Password);
record NewUser(string? Username, string? Password, string? Role);
record NewPassword(string? Password);
record NewComment(string? Target, string? Text);
record DayServer(string Id, string Name, Dictionary<ChangeType, int> Changes, int TotalChanges, int ActiveAlerts);
record DayReport(DateTimeOffset From, DateTimeOffset To, Dictionary<ChangeType, int> ByType, List<DayServer> Servers, List<AlertView> Alerts, List<ChangeView> Changes);
record NewServer(string? Address, string? AuthType, string? Username, string? Password, bool SecureCommunication, bool RememberPassword, bool AutoLogin);
