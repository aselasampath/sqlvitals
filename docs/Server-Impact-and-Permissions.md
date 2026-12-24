# Server Impact and Permissions

*For DBAs and anyone approving SqlVitals for use against production.* It covers what SqlVitals runs on your server, how often, with which permissions, and what it never does.

## Summary

- **Read-only.** SqlVitals reads DMVs and catalog views, and on [Table Statistics](Index-and-Statistics-Maintenance.md#table-statistics) runs `DBCC SHOW_STATISTICS ... WITH DENSITY_VECTOR`, which only reads. It creates no objects, jobs, tables or agents on the server. (DB Storage collects each database's used space in a `#temporary` table that lives only for the one batch.)
- **One exception:** [Profiler](Profiler.md) creates a temporary Extended Events session **only when a user presses Start**, and drops it on Stop, on leaving the page, and when the app exits.
- **Never runs generated scripts.** Index and statistics scripts are shown for review only.
- **Takes no shared locks, and stops when it isn't wanted.** Every read runs under `READ UNCOMMITTED`, so it doesn't wait on, or block, the workload's row and page locks. It can still wait on a schema change (see [Locks](#locks-what-can-still-wait)): monitoring for at most 2 s, then it skips the sample; a screen up to its command timeout (30 s by default). From 0.69.0 leaving a screen, switching server or stopping monitoring cancels its queries on the server.
- **Nothing runs by default.** From 0.46.0 a new installation monitors no server until the user presses **Start** or turns on **Start monitoring automatically**. Until then the only queries are the ones of the pages the user opens, plus the server check on connecting (its edition, version and the login's permissions, once per connection). See [below](#what-runs-by-default).
- **Home adds nothing on the server.** [All servers](Your-Servers.md) (Home, from 0.53.0) shows what monitoring has already collected and the local history. A server's details page reads the sessions once per sample only while blocking is past its warning threshold (see *Blocking right now* below).
- **Chat channels add nothing on the server.** The [Slack and Teams channels](Chat-Notifications.md) (from 0.52.0) are posted to over outbound HTTPS from this PC, using what SqlVitals already knows. They need no new SQL and no new permissions.
- **The collector service is optional, and reads the same way.** The [collector service](Collector-Service.md) (from 0.73.0) runs the app's monitoring on an always-on PC: the same Live Metrics query, every 15 s by default, and the same history snapshots, for the servers in its own settings only. It needs `VIEW SERVER STATE` for its own account (by default the PC's domain account, `DOMAIN\PC$`), and its sessions are named **SqlVitals Collector**. A server is watched by the app or the service, not both: from 0.74.0 the app hands a server over to the service and stops collecting it.
- **Nothing installed on the server, no inbound ports.** It's a desktop app making ordinary client connections, and so is the optional collector service (above), which runs on any always-on PC. From 0.35.0 closing its window hides it to the [notification area](Notifications-and-Tray.md) by default, so any monitoring carries on until the user stops it or chooses **Exit**. The load is the same as with the window open.

## What runs, and when

| Workload | Trigger | Frequency | Scope |
|---|---|---|---|
| **Live Metrics query** | Every **monitored** connection: those started with ▶ / Start, plus, with *Start monitoring automatically* on, the active one and those with *Monitor in background* | Every **10 s** by default (user-adjustable) | Performance counters, `sys.dm_os_ring_buffers` (`sys.dm_db_resource_stats` on Azure SQL Database: CPU, and from 0.82.0 data IO, log write and the DTU limit, from its latest row), `sys.dm_exec_requests`; from 0.59.0 a count of `sys.dm_os_waiting_tasks` joined to `sys.dm_exec_sessions` (user tasks waiting now); from 0.75.0 `log_reuse_wait_desc` of the fullest log from `sys.databases`; from 0.88.0 the oldest open transaction that holds locks or log, from `sys.dm_tran_active_transactions`, `sys.dm_tran_session_transactions` and `sys.dm_tran_database_transactions` with its session from `sys.dm_exec_sessions`: one row, from lists as long as the transactions open now |
| **History detail snapshot** | Same connections | Every **5 min** by default (1 / 5 / 15 / 30) | `sys.dm_os_wait_stats`, `sys.dm_io_virtual_file_stats`, `sys.dm_exec_query_stats` (one row per query that ran in the interval, up to 5,000, of which the top 20 by CPU, duration and reads are kept), memory and performance counters |
| **Disk, backup, job and damaged page checks** (from 0.76.0) | Same connections, after a sample that worked | On the history snapshot's interval: every **5 min** by default, never with every sample | Light reads, each on its own so one the login can't do leaves the others ([health checks](Health-Dot-and-Background-Monitoring.md#what-is-checked)): free space per volume, `sys.dm_os_volume_stats` over `sys.master_files` of online databases, one row per file, added up per volume on this PC (on Linux, where it gives no mount point, by the file's folder); the Backups page's query (`msdb.dbo.backupset`, `backupmediafamily`, `sys.databases`, `sys.database_recovery_status`), reading only the backups that finished within the RPO's longer age, with `sys.fn_hadr_backup_is_preferred_replica` for databases in an availability group; the jobs that failed since the last read, from `msdb.dbo.sysjobhistory` (outcome rows after the last row seen) and `sysjobs`; from 0.97.0 `msdb.dbo.suspect_pages`, which holds 1,000 rows at most. None on Azure SQL Database |
| **Screens** (Index Health, Query Store, Plan Cache, …) | A user opens the screen or presses Refresh | On demand | **Active connection only** |
| **Query Regressions** | On demand | On demand | Query Store runtime stats, up to ~8 days; timeout raised to 2 min. From 0.62.0 the Query Store page's verdict runs the same check for its period (preset periods only) each time the page is opened, refreshed or given a new period |
| **Query Store** tabs | A user opens the page or a tab, presses Refresh or picks a period | On demand; each tab only when opened | `sys.query_store_*` and `sys.database_query_store_options` in the connection's database: the period's runtime stats (up to 30 days, or what Query Store keeps), grouped and ranked on the server so only the top rows come back; timeout raised to 2 min; **active connection only** |
| **Processes** (blocking chains) | The Processes page is open with auto-refresh on, or the *Process Map* chart is shown on Live Metrics **while the connection is monitored** | The page's interval (5 s to 2 min); with each Live Metrics sample for the *Process Map* | `sys.dm_exec_sessions`, `sys.dm_exec_requests`, `sys.dm_exec_connections`, `sys.dm_exec_sql_text`; from 0.63.0 `sys.dm_tran_session_transactions` and `sys.dm_tran_active_transactions` for when each session's transaction began; **active connection only** |
| **A session's plan** (details drawer) | **Show the plan** pressed for a session on Processes | On demand | `sys.dm_exec_requests` and `sys.dm_exec_query_plan` for what it runs; for a session between requests, `sys.dm_exec_connections` and `sys.dm_exec_query_stats` for its last statement's cached plan; **active connection only** |
| **Agent Jobs** | A user opens the page or presses Refresh; every 30 s while *Every 30 s* is ticked and the page is open | On demand | `msdb` job tables (`sysjobs`, `sysjobhistory`, `sysjobactivity`, `sysjobschedules`, …) and `sys.dm_server_services`; one job's history when it's selected; **active connection only** |
| **Backups** | A user opens the page, presses Refresh or Apply | On demand, no timer | One query: `msdb.dbo.backupset` read once (newest full, differential and log per database, and the full each differential is based on), `backupmediafamily` (which backups went to NUL), `sys.databases`, `sys.database_recovery_status`; up to 500 `backupset` rows when a database is selected; **active connection only** |
| **File I/O** | The File I/O page is open (not paused), or a user presses Refresh | The page's interval: 5 s to 1 min, 10 s by default | Two light queries per reading: `sys.dm_os_sys_info` (start time) and `sys.dm_io_virtual_file_stats` with `sys.master_files`; `sys.dm_os_volume_stats` once per file; from 0.76.0 each volume's free space, the disk check's query, at most once a minute; **active connection only**, stops when the page is left |
| **Config Checks** | A user opens the page, presses Check again or Refresh | On demand, no timer | A handful of light catalog queries: `sys.configurations`, `sys.databases`, `tempdb.sys.database_files`, and `sys.dm_os_schedulers`, `sys.dm_os_nodes`, `sys.dm_os_sys_info` for the processors and memory; from 0.97.0 also `DATABASEPROPERTYEX` for each database, `msdb.dbo.suspect_pages`, `sys.master_files`, the connection's database's `sys.foreign_keys` and `sys.check_constraints`, and `sys.dm_db_log_stats` once per online database, in one batch (13 to 42 ms for 100 databases, measured on SQL Server 2017 to 2025); **active connection only** |
| **Permission check** (from 0.78.0) | The first-run flow's *Check* step, or **Check permissions** on a connection's card, then **Check again** | On demand, no timer | One row: `SERVERPROPERTY('EngineEdition')`, `SUSER_SNAME()`, `USER_NAME()`, `DB_NAME()`, whether the login is in `sys.server_principals`, and `HAS_PERMS_BY_NAME` for `VIEW SERVER STATE`, `VIEW ANY DEFINITION` and `SELECT` on nine msdb tables (on Azure SQL Database only `VIEW DATABASE STATE`). Reads no data and changes nothing |
| **Security Audit** | A user opens the page, presses Audit again or Refresh | On demand, no timer | Light catalog queries: `sys.server_principals`, `sys.server_role_members`, `sys.server_permissions`, `sys.sql_logins`, `sys.databases`, the connection's own `sys.login_token`, and `sys.database_principals` once per database for orphaned users; **active connection only** |
| **DB Storage** | A user opens the page or presses Refresh | On demand, no timer | `sys.master_files`, `sys.databases`, `sys.configurations`; the used space of each database the login can open, read with one light `sys.database_files` query in that database (through its `sys.sp_executesql`) into a temporary table that is dropped at the end of the batch; **active connection only** |
| **Deadlocks** | A user opens the page or presses Refresh | On demand, no timer | Reads the existing **system_health** session: its `.xel` files through `sys.fn_xe_file_target_read_file`, filtered to `xml_deadlock_report` on the server, or its ring buffer. Creates nothing; timeout raised to 2 min |
| **Table Statistics** | A user opens the page or presses Refresh, or chooses a database, table or statistics object | On demand, no timer | Table and index sizes, and identity columns (from 0.98.0), from catalog views. **Statistics health** (from 0.86.0): one short query per table, one table at a time, largest first, 50 tables to a connection, each with a 500 ms lock timeout. **The Statistics tab:** read only while the tab is showing, each read with a 2 s lock timeout. Reads no table rows and changes nothing |
| **Profiler** | A user presses Start | Poll interval chosen by the user | Extended Events session |
| **Blocking right now** (a server's Overview) | The page is open, the connection is monitored, and its Blocking check is past its warning threshold | Once per sample, while all three hold | The Processes query (`sys.dm_exec_sessions`, `sys.dm_exec_requests`, `sys.dm_exec_connections`, `sys.dm_exec_sql_text`), through that connection's monitoring, so it may be a connection other than the active one |
| **Since you last looked** (a server's Overview, from 0.59.0) | A user opens the Overview or presses Refresh, while the connection is monitored and answering | Once per opening or Refresh | The Deadlocks query (system_health) and the Agent Jobs query (msdb), through that connection's monitoring; regressed queries come from the local history, not the server |

Heavy screens **never run in the background**, and never against connections other than the active one. The light exceptions are the Overview's *Blocking right now* and *Since you last looked*, above, which only run while a user is looking at a monitored server. *Since you last looked* reads the same system_health files as Deadlocks (see [Heaviest queries](#heaviest-queries)), once each time the Overview opens.

### What runs by default

| | Start monitoring automatically **off** (new installations from 0.46.0) | **On** (upgraded installations, or turned on) |
|---|---|---|
| **When SqlVitals starts or connects** | Nothing, apart from the server check on connecting: `SERVERPROPERTY('EngineEdition')` and `('ProductVersion')`, and the login's permissions from `sys.fn_my_permissions`, once per connection. From 0.90.0, with the [cache](Cache.md) on, a later session asks only `@@VERSION` and tempdb's `create_date` in `sys.databases` (no permission needed) and reuses the rest while neither has changed. From 0.91.0 Index Health and Stale Stats do the same, adding one query on the database's `sys.databases`, `sys.objects` and `sys.stats` (create date, newest table change, newest `STATS_DATE`), so the fragmentation scan isn't run again on every visit. From 0.92.0 Query Store's Over Time and query details read one small query first (`sys.databases`, `sys.database_query_store_options`, and one row of `sys.query_store_runtime_stats_interval`), then only the intervals since the last load; View Plan asks one row of `sys.query_store_plan` before reusing a plan. From 0.93.0 Table Statistics asks one query on the chosen database's `sys.databases`, `sys.tables` and `sys.indexes`, and `sys.dm_tran_locks`, before reusing a table list or a table's indexes (`sys.dm_os_sys_info` too for those), and reads a statistic's header live before reusing its histogram. From 0.94.0 Config Checks ask one query (`@@VERSION`, `sys.databases`, `sys.configurations`, `tempdb.sys.database_files`, `HAS_PERMS_BY_NAME`), and with `VIEW SERVER STATE` the scheduler and memory counts the checks read, before reusing the checks (from 0.97.0 also `sys.master_files`, `sys.foreign_keys`, `sys.check_constraints`, `msdb.dbo.suspect_pages` and two log counters), and the Security Audit reuses its last audit for up to an hour without asking | Live Metrics query and history snapshots for the active connection and each with *Monitor in background* |
| **Opening a server's screen, or switching server** | Nothing new | It becomes the active connection, which is monitored too while Start monitoring automatically is on |
| **A server's Overview open** | Nothing: it says the server isn't monitored, until **Start monitoring** | *Since you last looked* (deadlocks and jobs) once, and *Blocking right now* while blocking is past its threshold |
| **Live charts page open** | Nothing: it shows *Monitoring is off* until **▶ Start monitoring**; no Process Map polling | The live metrics query, and the Process Map while that chart is shown |
| **Other pages** | Their own queries, while open, as in the table above | The same |

A user can start and stop monitoring for any connection at any time; every start and stop, with who did it, is written to the [activity log](Settings.md#activity-log). With the setting off SqlVitals puts less load on a server than before 0.46.0: no new queries were added, and none run until asked for.

### Heaviest queries

The most expensive reads, worth knowing on very large servers:

| Screen | Why it can be heavy | Mitigation |
|---|---|---|
| Index Health → Fragmentation | `sys.dm_db_index_physical_stats` scans index pages | Uses the *Min Page Count* filter; runs only on demand |
| Plan Cache Health (with its Implicit Conversions tab) | Searches cached plan XML | Runs only on demand |
| Query Regressions (Query Store source) | Reads a week of runtime stats | Runs only on demand; per database |
| Query Store tabs over 7 or 30 days | Reads every runtime-stats row in the period (one per plan, interval and execution type) | Runs only on demand, one tab at a time; grouped on the server; per database |
| Deadlocks | Reads every system_health `.xel` file (tens of MB or more, depending on version and settings) | Runs only on demand; the server returns only the deadlock events; the XML is parsed on your PC |

### Protective behaviour

- **`READ UNCOMMITTED`** is prepended to every read (`QuerySettings:UseNoLock`), so it takes no shared locks: it doesn't wait on the row and page locks it's reporting on, and doesn't block writers.
- **Lock timeout:** monitoring's reads (the Live Metrics query and the history snapshots) set `LOCK_TIMEOUT 2000`. One held up by a lock for 2 s gives up, and the sample is skipped: the health stays as it was, and the score's text says a sample was skipped because it waited for a lock. It isn't counted as a failure. A screen's reads set `LOCK_TIMEOUT -1` and wait up to the command timeout.
- **Command timeout** (default 30 s, configurable; 2 min for Query Store, Query Regressions and Deadlocks) cancels any runaway query.
- **Cancellation (from 0.69.0):** leaving a screen cancels what it's reading, on the server, and so does switching server; stopping monitoring cancels the sample being read. A cancelled query isn't reported as an error.
- **Server check, once per connection:** the edition, version and the login's permissions are read once, and every query is chosen from them, rather than each screen asking the server what it is.
- **Backoff:** unreachable servers are retried with exponential backoff, up to every 5 minutes.
- **One connection per query:** connections are opened per call and returned to the ADO.NET pool; no long-lived sessions are held.
- **Profiler limits:** only what is ticked (at first, stored-procedure calls in the connected database) and calls ≥ *Min duration*, filtered **on the server side**; [T-SQL, statements and every database](Profiler.md#what-to-capture) can each mean far more events; ring buffer capped at 4 MB / 1,000 events; read once per poll; the verdict says how many events were missed.
- **MFA and password prompts** are never triggered by monitoring: a connection without a saved password, or an Entra MFA connection not signed in to this session, can't be started until the user connects to it.

## Locks: what can still wait

`READ UNCOMMITTED` takes no shared locks, but every query still takes a schema-stability (Sch-S) lock on what it reads, and that one conflicts with a schema-modification (Sch-M) lock: an offline index rebuild, `ALTER TABLE`, `TRUNCATE`, a partition switch.

| Who waits | For how long | Then |
|---|---|---|
| A **monitoring** read, while a schema change holds Sch-M on what it reads | At most **2 s** (`LOCK_TIMEOUT 2000`) | It gives up and the sample is skipped (error 1222, not counted as a failure) |
| A **screen's** read, likewise | Up to its command timeout: **30 s** by default, 2 min for Query Store, Query Regressions and Deadlocks | It fails with a timeout, or ends when you leave the screen |
| A **schema change** started while a SqlVitals read holds Sch-S on the same object | Until that read ends: a monitoring read is short; a screen's at most its command timeout, or until you leave the screen | Sessions queued behind the waiting schema change wait too, as they would behind any reader |

Most of what SqlVitals reads is DMVs and system views, which user schema changes don't touch. The screens that read user objects are Index Health (fragmentation, `sys.dm_db_index_physical_stats`), DB Storage and Stale Stats; they run only when opened.

**Table Statistics** is built not to wait (from 0.85.0). Checked on SQL Server 2017 to 2025 with a schema change held: under `READ UNCOMMITTED`, `sys.tables`, `sys.schemas` and `sys.indexes` and an unfiltered scan of `sys.dm_db_partition_stats` go past the lock, and `sys.dm_tran_locks` says which tables hold one; so the table list doesn't wait. A read filtered on the locked table waits at most 2 s (`LOCK_TIMEOUT 2000`), then shows it as *Locked*. `OBJECT_ID`, `OBJECT_NAME`, `OBJECTPROPERTY`, a full scan of `sys.partitions` and a scan of `sys.dm_db_index_usage_stats` all wait, so the page doesn't use them that way. `sys.identity_columns` (from 0.98.0) is read with no wait at all (`LOCK_TIMEOUT 0`): when it meets a lock, each table's column is read on its own, and a locked table's shows without its values. Under `READ COMMITTED` the catalog views wait too.

Its **statistics reads** (from 0.86.0) can't avoid the wait: `sys.dm_db_stats_properties`, `sys.dm_db_stats_histogram` and `DBCC SHOW_STATISTICS` wait on a schema change even under `READ UNCOMMITTED`. So Statistics health asks one table at a time with `LOCK_TIMEOUT 500`: a locked table costs its own answer and shows as *Locked*, and the others still get a rating. On the Statistics tab each read waits at most 2 s, and once one finds the table locked the rest aren't sent. Besides those three it uses `sys.stats`, `sys.stats_columns`, `sys.columns`, `sys.indexes`, `sys.objects`, `sys.schemas`, `sys.dm_tran_locks` and `sys.databases`. Verified in CI on SQL Server 2017 to 2025, not on Azure SQL Database.

## Permissions

| Feature | SQL Server / Managed Instance | Azure SQL Database |
|---|---|---|
| Every screen except Profiler | `VIEW SERVER STATE` | `VIEW DATABASE STATE` |
| Table Statistics: table sizes | `VIEW DATABASE STATE` in the database chosen (or `VIEW SERVER STATE`) | `VIEW DATABASE STATE` |
| Table Statistics: every table listed | `VIEW DEFINITION` in the database chosen; without it, only the tables the login has a permission on | `VIEW DEFINITION` |
| Table Statistics: Locked, reads and writes, last restart | `VIEW SERVER STATE` | `VIEW DATABASE STATE` |
| Table Statistics: Statistics health and the Statistics tab (from 0.86.0) | `SELECT` on the statistics' columns, or owning the table, or `db_owner`, `db_ddladmin` or sysadmin. See [Reading statistics](#table-statistics-reading-statistics) | Not verified on Azure SQL Database |
| Profiler (from 0.103.0 checked before Start) | **2022 and later:** `CREATE ANY EVENT SESSION`, `ALTER ANY EVENT SESSION ENABLE`, `ALTER ANY EVENT SESSION DISABLE`, `DROP ANY EVENT SESSION` and `VIEW SERVER PERFORMANCE STATE`. **2017, 2019, Managed Instance:** `ALTER ANY EVENT SESSION` and `VIEW SERVER STATE`. See [Profiler → Permissions](Profiler.md#permissions) | `ALTER ANY DATABASE EVENT SESSION` and `VIEW DATABASE STATE` |
| Agent Jobs | `SELECT` on msdb's job tables (sysadmin has it) | ➖ no SQL Server Agent |
| Backups | `SELECT` on `msdb.dbo.backupset` and `backupmediafamily` (sysadmin has it) | ➖ Azure takes the backups; none are in msdb |
| Health checks: disk free, backups past RPO, failed jobs (from 0.76.0), damaged pages (from 0.97.0) | `VIEW SERVER STATE` and `VIEW ANY DEFINITION` (to see every database's files) for the disk; the Backups grants above; `SELECT` on `msdb.dbo.sysjobs` and `sysjobhistory`; `SELECT` on `msdb.dbo.suspect_pages`. A check the login can't read is *Unknown*, and says which permission | ➖ all four Unknown |
| Config Checks | `VIEW SERVER STATE` for the processors, memory and log fragments; from 0.97.0 `VIEW ANY DEFINITION` for how files grow and every table's constraints, and `SELECT` on `msdb.dbo.suspect_pages`. A check without its permission is *Not checked*, and names it | Nothing extra; `VIEW DEFINITION` in the database to see every table's constraints |
| Security Audit | `VIEW ANY DEFINITION` to list the sysadmin members and orphaned users; without it those two show *Not checked* | ➖ not available (no sysadmin, sa or TRUSTWORTHY; the button is marked N/A) |

```sql
-- Minimum: every screen but Profiler
GRANT VIEW SERVER STATE TO [sqlvitals_login];      -- SQL Server / MI
GRANT VIEW DATABASE STATE TO [sqlvitals_user];     -- Azure SQL Database, in the user DB

-- Optional: Profiler. The page has this script for your login, with only what is missing.
GRANT CREATE ANY EVENT SESSION TO [sqlvitals_login];           -- SQL Server 2022 and later, in master
GRANT ALTER ANY EVENT SESSION ENABLE TO [sqlvitals_login];
GRANT ALTER ANY EVENT SESSION DISABLE TO [sqlvitals_login];
GRANT DROP ANY EVENT SESSION TO [sqlvitals_login];
GRANT ALTER ANY EVENT SESSION TO [sqlvitals_login];            -- SQL Server 2017, 2019 and MI instead
GRANT ALTER ANY DATABASE EVENT SESSION TO [sqlvitals_user];    -- Azure SQL Database
```

> ⚠️ These cover **any** event session on the server, not only SqlVitals': the login could start, stop or drop someone else's, and with `ALTER ANY EVENT SESSION` change them. Withhold them if that's too broad. Only Profiler is unavailable then.

On SQL Server 2022 and later, `VIEW SERVER STATE` includes the finer-grained `VIEW SERVER PERFORMANCE STATE`, which is what the [Deadlocks](Deadlocks.md) page needs to read system_health; granting that one alone is enough for it.

### Check a login before a page fails

From 0.78.0 the first-run flow, and **Check permissions** on a connection's card in Settings, read which of these permissions the login holds, list the pages each missing one affects, and offer one GRANT script for all of them: the server's grants in master, then a user in msdb (when it has none) and its `SELECT`s. On Azure SQL Database it is the one `GRANT VIEW DATABASE STATE`, to run in the database. See [Connections → Check permissions](Connections.md#check-permissions).

### When a permission is missing

From 0.69.0 a screen that can't read for lack of a permission says which one, and shows the script that adds it for the login SqlVitals connects as, for a DBA to run once; then **Refresh**. For example:

```sql
USE [master];
GRANT VIEW SERVER STATE TO [CONTOSO\svc_vitals];
```

It reads SQL Server's errors 229 (a `SELECT` denied on an object, such as an msdb table), 262 and 300 (a permission denied, which the message names), 297 (not named; `VIEW SERVER STATE` is the likely one, and the screen says so) and 916 (no user in the database, fixed with `CREATE USER … FOR LOGIN`). With Entra sign-in the login is the user name of the connection; with none, the script has a placeholder to replace. The error box when a screen first fails to open shows the same script.

### Table Statistics: reading statistics

From 0.86.0. What CI found on all four versions, SQL Server 2017 to 2025: SQL Server shows a table's statistics only to a login with `SELECT` on the statistics' columns, or that owns the table, or in `db_owner`, `db_ddladmin` or sysadmin. Without it, `sys.dm_db_stats_properties` and `sys.dm_db_stats_histogram` return no row and no error, and `DBCC SHOW_STATISTICS` raises error 229.

SqlVitals tells that from statistics never built, where `sys.dm_db_stats_properties` returns a row of NULLs. It says what's missing and offers the script, for the database chosen:

```sql
USE [SalesDb];
GRANT SELECT TO [CONTOSO\svc_vitals];                     -- Statistics health
GRANT SELECT ON [dbo].[Orders] TO [CONTOSO\svc_vitals];   -- one table's details
```

> ⚠️ `SELECT` lets the login **read the table's rows**, even though SqlVitals doesn't. `db_ddladmin` reads statistics without `SELECT`, but it can change the schema. Choose what suits the login, or go without: sizes still show either way. From 0.87.0 the app says this next to the script as well.

**Without the permission** (from 0.87.0), statistics are off rather than half-shown. The Statistics tab says *This login can't read these statistics* in place of the figures and chart, with the script off, for each object it can't read. If every table in the first batch of 50, the largest, is denied, Statistics health stops there, so no more queries are sent: every table shows a dash, and a table's Statistics tab can still read what its own grant allows.

A column-level grant reads only that column's statistics. Statistics health shows a dash for a table with any statistics the login can't read, so it needs them all. The Statistics tab reads the objects it can, and says what's missing for the rest.

### SQL Agent jobs

The [Agent Jobs](Agent-Jobs.md) page reads SQL Server Agent's tables in `msdb`. Members of **sysadmin** can already; for another login, give it a user in msdb and read access to those tables:

```sql
USE msdb;
CREATE USER [sqlvitals_login] FOR LOGIN [sqlvitals_login];   -- skip if it already has one
GRANT SELECT ON dbo.sysjobs         TO [sqlvitals_login];
GRANT SELECT ON dbo.sysjobhistory   TO [sqlvitals_login];
GRANT SELECT ON dbo.sysjobactivity  TO [sqlvitals_login];
GRANT SELECT ON dbo.syssessions     TO [sqlvitals_login];
GRANT SELECT ON dbo.sysjobschedules TO [sqlvitals_login];
GRANT SELECT ON dbo.sysschedules    TO [sqlvitals_login];
GRANT SELECT ON dbo.syscategories   TO [sqlvitals_login];
```

This is read-only: the login can't start, stop or change a job. With `VIEW SERVER STATE` as well, the page can also tell whether the Agent service is running (`sys.dm_server_services`). The *Failed Agent jobs* health check (from 0.76.0) needs only `sysjobs` and `sysjobhistory` of these.

### Backups

The [Backups](Backups.md) page reads the backup history in `msdb`. Members of **sysadmin** can already; for another login, give it a user in msdb and read access to the two tables:

```sql
USE msdb;
CREATE USER [sqlvitals_login] FOR LOGIN [sqlvitals_login];   -- skip if it already has one
GRANT SELECT ON dbo.backupset         TO [sqlvitals_login];
GRANT SELECT ON dbo.backupmediafamily TO [sqlvitals_login];
```

It also reads `sys.databases` and `sys.database_recovery_status`, which every login can see for the databases it can see. This is read-only: the login can't take, restore or delete a backup. The *Backups past RPO* health check (from 0.76.0) runs the same query every 5 minutes on a monitored server, so it needs the same two grants.

### Damaged pages

From 0.97.0 the *Damaged pages* health check and [Config Checks](Configuration-Checks.md) read the pages SQL Server has recorded as damaged. SQL Server lets every login read that table unless someone took it away, so usually there is nothing to do. If they did, for a login that isn't a member of **sysadmin**:

```sql
USE msdb;
CREATE USER [sqlvitals_login] FOR LOGIN [sqlvitals_login];   -- skip if it already has one
GRANT SELECT ON dbo.suspect_pages TO [sqlvitals_login];
```

A connection's [Check permissions](Connections.md#check-permissions) says whether it is missing. Until then the check is *Unknown* and left out of the score.

### Security Audit

The [Security Audit](Security-Audit.md) reads logins, role members and each database's users. A login without `VIEW ANY DEFINITION` sees only itself and a few system principals, so the page lists the sysadmin members and orphaned users only when it has it (sysadmin does):

```sql
GRANT VIEW ANY DEFINITION TO [sqlvitals_login];   -- SQL Server / MI
```

It shows the definitions of logins, users, roles and objects, but no data, and changes nothing. The sa login and TRUSTWORTHY are checked without it. Orphaned users are looked for only in databases the login can open.

Some screens read database-scoped views (Index Health, Stale Stats, Query Store, DB Storage → Top Tables) for the **connection's database**. The login needs to be able to connect to that database. The Query Store page's hints grid (SQL Server 2022+) also needs `VIEW SERVER STATE` (`VIEW SERVER PERFORMANCE STATE` on 2022), which the other screens already need; without it the grid says so and the rest of the tab still loads.

**Table Statistics** can read other databases than the connection's: the Database box offers those the login can open (`HAS_DBACCESS`). A login without the permissions above still sees the names of the tables and indexes it can see; the page says which permission is missing and shows the `GRANT`.

**DB Storage → Database Files** shows each file's used and free space only for databases the login can open (`HAS_DBACCESS`); for the rest they're blank. Sizes, growth and settings are shown for every database either way.

**Check what a login has:**

```sql
-- SQL Server / MI
SELECT HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW SERVER STATE')       AS CanReadDmvs,
       HAS_PERMS_BY_NAME(NULL, NULL, 'ALTER ANY EVENT SESSION') AS CanTrace;

-- Azure SQL Database
SELECT HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DATABASE STATE')              AS CanReadDmvs,
       HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'ALTER ANY DATABASE EVENT SESSION') AS CanTrace;
```

## Compatibility

| | SQL Server (on-premises / VM) | Azure SQL Managed Instance | Azure SQL Database |
|---|---|---|---|
| All monitoring screens | ✅ | ✅ | ✅ (server-level parts skipped) |
| DB Storage: TempDB files, `sp_configure` | ✅ | ✅ | ➖ not available, skipped |
| TempDB page (`sys.master_files`) | ✅ | ✅ | ➖ not available (the button is marked N/A) |
| Query Store / Query Regressions (Query Store source) | 2016+ | ✅ | ✅ |
| Query Store: Waits tab, Log used / TempDB used, *Forced by* | 2017+ | ✅ | ✅ |
| Query Store: Query Store hints | 2022+ | ✅ | ✅ |
| Profiler | Server-scoped XE session | Server-scoped | Database-scoped (`ON DATABASE`) |
| Deadlocks (system_health) | ✅ | ✅ | ➖ not available (no system_health) |
| Agent Jobs (SQL Server Agent) | ✅ (not Express, which has no Agent) | ✅ | ➖ not available (no Agent; the button is marked N/A) |
| Backups (msdb backup history) | ✅ | ✅ | ➖ not available (Azure backs up by itself; the button is marked N/A) |
| Health checks: disk free, backups past RPO, failed jobs, damaged pages | ✅ (Express has no Agent: no job ever fails) | ✅ | ➖ *Unknown*, left out of the score |
| File I/O (`sys.dm_io_virtual_file_stats`) | ✅ Every database | ✅ Every database | ⚠️ The current database's files only; no volumes |
| Config Checks | ✅ | ✅ (compatibility level held to the highest level in use) | ⚠️ This database's MAXDOP, auto-shrink, page verify, constraints and compatibility level only |
| Security Audit | ✅ | ✅ (Microsoft Entra logins and groups too) | ➖ not available (the button is marked N/A) |
| Index `ONLINE = ON` in scripts | Enterprise / Developer | ✅ | ✅ |

Table Statistics' Statistics health and Statistics tab are verified in CI on SQL Server 2017 to 2025, not on Azure SQL Database.

The edition is detected at runtime with `SERVERPROPERTY('EngineEdition')` (5 = Azure SQL Database, 8 = Managed Instance), and queries switch automatically.

On Azure SQL Database the **TempDB**, **Agent Jobs**, **Backups** and **Security Audit** buttons are disabled: from 0.45.1 they're dimmed and marked **N/A**, and hovering one says why. They come back when you switch to a server that has them.

## Identifying SqlVitals on your server

The [collector service](Collector-Service.md)'s sessions use its own account and name themselves **SqlVitals Collector**. SqlVitals sessions use the login you configured, and from 0.44.1 name themselves **SqlVitals** (`program_name` in `sys.dm_exec_sessions`, *ApplicationName* in traces and audits), unless *Additional parameters* sets another `Application Name`. You can filter on it, or cap it with a Resource Governor classifier. The Profiler event session is named `SqlVitals_SpTrace` (configurable with `TraceSettings:SessionName`).
