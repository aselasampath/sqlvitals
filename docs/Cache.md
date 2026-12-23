# Cache

SqlVitals can keep slow, rarely changing results on your PC, encrypted, so pages open fast and your servers aren't asked the same thing twice. A page showing cached data always says so, with how old it is, and live data is always one click away.

> **Where:** ⚙️ Settings → **Cache** (Monitoring group), and the chip beside a page's title · **Since:** 0.90.0 ([#257](https://github.com/aselasampath/sqlvitals/issues/257), part of [#256](https://github.com/aselasampath/sqlvitals/issues/256))

## What is cached

From 0.90.0, **server info**: each server's edition, version, whether it is Azure SQL Database, and the permissions SqlVitals' login holds there. SqlVitals reads these when it first connects to a server, to choose which queries it can run. With the cache, the next session reuses them after one cheap check: the server's version string (`@@VERSION`) and when it last started (tempdb's `create_date`). If either changed, an upgrade or a restart, they are read again.

From 0.91.0 ([#258](https://github.com/aselasampath/sqlvitals/issues/258)), **[Index Health](Index-and-Statistics-Maintenance.md#index-health) and [Stale Stats](Index-and-Statistics-Maintenance.md#stale-statistics)**:

Each is checked first against the connection's **database**: which database it is (a connection without one follows the login's default), its `create_date` (a restore changes it) and the newest `modify_date` of its tables (creating or rebuilding an index changes it). Then:

| Result | Also checked against | Kept for (Normal) |
|---|---|---|
| Fragmentation (`sys.dm_db_index_physical_stats`), the slowest query in the app: one result per **Min Frag %** and **Min Page Count** | Nothing else: a restart doesn't change fragmentation | 12 h |
| Missing indexes, unused indexes, duplicate indexes (from 0.99.0), index usage | The server's version and start time: these DMVs reset when it restarts | 30 min |
| Stale statistics | The server's version and start time, and the newest statistics update (`STATS_DATE`), so an `UPDATE STATISTICS`, yours or SQL Server's own, is seen; from 0.95.0 also the database's compatibility level and `AUTO_UPDATE_STATISTICS`, which they are judged by | 30 min |

So opening Index Health again within 12 hours doesn't scan the database unless an index was created or rebuilt: the Fragmentation tab says *… · scanned 3 h ago*, and its own **↻ Refresh** scans again. What these checks can't see is left to the maximum age and Refresh: fragmentation growing with writes, an index reorganized, usage counts moving on. On Azure SQL Database, which reports no start time, a failover isn't noticed either. Missing indexes that couldn't be [compared with the existing ones](Index-and-Statistics-Maintenance.md#compared-with-existing-indexes) aren't kept.

From 0.92.0 ([#259](https://github.com/aselasampath/sqlvitals/issues/259)), **[Query Store](Query-Performance.md#query-store)'s ended intervals, query text and plans**. Once a Query Store interval has ended, its figures are final, so:

| Result | Kept | Checked against |
|---|---|---|
| [Over Time](Query-Performance.md#over-time): the database's totals per interval | The intervals that had ended | One query: the database's `create_date` (a restore), Query Store's interval length and state, and that the newest interval kept is still there (`ALTER DATABASE … SET QUERY_STORE CLEAR` deletes them all) |
| A query's details: its executions per interval and plan | The intervals that had ended, per query | The same, the query's text (`statement_sql_handle`) and its plans (a plan removed takes its rows with it) |
| A query's text, by `query_text_id` | As read | Its `statement_sql_handle` |
| A plan's XML, by `plan_id` | As read | The plan's query, hash and first compile time; a plan Query Store no longer has is removed |

Opening a 7-day report again reads only the intervals that started since the last load (and, for a longer period, those before the oldest kept), and merges them: the chip says **Partly cached**, and its tooltip up to when the intervals came from the cache. **Refresh** reads the whole period again, and what it reads replaces that part of what was kept (a longer period kept before stays). A query's window opened after a Refresh, or while the page is set to *Always show live data*, reads live too. None of these has a maximum age. Query text and plans are kept only when query text is kept in full (see [Privacy](#privacy)).

Read live every time: Query Store's settings and health, Top Queries, High Variation, Waits, Forced Plans and hints, which rank or change too often to merge. Not seen until Refresh: Query Store's own cleanup (size-based, or of stale queries) or `sp_query_store_reset_exec_stats` removing a query's rows from an interval already kept.

From 0.93.0 ([#260](https://github.com/aselasampath/sqlvitals/issues/260)), **[Table Statistics](Index-and-Statistics-Maintenance.md#table-statistics)' table list, index sizes and histograms**:

| Result | Checked against | Kept for (Normal) |
|---|---|---|
| The list of databases | Nothing: a database added or taken offline shows after it, or on Refresh | 1 h, then shown while it is read again |
| A database's tables, their sizes and identity columns | One query on that database's catalog views: its `create_date` (a restore), how many user tables it has, and the newest table `modify_date` (a table created or altered, an index created or rebuilt) | 1 h, then shown while it is read again |
| A table's index sizes, reads and writes | The same query for that table: its `modify_date`, its indexes, and when the server started (reads and writes count from then) | 30 min, as Index Health's usage |
| A statistic's histogram and density vector | Its header, read live each time: `last_updated`, rows, rows sampled and steps from `sys.dm_db_stats_properties` | Until the statistic is updated |

Rows, sizes and an identity column's last value (from 0.98.0) move on with every insert, which nothing here checks: they are as old as the chip says. **Refresh** reads them again.

**Locked stays Locked.** A table under a schema change (`ALTER TABLE`, an offline rebuild, `TRUNCATE`) is read live, so it shows as *Locked*, never as the sizes or histogram kept from before: the check reads which tables are locked now (`sys.dm_tran_locks`), and a statistic's header waits on the lock just as a live read does. A list read while a table was locked, or with a part that couldn't be read, is shown but not kept.

**A statistic's header is always live**, because it is what the Statistics tab shows (its modifications move on with every write) and it is the check. Only when `last_updated`, rows, rows sampled and steps are what they were are the histogram and density taken from the cache: the tab then says *Histogram and density: Cached · verified*, with when they were read. After `UPDATE STATISTICS`, yours or SQL Server's own, the next open reads the new histogram.

**The table list shows at once.** On a database with thousands of tables, the list from the cache shows straight away. Past its maximum age it still does, with its age, and the page reads it again in the background: the chip says **Getting live data…** until it arrives, then the rows are replaced under your selection and filters, which stay. Statistics health already rated is kept for each table; the tables not yet rated are rated then. Such a list is kept for at most 7 days (Normal; as long as server info), and isn't shown at all if its check says the database changed.

Read live every time: Statistics health, and the list of a table's statistics objects.

From 0.94.0 ([#261](https://github.com/aselasampath/sqlvitals/issues/261)), **[Config Checks](Configuration-Checks.md) and the [Security Audit](Security-Audit.md)**, since server settings, logins and permissions change rarely:

| Result | Checked against | Kept for (Normal) |
|---|---|---|
| Config checks | One query of catalog views: the server's version and start time (an upgrade or a restart, and with it the processors and memory), the connection's database, whether the login has `VIEW SERVER STATE` (or, from SQL Server 2022, `VIEW SERVER PERFORMANCE STATE`) and, when it has, the processors and memory SQL Server can use (process affinity, hot-added memory), the three `sp_configure` options (set or in use), each database's compatibility level, auto-shrink and page verify, and TempDB's data files (how many, their sizes and growth). From 0.97.0 also each database's last clean CHECKDB and its age in days, how every file grows, each log's size and how often it grew or shrank, the damaged pages in msdb, the connection's database's constraints, the page's limits, and the day | 1 h |
| Security audit | Nothing: no cheap query says that a login was created or enabled, someone was added to sysadmin, a database was marked `TRUSTWORTHY` or a user orphaned | 1 h |

So opening either page again shows the last results at once, with how old they are: *Checked 20 min ago* (Config Checks) or *Audited 20 min ago* (Security Audit) under the grid, and the chip says *Cached · verified* or *Cached · 20 min ago*. After you change something, **↻ Check again** or **↻ Audit again** (or Refresh, F5, the chip) reads the server. A result read while a query in it failed for a reason that may pass (a timeout, a database that went offline as it was read) is shown but not kept; a database already offline or restoring when the audit runs is shown as *Not checked*, and kept like that, until the audit's age or **Audit again**. A [permission check](Connections.md#check-permissions) drops both, since they say what the login couldn't read rather than fail, so a `GRANT VIEW SERVER STATE` or `VIEW ANY DEFINITION` is seen at once. The [health score](Health-Dot-and-Background-Monitoring.md) and the Home tiles don't read either page's results, cached or not.

**Never cached:** live pages (Live charts, Waits, Processes, blocking, SP Trace, open transactions, TempDB, Alerts) and the [permission check](Connections.md#check-permissions), which always asks the server.

## Cached or live: the chip beside a page's title

A page that shows data that can be cached has a chip beside its title:

| Chip | When |
|---|---|
| 🕓 **Cached · 2 h ago** (accent outline) | Everything shown came from the cache |
| 🕓 **Cached · verified 1 min ago** | From the cache, after a live check that it hasn't changed (a histogram whose `last_updated` is the same) |
| 🕓 **Partly cached** | Merged from the cache and the server (Query Store's closed intervals and the current one) |
| ⟳ **Getting live data…** | A live read is running, or (Table Statistics) an expired list is read again in the background; the cached rows stay on screen meanwhile |
| ✓ **Live · just now** | Read from the server on this load |
| ⚠ **Live read failed · showing cached from 2 h ago** | The live read failed (server down, timeout, permission): the cached rows stayed, and the error is shown as usual |

- **Hover** for the exact time it was read (your local time and UTC), the connection, and what came from the cache, such as *Over Time: intervals that started before 01/12/2026 10:00 (08:00 UTC) from the cache, the rest read live*. On a page with tabs (Query Store) the chip is the tab's on screen.
- **Click the chip, press Refresh or F5** to read the server, bypassing the cache. The cached rows stay on screen with the [loading bar](Working-with-Grids.md#loading-or-empty) until the live data arrives, so the page never goes blank, and your filters, sort and selection are kept. The live result replaces what was cached.
- **▾ beside the chip** opens its menu: **Get live data**, and **Always show live data on this page**, which turns the cache off for that page only. It's saved, and listed in Settings → Cache, where **Use the cache again** turns it back on.
- The age moves on while the page is open. A screen reader hears the chip as, for example, *Data source: Cached, 2 h ago. Press to get live data.*
- **Copy, Copy All, Export to CSV** and the [Export for AI](Export-for-AI.md) report from a page showing cached data start with a line saying so, and when it was read.
- With **Cache slow results** off there is no chip: everything is live.

## When a cached result is no longer used

1. **Refresh** on its page (or the chip, or F5) reads it again and replaces it.
2. **It changed on the server**: each kind checks its own sign first, cheaply (server info: the version string and start time; Index Health and Stale Stats: the database, its `create_date` and its last index change; Query Store: the database's `create_date`, the interval length, and that the newest interval kept is still there; Table Statistics: the database's tables, a table's indexes, a statistic's `last_updated`; Config Checks: the version, start time and the settings they read; and see the tables above). If the check itself fails, the result is read live and not reused.
3. **It's older than its kind's maximum age** (see [Freshness](#freshness)). An expired result is never shown as if current: the page reads the server, as it would without a cache. Table Statistics' database and table lists are the exception: shown with their age and *Getting live data…* while the page reads them again in the background, up to 7 days old (Normal).
4. **The connection is deleted, or its server, database or login is changed** (the user name, the sign-in type, or its additional parameters). Renaming it, or a new password, keeps its results.
5. **A query fails for a missing permission**: that connection's results of that kind are dropped, so a GRANT is seen. A [permission check](Connections.md#check-permissions) drops the connection's server info, config checks and security audit too.
6. **The privacy settings get stricter** (see [Privacy](#privacy)): what they no longer allow is deleted straight away.
7. **A new version of SqlVitals** changes how a kind is stored: the older entries are ignored and deleted.
8. **The size limit** is reached: the results used least recently go first.
9. **Clear cache now**, or closing SqlVitals with *Only while SqlVitals is open*.

When SqlVitals starts, expired results are purged in the background.

## Settings

⚙️ Settings → **Cache**, in the Monitoring group. Changes save and apply as you make them, and appear in the [activity log](Settings.md#activity-log).

| Setting | Choices | Default |
|---|---|---|
| **Cache slow results** | On / Off. Off reads every page live, stops reading and writing the cache, and deletes `cache.db` | On |
| **Keep cached results** | *Between sessions, until they expire* / *Only while SqlVitals is open*. The second deletes the cache when SqlVitals closes, or when it next starts if it didn't close cleanly | Between sessions |
| **Freshness** | Short / Normal / Long (the table below) | Normal |
| **Cache query text, plans and statistics values** | On / Off | On |
| **Size limit** | 50 MB to 2 GB | 200 MB |
| **Clear cache now** | A button showing the cache's size; recorded in the activity log | |

Below them, **Pages that always show live data** lists each page whose chip has *Always show live data on this page* ticked, with **Use the cache again**.

### Freshness

The longest a result stays good, by kind:

| Kind | Short | Normal | Long |
|---|---|---|---|
| Server info | 1 d | 7 d | 30 d |
| Fragmentation scan | 2 h | 12 h | 48 h |
| Table and index sizes, database lists, config checks, security audit | 15 min | 1 h | 6 h |
| Index usage, missing and duplicate indexes, stale statistics | 10 min | 30 min | 2 h |

Results that never change once read (closed Query Store intervals, a query's text or a plan by its id, a histogram for one `last_updated`) have no maximum age. Only the size limit, a clear, or their own check removes them.

Table Statistics' database and table lists are shown past their maximum age while they're read again in the background, and kept for as long as server info (1, 7 or 30 days).

Why between sessions by default: most of the time saved comes from the slow scans not running again on the next start. Choose *Only while SqlVitals is open* on a shared PC, or where policy says nothing may be left on disk.

## Privacy

- **Its own file:** `%LocalAppData%\SqlVitals\cache.db` (SQLite), apart from the [monitoring history](Monitoring-History-Database.md). Deleting it loses nothing. The [collector service](Collector-Service.md) never reads or writes it.
- **Encrypted:** each result is compressed JSON encrypted with Windows **DPAPI** for your Windows user, with SqlVitals' own entropy. Only your Windows account on this PC can read it; a copy taken elsewhere, or read by another user, is useless. As with `settings.dat`, a program running as you could ask Windows to decrypt it: see [What DPAPI protects](Security-and-Privacy.md#what-dpapi-protects-and-what-it-doesnt).
- **No server name, login, password or connection string** is written. Results are kept under each connection's id; each entry's plain columns are that id, the kind, a scope within it (a SHA-256 hash of a database's name, object and statistics ids, a query or plan id, or a fragmentation scan's criteria), when it was read and last used, and a **hash** of its check.
- **Query text follows** *Store query text in history* ([Monitoring & history](Settings.md#monitoring--history), from 0.77.0). Plans, and Query Store's query text (which the page shows and copies as it is, so a copy without literals couldn't stand in for it), are cached only when it is *Full*; with *Without literals* or *Off* neither is. Turning **Cache query text, plans and statistics values** off means query text, plan XML and histogram values (`RANGE_HI_KEY`, real values from your tables) are never cached: the Statistics tab then reads each histogram live (a test scans `cache.db` for a key to make sure). Making either stricter deletes what is already cached straight away.
- **A damaged or unreadable `cache.db`** (or one written by a newer SqlVitals, or for another user) is deleted and started again. It never stops SqlVitals starting, and a page simply reads the server.

## Under the hood

For contributors: see [Architecture → Caching](Architecture.md#caching).
