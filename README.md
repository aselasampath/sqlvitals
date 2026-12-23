<p align="center">
  <img src="SqlVitals/Branding/sqlvitals-256.png" alt="SqlVitals logo" width="128" height="128">
</p>

<h1 align="center">SqlVitals</h1>

<p align="center">
  <strong>Check the pulse of your SQL Server or Azure SQL database, spot trouble early and fix it with confidence.</strong>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4?logo=windows" alt="Platform: Windows 10 | 11">
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet" alt=".NET 10.0">
  <img src="https://img.shields.io/badge/SQL%20Server%20%7C%20Azure%20SQL-supported-CC2927?logo=microsoftsqlserver" alt="SQL Server and Azure SQL">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-green" alt="License: MIT"></a>
  <a href="https://github.com/aselasampath/sqlvitals/actions/workflows/pr-setup.yml"><img src="https://github.com/aselasampath/sqlvitals/actions/workflows/pr-setup.yml/badge.svg" alt="PR build"></a>
  <a href="https://github.com/aselasampath/sqlvitals/releases/latest"><img src="https://img.shields.io/github/v/release/aselasampath/sqlvitals" alt="Latest release"></a>
</p>

<p align="center">
  <a href="https://github.com/aselasampath/sqlvitals/releases/latest"><strong>Download</strong></a> ·
  <a href="docs/Home.md"><strong>Documentation</strong></a> ·
  <a href="docs/Getting-Started.md"><strong>Getting Started</strong></a> ·
  <a href="https://github.com/aselasampath/sqlvitals/issues"><strong>Report an issue</strong></a>
</p>

**SqlVitals** is a free, open-source Windows desktop app that shows what your SQL Server or Azure SQL database is
doing right now, and what it was doing while you weren't watching. It reads the server's own dynamic management
views directly: nothing to install on the database server, no monitoring database to look after, no web service in
between. Add a connection, and waits, blocking, slow queries and index problems are on screen in seconds. To keep
watching while your PC is off, an optional [collector service](docs/Collector-Service.md) does the same from any
always-on Windows machine.

Built for DBAs and developers who need a clear answer to *"why is the database slow?"* without setting up a
monitoring platform first.

## Features

- 🩺 **Live health.** A 0–100 health score and a 🟢 🟠 🔴 dot for every server, on a Home page that puts the ones in
  trouble first and opens a detail page for each; live metrics, sessions grouped by login, active waits and blocking
  chains with the head blocker named, and a transaction left open.
- 🔔 **Watches in the background.** Start monitoring when you want it. Alerts with start, end and worst value, Windows
  notifications even with the window closed to the notification area, and a message in your team's Slack or
  Microsoft Teams channel, or an email, when an alert starts, turns critical and ends. Snooze an alert you know
  about, and set maintenance windows for planned work.
- 🕰️ **Remembers.** A local history of metrics, waits and top queries, compared with the same time last week.
- 🧯 **The DBA checklist.** Deadlock history, failed and long-running SQL Agent jobs, backups against your RPO, file
  I/O latency, server settings checked against best practice, and a security audit of sysadmin, sa, TRUSTWORTHY and
  orphaned users.
- 📉 **Query performance.** The busiest queries, Query Store, query regressions with before and after plans,
  graphical execution plans, implicit conversions and a live stored-procedure trace.
- 📏 **Where the space goes.** Table Statistics lists a database's tables with table and index sizes, then the
  health of each statistics object, its histogram and density, with findings. Open it straight from Stale Stats,
  Index Health or an execution plan.
- 🛠️ **Fix, not just find.** Scripts for missing, unused and duplicate indexes, fragmentation, stale statistics,
  misconfigured settings and security risks. You review and run them; SqlVitals never does.
- ⚡ **Opens fast.** Slow, rarely changing results (server info, Index Health, Stale Stats, Query Store's past
  intervals, Table Statistics, Config Checks, the Security Audit) are kept in an encrypted local
  [cache](docs/Cache.md). A chip beside each page's title says whether you're looking at cached or live data, and live
  is one click away.
- 📤 **Easy to share.** Copy or export any grid to CSV, or export a report ready to paste into an AI assistant.

Every screen is one click away in the sidebar, with a dot on the ones that have findings. See the
[feature map](docs/Home.md#feature-map) in the wiki for each one.

## Get started

1. Download `SqlVitals-Setup-<version>.exe` from the [latest release](https://github.com/aselasampath/sqlvitals/releases/latest)
   and run it. Windows 10 or 11; no admin rights needed, and the .NET runtime is included.
   Rather not run an installer? Download `SqlVitals-<version>-win-x64-portable.zip`, unzip it and run `SqlVitals.Desktop.exe`.
2. Ask for read access to the server's diagnostic views for the login you'll use:

   ```sql
   GRANT VIEW SERVER STATE TO [your_login];     -- SQL Server and Azure SQL Managed Instance
   GRANT VIEW DATABASE STATE TO [your_user];    -- Azure SQL Database, in the user database
   ```

   That covers almost every screen. Agent Jobs and Backups also read msdb, the Security Audit needs
   `VIEW ANY DEFINITION` to list logins and users, Table Statistics reads a statistics object only where the login
   may read its columns, and SP Trace needs permission to make an event session:
   see [Server Impact and Permissions](docs/Server-Impact-and-Permissions.md). Not sure what your login has?
   SqlVitals checks it for you in the next step.
3. On first launch SqlVitals walks you through three steps: **Connect** to your server, **Check** which permissions
   the login lacks (with the GRANT script to send your DBA), and **Start** monitoring. [Getting Started](docs/Getting-Started.md)
   walks through the first look.

## Safe on production servers

- **Read-only.** SqlVitals reads diagnostic views (and, on Table Statistics, `DBCC SHOW_STATISTICS`, which only
  reads) and never runs the scripts it writes: you review and run them. The
  one exception is SP Trace, which creates a temporary Extended Events session while you trace and drops it when you
  stop.
- **Light.** Reads use `READ UNCOMMITTED` with a timeout. Nothing is monitored until you start it; then it runs one
  light query per server every 10 seconds (15 for the collector service) and a snapshot every 5 minutes. Heavy screens run only when you open them.
- **Private.** No telemetry. Saved connections and cached results are encrypted with Windows DPAPI, and history is a
  local file on the PC that collects it: yours, or the collector service's. The cache holds no server name, login or
  password, and you can clear it on close or turn it off. Only what you set up leaves the PC: chat alerts and heartbeats
  to your Slack or Teams channels or by email. See [Security and Privacy](docs/Security-and-Privacy.md).

## How it compares

| | SqlVitals | SSMS | Azure portal / Azure Monitor |
|---|---|---|---|
| On-premises SQL Server and Azure SQL in one view | ✅ | ✅ | Azure SQL. On-premises needs Azure Arc |
| Several servers watched continuously, with a health score each | ✅ | ❌ Activity Monitor: one server, while open | ⚠️ Per-resource metrics and alert rules you configure |
| History, compared with last week | ✅ Local, retention you choose | ⚠️ Query Store reports, per database | ⚠️ Platform metrics; deeper data needs Log Analytics (billed per GB) |
| Alerts, desktop notifications, and Slack, Teams or email messages | ✅ Built in | ⚠️ SQL Agent alerts and Database Mail, set up per server | ✅ Alert rules and action groups, set up per resource |
| Blocking chains, deadlocks, Agent jobs, backups, file I/O, configuration, security | ✅ One place | ⚠️ Separate reports and monitors, one server at a time | ⚠️ Partly, Azure SQL only |
| Query regressions with before and after plans | ✅ Query Store or its own history | ⚠️ Regressed Queries report, Query Store only | ⚠️ Query Performance Insight, Azure SQL Database only |
| Fix scripts for indexes, statistics, settings and security risks | ✅ Review, then run yourself | ⚠️ Missing-index hint in a plan | ⚠️ Automatic tuning, Azure SQL only |
| Nothing to install on the server, no workspace, no cost | ✅ | ✅ | ⚠️ Log Analytics and some features are billed |

*A fair summary of the built-in tools as usually used; SSMS and Azure change often, and both do far more than this
table shows.*

**What SqlVitals is not:**

- **Not an administration tool.** Keep SSMS or Azure Data Studio for creating objects, security, taking backups and
  running the scripts SqlVitals generates.
- **Not a team monitoring platform.** History and alerts live on the PC running SqlVitals and are collected while it
  runs. The optional [collector service](docs/Collector-Service.md) keeps one always-on PC watching around the clock,
  with its own history and chat alerts, but it is one service with one history file: no web dashboard, no central
  database, no roles. For monitoring shared by a team, use a server-based product.
- **Windows only.** It's a WPF desktop app.

## Documentation

Everything else is in the **[wiki](docs/Home.md)**:

- **Using it:** [Installation](docs/Installation.md) ·
  [Getting Started](docs/Getting-Started.md) ·
  [How-To Recipes](docs/How-To-Recipes.md) ·
  [Cache](docs/Cache.md) ·
  [Troubleshooting and FAQ](docs/Troubleshooting-and-FAQ.md) ·
  [Glossary](docs/Glossary.md)
- **Before a DBA approves it:** [Server Impact and Permissions](docs/Server-Impact-and-Permissions.md) ·
  [Security and Privacy](docs/Security-and-Privacy.md)
- **Developers:** [Architecture](docs/Architecture.md) ·
  [Building and Contributing](docs/Building-and-Contributing.md)

## Build from source

Needs Windows 10/11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download) (the projects target
.NET 10).

```powershell
git clone https://github.com/aselasampath/sqlvitals.git
cd sqlvitals
dotnet build SqlVitals.slnx
dotnet test
dotnet run --project SqlVitals\Desktop
```

`dotnet test` runs the unit tests, and the app's pages built on their view models and rendered off screen in both
themes. The tests against a real SQL Server are skipped unless `SQLVITALS_TEST_SERVER` is set; CI runs them against
SQL Server 2017 to 2025. The installer, CI, releases and how to add a screen are in
[Building and Contributing](docs/Building-and-Contributing.md).

## Contributing

Issues and pull requests are welcome. Work is tracked in [issues](https://github.com/aselasampath/sqlvitals/issues),
one branch and pull request per issue; see the
[contribution workflow](docs/Building-and-Contributing.md#contribution-workflow).

## License

[MIT](LICENSE)
