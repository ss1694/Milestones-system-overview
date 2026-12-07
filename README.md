# Milestone Overview

A read-only, fully offline dashboard over several Milestone XProtect management servers: one place to see the inventory (management servers → recording servers → cameras), their status, and **what changed** since the last check.

Status: **early starter code.** It runs on sample data ("fake Milestone"). There is no real Milestone connection yet.

## What's here

| Folder | What it is |
|---|---|
| `src/Collector.Core` | The data model, the change-log logic (`SnapshotDiff`) and the alert rules (`AlertRules`). |
| `src/Dashboard` | A small web server (.NET) that serves the dashboard and an API. Runs as a Windows service when installed, or as a normal app while developing. |
| `src/Dashboard/wwwroot` | The screens (plain HTML/JS, no build step, English, cyberpunk style with a light mode), matching Bjørn-Ove's Base44 draft: dashboard, servers (management/recording) with CPU/RAM/disk gauges, server detail, cameras with paging, camera detail with comments, Siste 24 timer, change history, alerts, users, plus the login and Førstegangsoppsett pages. |
| `demo-data` | Six made-up snapshots at full scale (6 management servers, 200 recording servers, 13,000 cameras) from `tools/generate_demo_data.py`. Not real customer data. |
| `fixtures` | Two small sample snapshots used by the tests. |
| `tests/Collector.Core.Tests` | Tests for the change-log, alert rules, health counts and the 24-hour report. |
| `tests/Dashboard.Tests` | Tests that start the dashboard in memory: setup, login, roles, cookies, comments, added servers. |

## Run it on your Mac

1. Install the .NET 8 SDK: `brew install --cask dotnet-sdk` (or from Microsoft's .NET download page).
2. In this folder run:
   ```
   dotnet test                         # runs both test projects
   dotnet run --project src/Dashboard  # starts the dashboard
   ```
3. Open http://localhost:5080. The first time, you land on Førstegangsoppsett (see below).

To run one test project: `dotnet test tests/Collector.Core.Tests` or `dotnet test tests/Dashboard.Tests`. The dashboard tests use their own temporary data folder, so they never touch your users or comments.

By default it only listens on your own machine (localhost). On a customer server, where operators open it from other PCs on the internal network, start it with `--Urls http://0.0.0.0:5080` (the installer will set this). A network-facing install should be served over **HTTPS** (e.g. `--Urls https://0.0.0.0:5443` with a certificate, or behind an HTTPS reverse proxy): the login cookie's `SecurePolicy` is `SameAsRequest`, so over plain HTTP the cookie and passwords travel unencrypted.

To try your own snapshots, put `snapshot-*.json` (or `.json.gz`) files, same shape as the ones in `fixtures`, in a folder and run with `--SnapshotFolder /path/to/folder`.

The dashboard keeps its own data (users, comments, added and removed management servers, encryption keys) in `src/Dashboard/data` (set with `--DataFolder`). It is not in git. Stored usernames and passwords are encrypted with ASP.NET Core Data Protection; on Windows the keys are also protected by Windows (DPAPI), so a copied data folder can't be decrypted elsewhere. These are JSON files for now and move into the local database once that choice is made.

## What the screens show

- **Health counts.** Management and recording servers are counted the same way everywhere: *online*, *warning* (CPU, RAM or disk at 85 % or more) and *offline*, from one shared rule (`AlertRules.CountHealth`). The dashboard and the Servere tab therefore show the same numbers for management servers; before, the dashboard counted management servers only as online/not online. On the Servere tab, an added server that hasn't been collected yet shows as *Venter* and is only counted in *Alle*.
- **Siste 24 timer.** Everything that happened in the 24 hours up to the newest snapshot: changes per type, a summary per management server, the changes themselves and the active alerts. **Eksporter døgnrapport (CSV)** gives the same as one Excel-friendly table (semicolons, a `Seksjon` column for summary/change/alert rows), named `dognrapport-YYYY-MM-DD.csv`.

## Login and roles

There is no built-in user and no default password. The first time the dashboard runs (no `users.json` in the data folder), every page leads to **Førstegangsoppsett**, where the operator chooses the admin's username and password (at least 10 characters). After that the setup page is closed (`409`) and everyone must log in on the login page. Passwords are stored only as ASP.NET Core Identity hashes (`PasswordHasher`) in `users.json`, never in plain text and never logged. To reset (e.g. a forgotten admin password): stop the service, delete `data/users.json`, start it again and go through Førstegangsoppsett. Comments and servers are kept.

- **Admin**: everything a Leser can, plus adding/removing/restoring management servers and the **Brukere** page (create users, delete users, set a new password). A user can't delete themselves, and the last admin can't be deleted.
- **Viewer** (shown as *Leser*): sees all screens, CSV exports and the døgnrapport, and can write, edit and delete comments. Can't change servers or users.

The role is checked on the server; the UI only hides buttons a Viewer can't use. Comments, comment edits and added servers are recorded with the logged-in username. Login is an HttpOnly, `SameSite=Strict` cookie that expires after 8 hours without use. The API answers `401`/`403` as JSON (never a redirect), and changing calls (`POST`/`PUT`/`DELETE`) must be sent as `application/json` (`415` otherwise), which together with the SameSite cookie protects against CSRF. Deleting a user or setting a new password ends that user's existing logins.

## How fresh the data is

The dashboard never talks to Milestone itself. The **collector** reads Milestone (read-only) and writes a `snapshot-*.json.gz` file each run; the dashboard picks up each new file within a couple of seconds, and open browsers redraw by themselves.

So how often the data changes is set by **how often the collector runs**. Two ways to control that:

1. **From the dashboard (recommended).** Set `CollectTaskName` in `appsettings.json` to the name of the collector's Windows scheduled task. The dashboard then starts that task on the interval set under **Settings → Collect new data every … minutes** (default 5), and shows a **Collect now** button. It counts from the newest snapshot, so it never doubles up with the task's own schedule, and it won't start the task more than once a minute. The account the dashboard runs as must be allowed to run that task.
2. **Only in Windows Task Scheduler.** Leave `CollectTaskName` empty and set the task's "Repeat task every" to the interval you want.

For a large installation (6 management servers, 200 recording servers, 13,000 cameras) keep collection at **5 minutes or more**, and set the task to "Do not start a new instance" if a run is still going.

Settings in `appsettings.json` (or on the command line as `--Name value`):

| Setting | Default | What it does |
|---|---|---|
| `RefreshSeconds` | 30 | How often open screens check for new data (5–3600). Changeable under Settings. Cheap: no Milestone traffic. |
| `CollectEveryMinutes` | 5 | How often the dashboard starts the collector (0 = off). Changeable under Settings. Only used when `CollectTaskName` is set. |
| `CollectTaskName` | empty | Name of the collector's scheduled task, e.g. `Milestone Collector`. Empty hides "Collect now". |
| `CollectCooldownSeconds` | 60 | Minimum time between two collector starts (at least 30). |
| `HistoryDays` | 14 | Only snapshot files written in the last N days are read (0 = all). Keeps start-up fast with frequent snapshots until the local database exists. |

Snapshot files must have names that sort in time order (the collector's `snapshot-yyyy-MM-dd-HHmm` does). New files are read once and added on top of what's already known, so a new snapshot costs one file read even with months of history; the full history is only re-read at start-up or if an old file is changed or deleted.

## API

All endpoints except `POST /api/setup` and `POST /api/login` require a login. *(Admin)* marks admin-only endpoints.

- Auth: `POST /api/setup` (only while there are no users), `POST /api/login`, `POST /api/logout`, `GET /api/me` (username and role)
- Users *(Admin)*: `GET/POST /api/users`, `DELETE /api/users/{name}`, `PUT /api/users/{name}/password`
- `GET /api/status`: time of the newest snapshot and the refresh settings (what open screens poll)
- `POST /api/collect`: start the collector task now (only when `CollectTaskName` is set)
- `GET/PUT /api/settings`: collection interval and screen refresh
- `GET /api/dashboard`: counts, health, versions, average resource use, latest alerts and changes
- `GET /api/servers?kind=management|recording&status&q&mgmt`, `GET /api/servers.csv?…`, `GET /api/servers/{id}`
- `POST /api/servers` (add a management server, credentials encrypted), `DELETE /api/servers/{id}` (remove), `POST /api/servers/{id}/restore` *(Admin)*
- `GET /api/cameras?status&mgmt&rec&q&page&pageSize`, `GET /api/cameras.csv?…`, `GET /api/cameras/{id}`
- `GET /api/changes?type&kind&mgmt&q&page`, `GET /api/changes.csv?…`
- `GET /api/alerts?severity`
- `GET /api/last24h` (Siste 24 timer), `GET /api/last24h.csv` (døgnrapport)
- `GET/POST /api/comments`, `PUT/DELETE /api/comments/{id}` (edits keep the old text, time and user)

## Rules the change log follows

- Items are matched by their Milestone **id**, so a renamed camera is not "removed + added".
- **Offline is not removed.** A camera that's still configured but not responding is "went offline".
- **Moved**: the same camera now sits on another recording server. **Firmware changed**: shows old → new.
- **Alerts**: a server that is offline, or uses 85 % or more CPU, RAM or disk (critical from 95 %). Cameras are counted, not alerted one by one.
- **Possible replacement** = a camera disappeared and a new one appeared on the **same recording server** in the same run. It's shown as a guess, alongside the normal added/removed lines.

## Not built yet (in order)

1. Real Milestone collector. Blocked on Bjørn-Ove's choice of Milestone API and one real snapshot from his test environment.
2. Local database for history (choice pending; SQL Express suggested).
3. Windows installer, local log file and "export diagnostics" bundle.
4. Pricing (unit and amounts not decided).
5. Milestone Partner Program registration, and Milestone's API/commercial terms.

Still to decide: where CPU/RAM/disk and uptime come from on a real server (Milestone or Windows). Today they are demo values.

Deliberately **not** built: anything that changes Milestone configuration, any internet connection.
