# Milestone Overview Dashboard – Windows Server handover

Package date: 19 November 2026 (updated with the Milestone collector). Written for the IT admin who installs it.

## 1. What's in this package

| Folder / file | What it is |
|---|---|
| `README-WINDOWS-SERVER.md` | This file. |
| `app-win-x64/` | The ready-to-run dashboard for 64-bit Windows. Self-contained: the .NET 8 runtime is included, so **you do not need to install .NET** on the server. Start it with `Dashboard.exe`. |
| `app-win-x64/demo-data/` | Six made-up snapshots (6 management servers, 200 recording servers, 13,000 cameras). Not real customer data. |
| `app-win-x64/wwwroot/` | The web pages (plain HTML/JS, no internet needed). |
| `app-win-x64/appsettings.json` | Settings (address/port, snapshot folder). |
| `collector/` | `Export-MilestoneSnapshot.ps1`, a read-only PowerShell script that reads your Milestone servers and writes snapshot files for the dashboard, plus `servers.example.json`. See section 10. |
| `source/` | The full source code (C# / .NET 8, ASP.NET Core), tests and sample files, if you want to review or rebuild it. |

The package contains **no user accounts, passwords or encryption keys.** These are created fresh on your server the first time the dashboard runs.

## 2. What it is, and what it isn't (yet)

- A read-only web dashboard for several Milestone XProtect management servers: inventory (management servers → recording servers → cameras), status (online / warning / offline, unstable cameras), CPU/RAM/disk gauges, change history ("what changed since last check"), alerts, a "last 24 hours" report with CSV export, and comments per camera/server.
- It runs **fully offline**. It makes no internet connections.
- The screens are in Norwegian.
- **Out of the box it shows demo data.** The dashboard program itself does not talk to Milestone. Real data comes from the included collector script (section 10), which reads Milestone with the MilestonePSTools PowerShell module and drops snapshot files in a folder the dashboard reads. **The collector has not yet been tested against a real Milestone system** – please run it by hand first.
- The **Add server** form in the dashboard only saves an address and login (encrypted) for later; it does **not** connect. Use `collector\servers.json` for the collector instead.
- CPU, RAM, disk, uptime and Windows version are read from each server's Windows performance counters, the same source Milestone's System Monitor uses (Milestone has no API for them). If a server can't be read, its gauges stay empty. See section 10, step 2.
- By design it **never changes anything in Milestone**. The collector script only reads.
- Logins are the dashboard's own local users (Admin / Viewer). Active Directory / Windows login to the dashboard is not built.
- There is no database yet. History comes from snapshot files (see section 9).

## 3. Requirements

- Windows Server 2025 (or any 64-bit Windows Server 2016 or later / Windows 10/11), x64.
- No .NET installation, no internet access, no SQL Server needed for this version.
- About 250 MB of disk for the app folder, plus space for its data folder (small) and snapshot files.
- A local administrator account to install it as a service and open the firewall port.

## 4. Install

1. **Unblock the zip first.** If the zip came by email or download, right-click it → **Properties** → tick **Unblock** → **OK** (or in PowerShell: `Unblock-File .\Milestone-Dashboard-Handover-2026-11-19.zip`). Then extract it.
2. Copy the **contents** of `app-win-x64` to a folder on the server, for example `C:\MilestoneDashboard`. Pick a folder the service account can write to (the app creates a `data` subfolder there). Avoid `C:\Program Files` unless you run it as a service under LocalSystem.
3. **Choose the address and port.** Open `C:\MilestoneDashboard\appsettings.json` and change the `Urls` line:
   - Default: `"Urls": "http://localhost:5080"` – only reachable from the server itself.
   - Reachable from other PCs on the network: `"Urls": "http://0.0.0.0:5080"` (or the server's own IP, e.g. `"http://10.0.0.15:5080"`).

   **Important:** because `Urls` is set in `appsettings.json`, the `ASPNETCORE_URLS` environment variable is **ignored**. Change the address in `appsettings.json`, or start the program with `--urls`, e.g. `Dashboard.exe --urls http://0.0.0.0:5080` (the command-line value wins over the file).
4. **Test run by hand.** Open PowerShell **in the app folder** and run:
   ```powershell
   cd C:\MilestoneDashboard
   .\Dashboard.exe
   ```
   Wait for `Now listening on: http://...:5080`, then open that address in a browser on the server. Stop with **Ctrl + C**.

   Always start it from inside its folder when running by hand. If you start it from another folder, it won't find `appsettings.json` and will put its `data` folder in the current folder. (As a Windows service this is handled automatically.)

### Install as a Windows service

Run in an **elevated** PowerShell (Run as administrator). Either:

```powershell
New-Service -Name "MilestoneDashboard" -DisplayName "Milestone Overview Dashboard" `
  -BinaryPathName '"C:\MilestoneDashboard\Dashboard.exe"' -StartupType Automatic
Start-Service MilestoneDashboard
```

or with `sc.exe` (the space after each `=` is required):

```powershell
sc.exe create MilestoneDashboard binPath= "\"C:\MilestoneDashboard\Dashboard.exe\"" start= auto DisplayName= "Milestone Overview Dashboard"
sc.exe start MilestoneDashboard
```

- The service runs as **LocalSystem** by default. As a service, the app uses its own folder as its working folder, so `appsettings.json` and `data\` are found in `C:\MilestoneDashboard`.
- To stop / remove: `Stop-Service MilestoneDashboard` then `sc.exe delete MilestoneDashboard`.
- To run under a dedicated service account instead, give that account Modify rights on `C:\MilestoneDashboard` and set it on the service (`services.msc` → Log On).

### Open the firewall port

Only needed if other PCs should reach it:

```powershell
New-NetFirewallRule -DisplayName "Milestone Dashboard (TCP 5080)" -Direction Inbound -Protocol TCP -LocalPort 5080 -Action Allow -Profile Domain
```

Then browse from a PC on the network to `http://<server-name-or-ip>:5080`.

## 5. First run: create the admin

There is **no built-in user and no default password.**

1. Open the dashboard. The first time it shows **First-time setup**.
2. Choose an admin username and a password of **at least 10 characters**, type it twice, click **Opprett administrator**. You are now logged in as Admin. The setup page is then closed for good.
3. To add more people: left menu **Users** (Admins only) → **New user** → user name, password (10+ characters), role **Admin** or **Viewer** → **Create user**.

Roles:
- **Admin**: everything, plus adding/removing servers and managing users.
- **Viewer**: sees all screens and exports, can write comments; cannot change servers or users.

Logins expire after 8 hours without use. Passwords are stored only as salted hashes (ASP.NET Core Identity), never in plain text and never logged.

## 6. Where data lives, and how to reset

Everything the dashboard stores is in `C:\MilestoneDashboard\data\` (change with the `DataFolder` setting, e.g. `"DataFolder": "D:\\DashboardData"` in `appsettings.json`):

| File | Contents |
|---|---|
| `users.json` | Dashboard users and password hashes. |
| `comments.json` | Comments and their edit history. |
| `servers.json` | Servers added with "Add server" (login details encrypted). |
| `removed-servers.json` | Servers an admin has hidden. |
| `settings.json` | Collection interval and screen refresh (Settings page). |
| `keys\` | Encryption keys. On Windows they are protected with DPAPI (machine key), so a copied data folder can't be decrypted on another machine. |

- **Forgotten admin password / start over with users:** stop the service, delete `data\users.json`, start it again → First-time setup appears. Comments and servers are kept.
- **Full reset:** stop the service, delete the whole `data` folder, start again.
- Don't delete `data\keys` on its own: everyone gets logged out and saved server logins can no longer be decrypted.
- **Backup:** copy the `data` folder while the service is stopped. Because of DPAPI, encrypted server logins in it only work on the same server.

## 7. HTTPS (recommended before real use)

Over plain HTTP, the **login password and the login cookie travel unencrypted** on the network. The cookie is marked Secure automatically when the site is opened over HTTPS. Until you have a certificate, keep it on `localhost` or a trusted management network.

When you have a certificate (e.g. from your internal AD Certificate Services), configure HTTPS in `appsettings.json`. **Remove the `"Urls"` line** and add a `Kestrel` section. Using a certificate installed in the Local Computer certificate store (no password in the file):

```json
{
  "Logging": { "LogLevel": { "Default": "Information", "Microsoft.AspNetCore": "Warning" } },
  "SnapshotFolder": "demo-data",
  "Kestrel": {
    "Endpoints": {
      "Https": {
        "Url": "https://0.0.0.0:5443",
        "Certificate": {
          "Subject": "dashboard.yourdomain.local",
          "Store": "My",
          "Location": "LocalMachine",
          "AllowInvalid": false
        }
      }
    }
  }
}
```

Or from a `.pfx` file: replace the `Certificate` block with `{ "Path": "C:\\certs\\dashboard.pfx", "Password": "..." }` (then protect the file with NTFS permissions). The service account must be able to read the certificate's private key (LocalSystem can). Open the new port in the firewall and restart the service.

## 8. Logs and troubleshooting

- **Logs:** when run by hand, logs go to the console window. As a service, warnings and errors go to **Event Viewer → Windows Logs → Application**. There is no log file yet.
- **Service starts then stops:** run `.\Dashboard.exe` by hand in the folder to see the error. The most common cause is that the port is already in use – pick another port in `Urls`.
- **"Address already in use":** check with `netstat -ano | findstr :5080`.
- **Works on the server, not from other PCs:** `Urls` is still `localhost`, or the firewall rule is missing.
- **Windows says the app is blocked / SmartScreen warning:** the zip wasn't unblocked before extracting (see step 1), or right-click `Dashboard.exe` → Properties → Unblock. The exe is not code-signed.
- **"Access denied" writing to data:** the service account needs write access to the app folder (or set `DataFolder` to a writable folder).
- **Login page keeps coming back:** the browser must accept cookies for this site. After deleting a user or resetting a password, that user's existing logins end.
- **Empty dashboard:** `SnapshotFolder` points to a folder with no `snapshot-*.json` / `snapshot-*.json.gz` files.

## 9. History and retention

- Today there is no database. The dashboard reads **every** `snapshot-*.json` or `snapshot-*.json.gz` file in the `SnapshotFolder` (default `demo-data` next to the exe) and builds the change history from them. Nothing is deleted automatically; to limit history, remove old snapshot files.
- You can test with your own data: put snapshot files in the same format as `source/fixtures/` in a folder and set `"SnapshotFolder": "D:\\Snapshots"`. The dashboard picks up new files without a restart.
- **Keep the number of snapshot files modest for now.** The dashboard loads every file into memory and rebuilds its view each time a new file arrives. Measured: 96 snapshots of 13,000 cameras used about 1.1 GB of RAM and took about 2.6 seconds to rebuild. A month of 15-minute snapshots (about 2,900 files) would need far more memory. Until there is a database, run the collector **hourly** and keep **7 days** (the script's default, `-RetentionDays 7`): about 168 files.
- Planned: storing about one month of history in a local database (SQL Server Express).

## 10. Connecting to your Milestone system

**Status: written against the documented MilestonePSTools commands and tested with simulated Milestone data only. It has not yet been run against a real XProtect system.** Run it by hand first and send us the log if anything looks wrong.

### How it works

```
Milestone management servers (8)  --(read-only, MilestonePSTools)-->  Export-MilestoneSnapshot.ps1
      --> C:\MilestoneDashboard\snapshots\snapshot-2026-11-20-0900.json.gz  --> dashboard (SnapshotFolder)
```

A Windows Scheduled Task runs `collector\Export-MilestoneSnapshot.ps1` as an AD service account. Each run it:

1. Logs in to each management server in `servers.json` with `Connect-ManagementServer` (Windows/AD login as the account running the task – no password in any file).
2. Reads the management server, all recording servers, the **enabled** hardware and **enabled** cameras (`Get-VmsManagementServer`, `Get-VmsRecordingServer`, `Get-VmsHardware`, `Get-VmsCamera`).
3. Reads live status from the Event Server (`Get-ItemState`). A camera is **online** when its state is "Responding", otherwise **offline**.
4. Logs out (`Disconnect-ManagementServer`) and moves on to the next server.
5. Writes **one** file, `snapshot-yyyy-MM-dd-HHmm.json.gz`, covering all servers, and deletes snapshot files older than `-RetentionDays` (default 7) in that folder only.

It is **read-only**: it uses only `Connect-`, `Get-` and `Disconnect-` Milestone commands and never changes Milestone configuration. It needs no internet.

What it fills in: management server name, version and computer name; recording server name and host name; camera ID, name, recording server, online/offline, hardware model and IP (from the hardware address). With `-IncludeHardwareDetails` also MAC address and firmware (one extra call per hardware device, so slower – try it on one server first).

What stays empty with real data: device pack, recording server version, camera resolution, and the "unstable" camera status. Versions are shown as Milestone reports them (e.g. `23.3.0.1`).

IDs: recording servers and cameras use their Milestone GUIDs, so a renamed camera is not "removed + added". Each management server is identified by the host name you write in `servers.json` – don't change that address later, or it shows up as a new server.

If a management server can't be reached, it is shown as **offline** (with an alert) and its recording servers and cameras are kept from its last successful run (stored in `collector\state\`), so you don't get thousands of "removed" cameras. The script then exits with code 1.

Recording server online/offline: its Event Server state if reported, otherwise "online if at least one of its cameras responds".

### Step 1: Install MilestonePSTools offline

Requirements on the server that runs the collector: Windows PowerShell 5.1 (built into Windows Server 2025), .NET Framework 4.7.2 or later, PowerShell in Full Language mode, and an execution policy that isn't `Restricted`. It can be the dashboard server; it doesn't need to be a Milestone server, but it must reach the management servers (and the Event Server) on the network, like the Management Client does.

On a PC **with** internet (Windows PowerShell 5.1):

```powershell
Save-Module -Name MilestonePSTools -Path C:\Temp\PSModules
```

This saves the module folder `MilestonePSTools` (about 180 MB; recent versions include the MIP SDK files). Copy the folder(s) in `C:\Temp\PSModules` to the air-gapped server, into:

```
C:\Program Files\WindowsPowerShell\Modules\
```

Then on the server, in PowerShell:

```powershell
Get-ChildItem 'C:\Program Files\WindowsPowerShell\Modules\MilestonePSTools' -Recurse | Unblock-File
Import-Module MilestonePSTools
Get-Command Connect-ManagementServer   # should list the command
```

### Step 2: Service account and Milestone rights

1. Create (or pick) an AD service account, e.g. `DOMAIN\svc-milestone-ro`.
2. In Milestone Management Client, add it to a role that can **read** the management server, recording servers, hardware and cameras (on each of the 8 management servers, or via your usual role setup). It does not need rights to change anything.
3. On the collector server, the account needs the "Log on as a batch job" right (normally granted when you register the scheduled task with its password) and Modify rights on `C:\MilestoneDashboard\collector` (for its `logs` and `state` folders) and `C:\MilestoneDashboard\snapshots`.
4. **For CPU, RAM, disk and uptime** (optional; without it these gauges stay empty and everything else works). On every management and recording server:
   - add the account to the local group **Performance Monitor Users** (read-only access to performance counters),
   - make sure the **Remote Registry** service is running (Windows uses it for remote performance counters),
   - allow the firewall rule group **Performance Logs and Alerts** and **Windows Remote Management** from the dashboard server,
   - for total memory and Windows version, the account needs remote WMI/CIM read access (for example the local group **Remote Management Users**, or WMI namespace `root\cimv2` read rights).

   Test from the dashboard server, as the service account: `Get-Counter -ComputerName REC01 -Counter '\Processor(_Total)\% Processor Time'` and `Get-CimInstance Win32_OperatingSystem -ComputerName REC01`. The collector log shows "Server health: read X of Y servers". It gives up after 180 seconds per run (`-ServerHealthTimeoutSeconds`), and `-SkipServerHealth` turns it off.

### Step 3: List your management servers

Copy `collector\servers.example.json` to `collector\servers.json` and list all 8:

```json
[
  { "address": "http://mgmt01.yourdomain.local", "name": "MGMT-01" },
  { "address": "http://mgmt02.yourdomain.local", "name": "MGMT-02" }
]
```

Use the same address you use in Management Client (`https://` if you use encrypted connections; add `-SecureOnly` to require it). `name` is only used if the server can't be reached on the first run.

### Step 4: Run it once by hand

Open PowerShell **as the service account** (Shift + right-click PowerShell → Run as different user), then:

```powershell
cd C:\MilestoneDashboard\collector
.\Export-MilestoneSnapshot.ps1 -ConfigPath .\servers.json -OutputFolder C:\MilestoneDashboard\snapshots
```

Check the output and `collector\logs\collector-<date>.log`: one line per management server with its number of recording servers and cameras, and how long it took. Note the total time; the scheduled interval must be longer. (To test with your own login first, add `-Credential (Get-Credential)`.)

### Step 5: Point the dashboard at the snapshot folder

In `C:\MilestoneDashboard\appsettings.json` change:

```json
"SnapshotFolder": "C:\\MilestoneDashboard\\snapshots"
```

(double backslashes in JSON), then restart the service: `Restart-Service MilestoneDashboard`. The demo data is no longer shown. The service account running the dashboard (LocalSystem by default) needs read access to that folder.

New snapshots are picked up within a couple of seconds, and open pages redraw by themselves (Settings → *Check for new data every … seconds*, default 30).

### Step 6: Let the dashboard run the collector (no scheduled task)

Since the 7 Dec 2026 update the dashboard runs the collector itself, on the interval set under **Settings → Collect new data every … minutes** (default 5, 0 = off). An Admin can also press **⟳ Collect now**. A run that is still going is never started twice, and a run that takes longer than `Collector:TimeoutMinutes` (default 30) is stopped.

1. **Run the dashboard service as the service account**, because the collector runs as the same Windows account as the dashboard and needs read access in Milestone. In `services.msc` → *Milestone Overview Dashboard* → *Log On* → *This account*: `DOMAIN\svc-milestone-ro` and its password, then restart the service. (Or `sc.exe config MilestoneDashboard obj= "DOMAIN\svc-milestone-ro" password= "…"` in an elevated prompt.) The account needs Modify rights on `C:\MilestoneDashboard` (snapshots, `collector\logs`, `collector\state` and the dashboard's `data` folder).
2. **Switch off the old scheduled task** if you created one: `Disable-ScheduledTask -TaskName 'Milestone Dashboard Collector'` (or disable it in Task Scheduler). If you leave it on, nothing breaks: the dashboard counts from the newest snapshot, so it just won't start an extra run.
3. Open **Settings** in the dashboard. It shows whether the collector was found, the last run (OK or the error) and the next run. Set the interval and press **Save settings**.

The collector is found automatically in a `collector` folder next to `Dashboard.exe` or one level up (e.g. `C:\MilestoneDashboard\collector` when the exe is in `C:\MilestoneDashboard\app-win-x64`). Settings → *Script* and *Server list* show the paths it uses. To change them, or other collector options, edit `appsettings.json`:

```json
"Collector": {
  "ScriptPath": "",
  "ConfigPath": "",
  "PowerShellPath": "C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe",
  "ExtraArguments": "-RetentionDays 7",
  "TimeoutMinutes": 30
}
```

Add `-IncludeHardwareDetails` to `ExtraArguments` for MAC/firmware (slower).

How often? The dashboard is not a live alarm system; 5 minutes is a good default. On a large installation (6–8 management servers, 13,000 cameras) look at how long one run takes (Settings → Last run) and keep the interval comfortably above it. Each new snapshot costs the dashboard one file read, however long the history is. Only at start-up does it read all snapshot files in the folder, which `-RetentionDays` keeps in check.

### Troubleshooting the collector

- **"The term 'Connect-ManagementServer' is not recognized" / module not found:** the module isn't in `C:\Program Files\WindowsPowerShell\Modules`, or the files are still blocked (`Unblock-File`, step 1). It must run in Windows PowerShell 5.1 (`powershell.exe`), not PowerShell 7.
- **Login fails for one server:** check that the service account is in a Milestone role on that server, and that the address in `servers.json` works in Management Client from this machine.
- **All cameras offline:** the live status comes from the Event Server; check the log for "could not read live status (Get-ItemState)" and that the collector machine can reach the Event Server.
- **Dashboard doesn't change:** open Settings and check *Last run*. If it failed, the message and `collector\logs` say why (usually the service account's Milestone rights). Also check `SnapshotFolder` in `appsettings.json` and that new `snapshot-*.json.gz` files are appearing.
- **Run takes too long:** drop `-IncludeHardwareDetails`, and make the interval under Settings longer than the run time.

## 11. Rebuilding from source (optional)

On a machine with the .NET 8 SDK and access to NuGet (restore needs internet once):

```
cd source
dotnet test
dotnet publish src/Dashboard -c Release -r win-x64 --self-contained true -o out
```

## 12. What we'd like back from you

1. The collector log (`collector\logs\collector-<date>.log`) from the first manual run, and how long it took.
2. Your XProtect version and product, and whether anything on the dashboard looks wrong compared with Management Client.
3. If you'd rather we read through the Configuration/REST API or the MIP SDK instead of MilestonePSTools, tell us.
4. Whether the CPU/RAM/disk and uptime values match what you see in Milestone's System Monitor.

Please don't send passwords or credentials by email.
