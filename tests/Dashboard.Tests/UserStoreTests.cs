namespace Dashboard.Tests;

public class UserStoreTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "userstore-tests-" + Guid.NewGuid().ToString("N"));
    readonly UserStore store;

    public UserStoreTests() => store = new UserStore(folder);

    public void Dispose() { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }

    [Fact]
    public void Starts_with_no_users()
    {
        Assert.False(store.Any());
        Assert.Empty(store.All());
    }

    [Fact]
    public void Password_is_hashed_with_salt_and_verifies()
    {
        store.CreateFirstAdmin("admin", "samme-passord-1");
        store.Create("ola", "samme-passord-1", Roles.Viewer, "admin");
        var a = store.Find("admin")!;
        var o = store.Find("ola")!;

        Assert.DoesNotContain("samme-passord-1", File.ReadAllText(Path.Combine(folder, "users.json")));
        Assert.NotEqual(a.PasswordHash, o.PasswordHash); // salted
        Assert.Equal("ola", store.Verify("OLA", "samme-passord-1")?.Username);
        Assert.Null(store.Verify("ola", "feil-passord-22"));
        Assert.Null(store.Verify("ola", ""));
        Assert.Null(store.Verify("finnes-ikke", "samme-passord-1"));
    }

    [Fact]
    public void First_admin_can_only_be_created_once()
    {
        Assert.NotNull(store.CreateFirstAdmin("admin", "langt-passord-1"));
        Assert.Null(store.CreateFirstAdmin("admin2", "langt-passord-2"));
        Assert.Equal(Roles.Admin, Assert.Single(store.All()).Role);
    }

    [Theory]
    [InlineData("ola", "123456789", "at least 10 characters")]
    [InlineData("", "langt-passord-1", "The user name")]
    [InlineData("o la", "langt-passord-1", "The user name")]
    public void Rejects_bad_usernames_and_short_passwords(string username, string password, string expected)
    {
        var (u, error) = store.Create(username, password, Roles.Viewer, "admin");
        Assert.Null(u);
        Assert.Contains(expected, error);
        Assert.Throws<ArgumentException>(() => store.CreateFirstAdmin(username, password));
    }

    [Fact]
    public void Cannot_delete_self_or_last_admin()
    {
        store.CreateFirstAdmin("admin", "langt-passord-1");
        store.Create("ola", "langt-passord-2", Roles.Viewer, "admin");
        Assert.Equal(DeleteUserResult.Self, store.Delete("admin", "admin"));
        Assert.Equal(DeleteUserResult.LastAdmin, store.Delete("admin", "ola"));
        Assert.Equal(DeleteUserResult.NotFound, store.Delete("per", "admin"));
        Assert.Equal(DeleteUserResult.Deleted, store.Delete("ola", "admin"));
    }

    [Fact]
    public void Set_password_changes_hash_and_stamp()
    {
        store.CreateFirstAdmin("admin", "langt-passord-1");
        var before = store.Find("admin")!;
        Assert.Null(store.SetPassword("admin", "nytt-passord-22"));
        var after = store.Find("admin")!;
        Assert.NotEqual(before.Stamp, after.Stamp);
        Assert.Null(store.Verify("admin", "langt-passord-1"));
        Assert.NotNull(store.Verify("admin", "nytt-passord-22"));
        Assert.NotNull(store.SetPassword("admin", "kort"));
    }
}
