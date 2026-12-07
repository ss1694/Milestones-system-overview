using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Dashboard.Tests;

/// <summary>The dashboard in memory, with its own empty data folder and the repo's demo snapshots.</summary>
public sealed class DashboardFactory : WebApplicationFactory<Program>
{
    public string DataFolder { get; } = Path.Combine(Path.GetTempPath(), "dashboard-tests-" + Guid.NewGuid().ToString("N"));

    public static string RepoPath(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MilestoneOverview.sln"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Repo root not found"), relative);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("DataFolder", DataFolder);
        builder.UseSetting("SnapshotFolder", RepoPath("demo-data"));
    }

    /// <summary>A browser-like client: keeps its own cookies, doesn't follow redirects.</summary>
    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { if (Directory.Exists(DataFolder)) Directory.Delete(DataFolder, recursive: true); } catch (IOException) { }
    }
}

public static class HttpExtensions
{
    /// <summary>Mutating calls are sent as JSON, like the browser app does (the API refuses anything else).</summary>
    public static Task<HttpResponseMessage> Send(this HttpClient client, HttpMethod method, string url, object? body = null) =>
        client.SendAsync(new HttpRequestMessage(method, url) { Content = JsonContent.Create(body ?? new { }) });

    public static Task<HttpResponseMessage> Post(this HttpClient client, string url, object? body = null) => client.Send(HttpMethod.Post, url, body);
}
