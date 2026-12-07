using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;

namespace Dashboard;

public static class Roles
{
    public const string Admin = "Admin";
    public const string Viewer = "Viewer";
    public static bool Valid(string? role) => role is Admin or Viewer;
}

/// <param name="PasswordHash">ASP.NET Core Identity hash (PBKDF2 with salt). The password itself is never stored.</param>
/// <param name="Stamp">Changes when the password is reset, so logins made with the old password stop working.</param>
public record AppUser(string Username, string Role, string PasswordHash, string Stamp, DateTimeOffset CreatedAt, string? CreatedBy);

public enum DeleteUserResult { Deleted, NotFound, Self, LastAdmin }

/// <summary>Dashboard logins, kept in users.json in the data folder. There is no built-in user: the first admin is made in Førstegangsoppsett.</summary>
public partial class UserStore(string folder)
{
    public const int MinPasswordLength = 10;
    const string FileName = "users.json";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    readonly PasswordHasher<AppUser> hasher = new();
    readonly object gate = new();
    string? dummyHash;

    [GeneratedRegex(@"^[\p{L}\p{N}._@-]{2,64}$")]
    private static partial Regex UsernamePattern();

    List<AppUser> Read()
    {
        var path = Path.Combine(folder, FileName);
        return File.Exists(path) ? JsonSerializer.Deserialize<List<AppUser>>(File.ReadAllText(path), Json) ?? [] : [];
    }

    void Write(List<AppUser> users)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, FileName);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(users, Json));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    static AppUser? FindIn(List<AppUser> users, string? username) =>
        users.FirstOrDefault(u => string.Equals(u.Username, username?.Trim(), StringComparison.OrdinalIgnoreCase));

    public bool Any() { lock (gate) return Read().Count > 0; }
    public List<AppUser> All() { lock (gate) return Read(); }
    public AppUser? Find(string? username) { lock (gate) return FindIn(Read(), username); }

    /// <summary>Norwegian error text for the UI, or null when the username and password are acceptable.</summary>
    public static string? Validate(string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(username) || !UsernamePattern().IsMatch(username.Trim()))
            return "The user name must be 2–64 characters: letters, digits, dot, hyphen, underscore or @";
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
            return $"The password must be at least {MinPasswordLength} characters";
        return null;
    }

    AppUser NewUser(string username, string password, string role, string? createdBy)
    {
        var u = new AppUser(username.Trim(), role, "", Guid.NewGuid().ToString("N"), DateTimeOffset.Now, createdBy);
        return u with { PasswordHash = hasher.HashPassword(u, password) };
    }

    /// <summary>Creates the first admin. Returns null if any user already exists (setup is only allowed once).</summary>
    public AppUser? CreateFirstAdmin(string username, string password)
    {
        if (Validate(username, password) is { } error) throw new ArgumentException(error);
        lock (gate)
        {
            var all = Read();
            if (all.Count > 0) return null;
            var u = NewUser(username, password, Roles.Admin, null);
            Write([u]);
            return u;
        }
    }

    public (AppUser? User, string? Error) Create(string? username, string? password, string? role, string createdBy)
    {
        if (Validate(username, password) is { } error) return (null, error);
        if (!Roles.Valid(role)) return (null, "Ukjent rolle");
        lock (gate)
        {
            var all = Read();
            if (FindIn(all, username) is not null) return (null, "Brukernavnet finnes allerede");
            var u = NewUser(username!, password!, role!, createdBy);
            all.Add(u);
            Write(all);
            return (u, null);
        }
    }

    /// <summary>The user if the password is right, otherwise null. Takes the same time whether or not the user exists.</summary>
    public AppUser? Verify(string? username, string? password)
    {
        if (string.IsNullOrEmpty(password)) return null;
        lock (gate)
        {
            var all = Read();
            var u = FindIn(all, username);
            if (u is null)
            {
                var dummy = new AppUser("", "", "", "", default, null);
                dummyHash ??= hasher.HashPassword(dummy, Guid.NewGuid().ToString());
                hasher.VerifyHashedPassword(dummy, dummyHash, password);
                return null;
            }
            var result = hasher.VerifyHashedPassword(u, u.PasswordHash, password);
            if (result == PasswordVerificationResult.Failed) return null;
            if (result == PasswordVerificationResult.SuccessRehashNeeded)
            {
                var i = all.IndexOf(u);
                all[i] = u = u with { PasswordHash = hasher.HashPassword(u, password) };
                Write(all);
            }
            return u;
        }
    }

    public string? SetPassword(string username, string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength) return $"The password must be at least {MinPasswordLength} characters";
        lock (gate)
        {
            var all = Read();
            var u = FindIn(all, username);
            if (u is null) return "Brukeren finnes ikke";
            var i = all.IndexOf(u);
            all[i] = u with { PasswordHash = hasher.HashPassword(u, password), Stamp = Guid.NewGuid().ToString("N") };
            Write(all);
            return null;
        }
    }

    public DeleteUserResult Delete(string username, string currentUser)
    {
        lock (gate)
        {
            var all = Read();
            var u = FindIn(all, username);
            if (u is null) return DeleteUserResult.NotFound;
            if (string.Equals(u.Username, currentUser, StringComparison.OrdinalIgnoreCase)) return DeleteUserResult.Self;
            if (u.Role == Roles.Admin && all.Count(x => x.Role == Roles.Admin) <= 1) return DeleteUserResult.LastAdmin;
            all.Remove(u);
            Write(all);
            return DeleteUserResult.Deleted;
        }
    }
}
