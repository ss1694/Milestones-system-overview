using System.Diagnostics;

namespace Dashboard;

/// <param name="Trigger">"schedule" or the user who pressed Collect now.</param>
public record CollectorRun(DateTimeOffset StartedAt, string Trigger, DateTimeOffset? FinishedAt = null, bool? Ok = null, string? Message = null);

/// <summary>
/// Runs the read-only collector script (Export-MilestoneSnapshot.ps1) from inside the dashboard, on the interval set
/// under Settings, so no Windows scheduled task is needed. One run at a time; a run that is still going is never
/// started twice. The script runs as the same Windows account as the dashboard, so that account needs read access in
/// Milestone (see README-WINDOWS-SERVER.md).
/// </summary>
public class CollectorRunner
{
    readonly ILogger log;
    readonly string snapshotFolder;
    readonly Func<RefreshSettings> settings;
    readonly Func<DateTimeOffset> newestSnapshot;
    readonly TimeSpan timeout;
    readonly string extraArguments;
    readonly object gate = new();

    public string ScriptPath { get; }
    public string ConfigPath { get; }
    public string PowerShell { get; }
    public CollectorRun? Current { get; private set; }
    public CollectorRun? Last { get; private set; }

    public CollectorRunner(IConfiguration cfg, string snapshotFolder, Func<RefreshSettings> settings, Func<DateTimeOffset> newestSnapshot, ILogger log)
    {
        static string Full(string p) => Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(AppContext.BaseDirectory, p));
        // Unless set, look for a "collector" folder next to Dashboard.exe, then one level up
        // (C:\MilestoneDashboard\app-win-x64\Dashboard.exe with C:\MilestoneDashboard\collector\).
        static string Find(string file) => new[] { Full(Path.Combine("collector", file)), Full(Path.Combine("..", "collector", file)) }
            .FirstOrDefault(File.Exists) ?? Full(Path.Combine("..", "collector", file));
        ScriptPath = cfg["Collector:ScriptPath"] is { Length: > 0 } sp ? Full(sp) : Find("Export-MilestoneSnapshot.ps1");
        ConfigPath = cfg["Collector:ConfigPath"] is { Length: > 0 } cp ? Full(cp) : Find("servers.json");
        PowerShell = cfg["Collector:PowerShellPath"] ?? @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";
        extraArguments = cfg["Collector:ExtraArguments"] ?? "";
        timeout = TimeSpan.FromMinutes(Math.Max(1, cfg.GetValue("Collector:TimeoutMinutes", 30)));
        this.snapshotFolder = snapshotFolder;
        this.settings = settings;
        this.newestSnapshot = newestSnapshot;
        this.log = log;
    }

    /// <summary>Null when the collector can run here, otherwise why not (shown under Settings).</summary>
    public string? NotAvailableReason =>
        !File.Exists(PowerShell) ? $"PowerShell not found: {PowerShell}"
        : !File.Exists(ScriptPath) ? $"Collector script not found: {ScriptPath}"
        : !File.Exists(ConfigPath) ? $"Server list not found: {ConfigPath} (copy servers.example.json to servers.json)"
        : null;

    /// <summary>When the next scheduled run is due (null when timed collection is off or can't run).</summary>
    public DateTimeOffset? NextRun
    {
        get
        {
            var every = settings().CollectEveryMinutes;
            if (every <= 0 || NotAvailableReason is not null) return null;
            var newest = newestSnapshot();
            var last = Last?.StartedAt is { } t && t > newest ? t : newest;
            return last == DateTimeOffset.MinValue ? DateTimeOffset.Now : last.AddMinutes(every);
        }
    }

    /// <summary>Starts a run in the background. Returns null when started, otherwise why not.</summary>
    public string? TryStart(string trigger)
    {
        if (NotAvailableReason is { } why) return why;
        lock (gate)
        {
            if (Current is not null) return $"A collection is already running (started {Current.StartedAt:HH:mm:ss}).";
            // Snapshot files are named by the minute, so a second run within a minute would overwrite the first.
            if (Last is not null && DateTimeOffset.Now - Last.StartedAt < TimeSpan.FromSeconds(60))
                return "A collection ran less than a minute ago. Try again in a moment.";
            Current = new CollectorRun(DateTimeOffset.Now, trigger);
        }
        _ = Task.Run(() => Run(Current));
        return null;
    }

    /// <summary>Checks every 15 seconds whether a timed run is due.</summary>
    public async Task Loop(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stop))
        {
            try
            {
                if (Current is null && NextRun is { } due && due <= DateTimeOffset.Now) TryStart("schedule");
            }
            catch (Exception e) { log.LogWarning("Timed collection check failed: {Error}", e.Message); }
        }
    }

    async Task Run(CollectorRun run)
    {
        var tail = new Queue<string>();
        void Keep(string? line) { if (string.IsNullOrWhiteSpace(line)) return; lock (tail) { tail.Enqueue(line); if (tail.Count > 5) tail.Dequeue(); } }
        bool ok = false;
        string message;
        try
        {
            var psi = new ProcessStartInfo(PowerShell)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(ScriptPath)!,
            };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", ScriptPath,
                         "-ConfigPath", ConfigPath, "-OutputFolder", snapshotFolder })
                psi.ArgumentList.Add(a);
            foreach (var a in extraArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)) psi.ArgumentList.Add(a);

            log.LogInformation("Collector started ({Trigger})", run.Trigger);
            using var p = Process.Start(psi)!;
            p.OutputDataReceived += (_, e) => Keep(e.Data);
            p.ErrorDataReceived += (_, e) => Keep(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            using var cts = new CancellationTokenSource(timeout);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                p.Kill(entireProcessTree: true);
                throw new TimeoutException($"Stopped after {timeout.TotalMinutes:0} minutes");
            }
            ok = p.ExitCode == 0;
            string last; lock (tail) last = string.Join(" · ", tail);
            message = ok ? "OK" : $"Exit code {p.ExitCode}. {last}".Trim();
        }
        catch (Exception e) { message = e.Message; }

        var done = run with { FinishedAt = DateTimeOffset.Now, Ok = ok, Message = message };
        if (ok) log.LogInformation("Collector finished in {Seconds:0} s", (done.FinishedAt!.Value - run.StartedAt).TotalSeconds);
        else log.LogWarning("Collector failed: {Message}", message);
        lock (gate) { Last = done; Current = null; }
    }
}
