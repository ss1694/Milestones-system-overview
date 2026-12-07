using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Dashboard.Tests;

public class AuthTests : IDisposable
{
    const string AdminPassword = "admin-passord-123";
    const string ViewerPassword = "leser-passord-456";
    readonly DashboardFactory factory = new();

    public void Dispose() => factory.Dispose();

    async Task<HttpClient> SetUpAdmin()
    {
        var admin = factory.Browser();
        var r = await admin.Post("/api/setup", new { username = "driftsadmin", password = AdminPassword, confirm = AdminPassword });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return admin;
    }

    async Task<HttpClient> LogIn(string username, string password)
    {
        var client = factory.Browser();
        var r = await client.Post("/api/login", new { username, password });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return client;
    }

    async Task<HttpClient> SetUpViewer(HttpClient admin)
    {
        var r = await admin.Post("/api/users", new { username = "kari", password = ViewerPassword, role = "Viewer" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await LogIn("kari", ViewerPassword);
    }

    static async Task<JsonElement> Json(HttpResponseMessage r) => await r.Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public async Task Unauthenticated_api_returns_401_json_not_a_redirect()
    {
        var anon = factory.Browser();
        var before = await anon.GetAsync("/api/dashboard"); // no users yet
        Assert.Equal(HttpStatusCode.Unauthorized, before.StatusCode);

        await SetUpAdmin();
        var after = await anon.GetAsync("/api/dashboard");
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        Assert.Equal("application/json", after.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/comments")).StatusCode);
    }

    [Fact]
    public async Task Pages_lead_to_setup_first_then_to_login()
    {
        var anon = factory.Browser();
        var r = await anon.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/setup.html", r.Headers.Location?.OriginalString);
        Assert.Equal("/setup.html", (await anon.GetAsync("/login.html")).Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/setup.html")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/favicon.svg")).StatusCode);

        await SetUpAdmin();
        Assert.Equal("/login.html", (await anon.GetAsync("/")).Headers.Location?.OriginalString);
        Assert.Equal("/login.html", (await anon.GetAsync("/app.js")).Headers.Location?.OriginalString);
        Assert.Equal("/login.html", (await anon.GetAsync("/setup.html")).Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/login.html")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/app.css")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/auth.js")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/favicon.ico")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/favicon.svg")).StatusCode);
    }

    [Fact]
    public async Task Setup_creates_admin_and_is_refused_the_second_time()
    {
        var admin = await SetUpAdmin();
        var me = await Json(await admin.GetAsync("/api/me"));
        Assert.Equal("driftsadmin", me.GetProperty("username").GetString());
        Assert.Equal("Admin", me.GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/dashboard")).StatusCode);

        var again = await factory.Browser().Post("/api/setup", new { username = "inntrenger", password = "et-annet-passord", confirm = "et-annet-passord" });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.Browser().Post("/api/login", new { username = "inntrenger", password = "et-annet-passord" })).StatusCode);
    }

    [Theory]
    [InlineData("kort", "kort")]                           // under 10 characters
    [InlineData("langt-nok-passord", "annet-langt-passord")] // confirm differs
    public async Task Setup_rejects_short_or_unconfirmed_password(string password, string confirm)
    {
        var r = await factory.Browser().Post("/api/setup", new { username = "driftsadmin", password, confirm });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.False(File.Exists(Path.Combine(factory.DataFolder, "users.json")));
    }

    [Fact]
    public async Task Login_with_wrong_password_fails()
    {
        await SetUpAdmin();
        var client = factory.Browser();
        var r = await client.Post("/api/login", new { username = "driftsadmin", password = "feil-passord-000" });
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.Post("/api/login", new { username = "finnes-ikke", password = AdminPassword })).StatusCode);

        await LogIn("driftsadmin", AdminPassword); // the right one works
    }

    [Fact]
    public async Task Logout_ends_the_session()
    {
        var admin = await SetUpAdmin();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Post("/api/logout")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task Auth_cookie_is_httponly_and_samesite_strict()
    {
        var r = await factory.Browser().Post("/api/setup", new { username = "driftsadmin", password = AdminPassword, confirm = AdminPassword });
        var cookie = Assert.Single(r.Headers.GetValues("Set-Cookie"), c => c.StartsWith("MilestoneOverview.Auth="));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Admin_can_create_viewer()
    {
        var admin = await SetUpAdmin();
        var viewer = await SetUpViewer(admin);
        var me = await Json(await viewer.GetAsync("/api/me"));
        Assert.Equal("kari", me.GetProperty("username").GetString());
        Assert.Equal("Viewer", me.GetProperty("role").GetString());

        var list = await Json(await admin.GetAsync("/api/users"));
        Assert.Equal(["driftsadmin", "kari"], list.EnumerateArray().Select(u => u.GetProperty("username").GetString()));
        Assert.DoesNotContain("passwordHash", list.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Post("/api/users", new { username = "KARI", password = ViewerPassword, role = "Viewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Post("/api/users", new { username = "ola", password = "kort", role = "Viewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Post("/api/users", new { username = "ola", password = ViewerPassword, role = "Root" })).StatusCode);
    }

    [Fact]
    public async Task Viewer_gets_403_on_admin_endpoints()
    {
        var admin = await SetUpAdmin();
        var viewer = await SetUpViewer(admin);

        var add = await viewer.Post("/api/servers", new { address = "mgmt99.domene.local", authType = "windows-current" });
        Assert.Equal(HttpStatusCode.Forbidden, add.StatusCode);
        Assert.Equal("application/json", add.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Post("/api/users", new { username = "ola", password = ViewerPassword, role = "Admin" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Send(HttpMethod.Delete, "/api/users/driftsadmin")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Send(HttpMethod.Delete, "/api/servers/whatever")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.Post("/api/servers/whatever/restore")).StatusCode);
        Assert.False(File.Exists(Path.Combine(factory.DataFolder, "servers.json")));

        // read-only is fine
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/servers?kind=management")).StatusCode);
    }

    [Fact]
    public async Task Added_server_records_the_logged_in_admin()
    {
        var admin = await SetUpAdmin();
        var r = await admin.Post("/api/servers", new { address = "mgmt99.domene.local", authType = "windows-current" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("driftsadmin", (await Json(r)).GetProperty("addedBy").GetString());
    }

    [Fact]
    public async Task Viewer_can_comment_and_the_comment_has_the_viewers_username()
    {
        var admin = await SetUpAdmin();
        var viewer = await SetUpViewer(admin);
        var r = await viewer.Post("/api/comments", new { target = "change:abc", text = "Byttet kamera i dag" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var c = await Json(r);
        Assert.Equal("kari", c.GetProperty("createdBy").GetString());

        var id = c.GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await viewer.Send(HttpMethod.Delete, $"/api/comments/{id}")).StatusCode);
    }

    [Fact]
    public async Task Editing_a_comment_records_the_editor_in_the_history()
    {
        var admin = await SetUpAdmin();
        var viewer = await SetUpViewer(admin);
        var created = await Json(await admin.Post("/api/comments", new { target = "change:abc", text = "Første" }));
        var id = created.GetProperty("id").GetString();

        var edited = await Json(await viewer.Send(HttpMethod.Put, $"/api/comments/{id}", new { text = "Andre" }));
        Assert.Equal("kari", edited.GetProperty("updatedBy").GetString());

        var again = await Json(await admin.Send(HttpMethod.Put, $"/api/comments/{id}", new { text = "Tredje" }));
        var history = again.GetProperty("history").EnumerateArray().ToList();
        Assert.Equal(["Første", "Andre"], history.Select(h => h.GetProperty("text").GetString()));
        Assert.Equal(["driftsadmin", "kari"], history.Select(h => h.GetProperty("changedBy").GetString()));
        Assert.Equal("driftsadmin", again.GetProperty("updatedBy").GetString());
    }

    [Fact]
    public async Task Password_is_not_stored_in_plaintext()
    {
        var admin = await SetUpAdmin();
        await SetUpViewer(admin);
        var file = await File.ReadAllTextAsync(Path.Combine(factory.DataFolder, "users.json"));
        Assert.Contains("driftsadmin", file);
        Assert.DoesNotContain(AdminPassword, file);
        Assert.DoesNotContain(ViewerPassword, file);
    }

    [Fact]
    public async Task Admin_cannot_delete_self_or_the_last_admin_but_can_delete_others()
    {
        var admin = await SetUpAdmin();
        var viewer = await SetUpViewer(admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Send(HttpMethod.Delete, "/api/users/driftsadmin")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Send(HttpMethod.Delete, "/api/users/kari")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await viewer.GetAsync("/api/dashboard")).StatusCode); // deleted user is logged out
        Assert.Equal(HttpStatusCode.NotFound, (await admin.Send(HttpMethod.Delete, "/api/users/kari")).StatusCode);
    }

    [Fact]
    public async Task Password_reset_ends_existing_sessions_and_the_new_password_works()
    {
        var admin = await SetUpAdmin();
        var viewer = await SetUpViewer(admin);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Send(HttpMethod.Put, "/api/users/kari/password", new { password = "helt-nytt-passord" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await viewer.GetAsync("/api/me")).StatusCode);
        await LogIn("kari", "helt-nytt-passord");
    }

    [Fact]
    public async Task Mutating_api_calls_must_be_json()
    {
        var admin = await SetUpAdmin();
        var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["target"] = "change:abc", ["text"] = "hei" });
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await admin.PostAsync("/api/comments", form)).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await admin.DeleteAsync("/api/servers/whatever")).StatusCode);
        Assert.False(File.Exists(Path.Combine(factory.DataFolder, "comments.json")));
    }
}
