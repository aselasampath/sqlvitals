# SP Trace

**🛰️ SP Trace** shows **stored-procedure calls as they happen**: which procedure, how long it took, how much CPU and I/O it used, and who called it. It's like a lightweight, stored-procedure-only Profiler.

> **Where:** sidebar → 🛰️ SP Trace · **Use it when:** you need to see exactly what an application is calling, or catch an intermittently slow procedure · **Needs:** permission to make an event session and read it; the page checks, and has the `GRANT` (see [Permissions](#permissions))

## How to use it

**The verdict** (from 0.65.0) says what the capture is doing: *Not capturing* (with **Start Trace**), *Capturing; no call yet*, *Capturing: 5 calls so far* with the slowest call, *This login can't capture calls* with what it is [missing](#permissions), *Stopped, with 1,204 calls captured*, or, in amber, *Capturing, but 340 events were dropped*. **Start Trace**, **Stop Trace** and **Show the slowest** do what they say. See [The page template](Getting-Started.md#verdict-first-then-the-detail).

![SP Trace: the verdict says the trace is capturing, 5 calls so far, above the trace's controls and the calls](images/page-template/sp-trace.png)

1. Set **Min duration (ms)**: only calls at least this slow are captured. **On a busy server, start high** (e.g. 100 ms) and lower it if needed.
2. Pick a **Poll** interval: how often new calls are fetched.
3. Press **● Start Trace**. It's unavailable while the login lacks a [permission](#permissions).
4. Watch the calls come in. **Auto-scroll** keeps the newest call in view. **Clear** empties the list.
5. Press **■ Stop Trace** when you're done. The trace also stops when you leave the page or [exit the app](#closing-sqlvitals-while-a-trace-runs). Closing or minimizing the window only [hides it to the notification area](Notifications-and-Tray.md#running-in-the-notification-area) by default, and a running trace **keeps running** until you stop it or choose **Exit**.

### Closing SqlVitals while a trace runs

SqlVitals drops the trace's event session from the server before it closes, so nothing keeps collecting there.

- **The server answers at once:** SqlVitals closes at once.
- **It is slow:** the window stays, greyed out, and says **Stopping the SP Trace on …, then SqlVitals closes**, for up to 20 seconds.
- **It doesn't answer in time, or refuses:** SqlVitals closes anyway and writes it to the log. The session stays on the server until the next time you open that server in SqlVitals on the same PC, which drops it.
- **Windows is signing out or shutting down:** SqlVitals waits 2 seconds at most.

A session that a crash left behind goes the same way. SqlVitals drops only sessions it made itself on this PC, and never one that another running copy uses. A session made on **another** PC is dropped by SqlVitals on that PC.

### Live Calls tab

> From 0.103.0 the calls are the whole page. **By Procedure** is gone: for what each procedure costs, use [Resource Queries](Resource-Queries.md) → **Group by object**.

One row per call: **Time, Procedure, Parameters / SQL, Dur (ms), CPU (ms), Reads, Physical, Writes, Rows, Result, Called by, Level, SPID, Login, Application, Host, Event**. A procedure another one called has its own row too; [Called by and Level](#called-by-and-level) say which.

**From 0.102.0 a call is one row**, with what it ran with and how it ended:

| Column | Shows |
|---|---|
| **Parameters / SQL** | The values the call ran with, such as `@CustId=8812, @From='2026-01-01'`. An output parameter shows what it returned, a table-valued one how many rows it had. For SQL sent as text, the query on one line, then its values. A statement SqlVitals can't parse shows as captured. |
| **Result** | **OK**, **Error** or **Abort**. *Error* is an error that nothing caught, in the call or in what it called; hover it, or open the drawer, for the message. A client timeout is *Abort*, or *Error* on SQL Server 2025. |
| **CPU, Reads, Physical, Writes** | **Blank when the server doesn't report them**, as for a procedure called by another one. Blank isn't 0. |

- **`EXEC` sent as text** (a query window), or inside `sp_executesql` (EF Core, Dapper), shows as the procedure's call, with its real values.
- **A batch that does more than call one procedure** has a row of its own, *(T-SQL)*, and the procedures it ran show it as their caller.
- **`@Id=@CustId (variable)`** is a variable's name, not a value: for a procedure called by another one the trace has only what was written. The application's own call, above it, has the real values.

> **Parameter values can be personal data.** They stay in memory while the page has them, and never go to the history, the cache or Export / AI. **Copy** and **Export to CSV** do write them.

Narrow the list with the filters above it:

| Filter | Shows |
|---|---|
| **Search** | Procedure name or statement text contains… |
| **Database / Login / Application / Host / Event / Result** | Only the values ticked (from 0.83.0). Each box opens a list with a check box per value captured, and **(All)** at the top. Tick as many as you like: a call shows when its value is any of those ticked, and when it matches every box. Nothing ticked, or **(All)**, means no filter. |
| **SPID** | One session |
| **Dur ≥ / CPU ≥ / Reads ≥** | Only calls at least this heavy |
| **Hide sp_reset_connection** | Hides connection-pool resets, which are noise for most investigations |
| **Hide sp_executesql** | Hides parameterised ad-hoc batches. Their statement text is often the real query, so untick this if you're hunting an ORM's SQL. |
| **Top-level only** | Off by default (from 0.84.0). Shows only the calls the application made (**Level** 1). Totals over the rows then aren't counted twice. A call whose caller isn't known yet stays (see [below](#called-by-and-level)). |
| **Hide SqlVitals calls** | On by default (from 0.83.0). Hides the calls SqlVitals itself makes while the trace runs: reading the trace's ring buffer, refreshing its pages, and the [collector service](Collector-Service.md) if it watches this server. They show as application **SqlVitals** or **SqlVitals Collector**. Untick it to see them again: the trace keeps running. |

A closed box shows what's ticked: **(All)**, the value itself when one is ticked, or **3 selected**; hover it for the full list. Values you've ticked stay in the list after their calls have left the buffer (it keeps the newest 5,000), and the list stays open, with its ticks, while new calls arrive. **Esc** closes it.

> **Known limit:** **Hide SqlVitals calls** knows SqlVitals's calls by their application name. If you gave a connection its own `Application Name` in its [additional connection parameters](Connections.md), SqlVitals keeps that name, so its calls aren't recognised and still show. To hide them too, take `Application Name` out of that connection's additional parameters, so its calls are named **SqlVitals** again.

**Clear filters** puts every filter back to how the page opens: nothing ticked, **Hide sp_reset_connection** and **Hide SqlVitals calls** on, **Hide sp_executesql** and **Top-level only** off. Click a row to open it in the [details drawer](Working-with-Grids.md#details-beside-the-grid) (from 0.65.0, instead of the statement pane under the list): each parameter with its full value, its figures, its **Statement** with **Copy** (it can be run in SSMS as it is), and the procedure's cached execution plan as a [graphical plan](Execution-Plans.md), drawn there by **Show the plan** or in a window by **Open in window** (what **View Plan** did). The drawer shows **Called by** and **Level** too, and fills them in if the caller is read while the call is open. **Copy All** and **Export to CSV** on the grid include both columns.

### Called by and Level

From 0.84.0. When `dbo.A` calls `dbo.B`, each one ends and gets its own row. These two columns say how the rows belong together:

| Column | Shows |
|---|---|
| **Called by** | The procedure that called it, as the trace names it (usually without its schema). ***(client)*** for a call the application made, ***(T-SQL)*** for one run by a batch or a query with more in it. **Empty** when the caller isn't known (below). |
| **Level** | 1 for the application's call, 2 for a procedure that one called, 3 for one called by that, and so on. Empty when the call can't be tied to its request. |

A procedure that calls itself shows the outer call as its caller.

> **Durations add up twice.** `B`'s duration is already in `A`'s. To total the time over the grid, tick **Top-level only** first.

**How the caller is found.** The trace runs with causality tracking on, so every event carries an *activity id*: one GUID for every event of a request, and a number that counts up as they fire. A procedure ends after every procedure it called, so within one request a call's caller is the next call to end whose time span (its end, less its duration) holds it. Nothing more is asked of the server: this is worked out in the app, again at every poll.

**When Called by is empty:**

- **The caller hasn't ended yet.** A caller's event comes in after its children's, so a procedure still running leaves its children without one. Until it ends they show level 1, and **Top-level only** shows them; Called by and Level fill in at the poll after it ends, on the same rows.
- **The procedure was run without the word `EXEC`** (`dbo.A 1` as the first line of a batch). Only batches that contain `EXEC` are captured, so its caller isn't known, and it has no CPU, reads or result.
- **The caller's event was lost**: dropped by the ring buffer under load (the verdict says so), or the caller is in another database (the trace captures only the connected one).
- **The event has no activity id.** Then Level is empty too; a client's event is still the client's.

**Min duration** doesn't break it: a procedure never runs longer than the one that called it, so if a call was captured, its caller was too. A function or trigger in between isn't captured, so a procedure it called shows the procedure above it as its caller.

> **Known limit:** the server's event timestamps are in whole milliseconds. A call that took under a millisecond, made straight before another one, can be read as called by that next one (its level one too deep). It's still counted as nested, so **Top-level only** totals stay right.

## Permissions

**Changed in 0.103.0.** Opening the page needs none of these. SqlVitals checks them when the page opens and again at **Start Trace**. If one is missing, the verdict names it, **Show the GRANT script** has the lines for your login and server version, and **Check again** reads them again once a DBA has run it.

A capture has to create an event session, start it, read it, stop it and drop it:

| Step | SQL Server 2017, 2019 | SQL Server 2022 and later | Managed Instance | Azure SQL Database |
|---|---|---|---|---|
| Create | `ALTER ANY EVENT SESSION` | `CREATE ANY EVENT SESSION` | `ALTER ANY EVENT SESSION` | `ALTER ANY DATABASE EVENT SESSION` |
| Start | *(the same)* | `ALTER ANY EVENT SESSION ENABLE` | *(the same)* | *(the same)* |
| Stop | *(the same)* | `ALTER ANY EVENT SESSION DISABLE` | *(the same)* | *(the same)* |
| Drop | *(the same)* | `DROP ANY EVENT SESSION` | *(the same)* | *(the same)* |
| Read | `VIEW SERVER STATE` | `VIEW SERVER PERFORMANCE STATE` | `VIEW SERVER STATE` | `VIEW DATABASE STATE` |

- **A broader permission counts too**: `ALTER ANY EVENT SESSION` or `VIEW SERVER STATE` on 2022 and later, or sysadmin.
- **Without all of them nothing is created**, so no session is left that the login can't drop. There is no fallback to totals any more.
- **On Azure** the narrow permissions count if the login has them, but the script asks for the broad ones: the narrow ones haven't been tested there.
- **Settings → Check permissions** doesn't ask for these: its script only grants reads.

> ⚠️ **What this also allows:** each one covers **every** event session on the server (or database), not only SqlVitals', so the login could start, stop or drop someone else's; with `ALTER ANY EVENT SESSION` it could change them too. A capture also shows the SQL and the parameter values other users send. If that's too broad for your environment, don't grant it: the rest of SqlVitals works without.

## Impact on the server

**Nothing else runs beside it unless you asked for it.** With **Start monitoring automatically** off (the default for a new installation, from 0.46.0), opening SqlVitals to trace sends no Live Metrics queries, history snapshots or Process Map polling to the server: only the check every connection makes once (its edition, version and the login's permissions) and the trace itself. If monitoring is on for the connection, its Live Metrics query keeps running every 10 s beside the trace; stop it with **■** in the sidebar's server header if you want the trace on its own. See [Starting and stopping monitoring](Health-Dot-and-Background-Monitoring.md#starting-and-stopping-monitoring).

Tracing a busy server isn't free, so SP Trace:

- **never starts on its own**; you press Start;
- captures **only the connected database**;
- caps its buffer (4 MB, 1,000 events) and applies **Min duration** on the server, so fast calls cost almost nothing;
- **warns you** in the verdict if events are dropped or truncated, instead of making the server look quiet.

---

### Under the hood

**Event session lifecycle.** The session is named after the copy that made it (`TraceSessionName`): `SqlVitals_SpTrace` (`TraceSettings:SessionName`), then a hash of the PC, the process id, when the process started and a number, such as `SqlVitals_SpTrace_1a2b3c4d_18484_6949a1c0_1`. So two running copies never share one. It uses a `ring_buffer` target, and is **created on Start and dropped on Stop**, on leaving the page and on exit (hiding the window to the notification area doesn't count). On exit `MainWindow.OnClosing` calls `ShellViewModel.StopTraceForExitAsync`, which cancels a poll or start in flight and drops the session off the window's thread; if that takes over 250 ms the window stays open until it ends, for up to 20 s. When Windows is ending the session, `Shutdown` allows it 2 s instead.

**Leftover sessions.** After connecting to a server, the shell calls `DropLeftoverTracesAsync` in the background. It drops the sessions whose name says they were made on this PC by a process that no longer runs (or by this one, for a trace that is over). When it can't tell whether the process runs, it leaves the session. Starting a trace also drops one named plain `SqlVitals_SpTrace`, which versions before 0.96.1 made.

**Four events are captured:**

| Event | Gives |
|---|---|
| `rpc_completed` | A call through `CommandType.StoredProcedure`, or `sp_executesql`: its values, figures and result |
| `sql_batch_completed` | `EXEC dbo.usp_X` sent as text. Only batches whose text contains `EXEC`; one that turns out to call no procedure is left out |
| `module_end` | Each procedure that ran, nested ones included: its duration and rows, no CPU, reads or writes |
| `error_reported` | Errors over severity 10. `rpc_completed` says *OK* after `RAISERROR` and after a statement that failed, so its own result isn't enough. One a `TRY … CATCH` took doesn't count |

`module_end` is narrowed to stored procedures by `object_type`, and the batches by their text, on the server. SQL Server 2017 to 2025 accept both. Where a server refuses the first, `CreateAndStartSessionAsync` retries without it and the app filters instead; where it refuses the second, no batches are captured, as every query would push the calls out of the buffer.

**Scope.** Azure SQL Database uses a database-scoped session (`ON DATABASE`, `sys.dm_xe_database_sessions` / `_session_targets`). On-premises uses the server-scoped equivalents. The branch follows `IsAzureSqlDatabaseAsync()`.

**Permission check.** `SpTrace/Permissions.sql` asks `HAS_PERMS_BY_NAME` for each name; `NULL` means the server doesn't have it. `TracePermissions.Evaluate`, a pure function, says what is missing and writes the script. `StartTraceAsync` checks again and throws `TracePermissionException` before it makes anything.

**Parsing.** Ring-buffer XML is shredded in C# (`SpTraceXmlParser`), not with T-SQL `.nodes()`, so the monitored server doesn't spend CPU on it. It is pure, and unit-tested.

**Values** are read by `CallTextReader`, with ScriptDom: Extended Events has no field for parameters, but writes the call as T-SQL. A variable is replaced by a value only when the text says what it holds.

**One row per call, Called by and Level** come from `TraceCalls.Resolve`, a pure function. It groups a request's events by the GUID of `attach_activity_id` (`GUID-sequence`), orders them by sequence (the order they ended), and walks them once: each call adopts the latest calls without a caller that began after it began (1 ms slack for the timestamps' precision) and ended after it began. A client's event and the `module_end` of the procedure it called become one row. Durations are kept in microseconds (`SpTraceEvent.DurationUs`) for the spans. `SpTraceCallList` works out again only the requests with new events, and updates their rows in place.

**Removing a leftover session by hand** (only for one made on a PC that no longer runs SqlVitals). A trace that is running is listed too:

```sql
-- On-premises: lists the DROP for each one; run those you want
SELECT 'DROP EVENT SESSION ' + QUOTENAME(name) + ' ON SERVER;'
FROM sys.server_event_sessions WHERE name LIKE 'SqlVitals[_]SpTrace%';

-- Azure SQL Database
SELECT 'DROP EVENT SESSION ' + QUOTENAME(name) + ' ON DATABASE;'
FROM sys.database_event_sessions WHERE name LIKE 'SqlVitals[_]SpTrace%';
```
