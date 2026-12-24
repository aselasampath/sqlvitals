# Profiler

**🛰️ Profiler** shows **calls as they happen**: which procedure or query, the values it ran with, how long it took, how much CPU and I/O it used, and who called it.

> **Called SP Trace before 0.104.0.** It then showed stored-procedure calls only. Now you choose [what to capture](#what-to-capture).

> **Where:** sidebar → 🛰️ Profiler · **Use it when:** you need to see exactly what an application is calling, or catch an intermittently slow procedure · **Needs:** permission to make an event session and read it; the page checks, and has the `GRANT` (see [Permissions](#permissions))

## How to use it

**The verdict** (from 0.65.0) says what the capture is doing: *Not capturing* (with **Start**), *Capturing; no call yet*, *Capturing: 5 calls so far* with the slowest call, *This login can't capture calls* with what it is [missing](#permissions), *Stopped, with 1,204 calls captured*, or, in amber, *Capturing, but 340 events were missed* (see [When events are missed](#when-events-are-missed)). **Start**, **Stop** and **Show the slowest** do what they say. See [The page template](Getting-Started.md#verdict-first-then-the-detail).

![Profiler: the verdict says the trace is capturing, 5 calls so far, above the trace's controls and the calls](images/page-template/sp-trace.png)

1. Tick [what to capture](#what-to-capture), and set **Min duration (ms)**: only calls at least this slow are captured. **On a busy server, start high** (e.g. 100 ms) and lower it if needed.
2. Pick a **Poll** interval: how often new calls are fetched.
3. Press **● Start**. It's unavailable with nothing ticked, or while the login lacks a [permission](#permissions).
4. Watch the calls come in, newest first. **Pause** holds the list still to read it; see [Reading while it runs](#reading-while-it-runs). **Clear** empties the list.
5. Press **■ Stop** when you're done. The trace also stops when you leave the page or [exit the app](#closing-sqlvitals-while-a-trace-runs). Closing or minimizing the window only [hides it to the notification area](Notifications-and-Tray.md#running-in-the-notification-area) by default, and a running trace **keeps running** until you stop it or choose **Exit**.

### What to capture

From 0.104.0. The choices apply **on the server** when you press **● Start**, and are locked until **■ Stop**. The verdict says what the running capture takes in.

| Choice | Captures |
|---|---|
| **Stored procedures** (ticked) | Procedure calls, called directly or by an `EXEC` sent as text (also one inside `sp_executesql`, as EF Core and Dapper send it), and the procedures those call. |
| **T-SQL** | SQL sent as text, and parameterised queries (`sp_executesql`). A batch that only calls one procedure is a procedure call, not T-SQL. |
| **Statements inside procedures** | Each statement a procedure runs, as a *(statement)* row under its procedure, with its own CPU and reads. The `EXEC` of another procedure isn't a row of its own: it gives that procedure's row the **CPU and reads** the server doesn't report for it otherwise. |
| **Databases: This one / All** | The connection's database, or every one on the server. **All** isn't offered on Azure SQL Database, where a capture belongs to one database. |

> ⚠️ **T-SQL, statements and All can each mean far more events.** The buffer holds the newest 1,000 between two polls, so on a busy server the calls you want can be pushed out. Set a **Min duration** first.

A kind that isn't ticked has no rows. Before 0.104.0 parameterised queries always showed, and **Hide sp_executesql** hid them.

### Reading while it runs

From 0.105.0.

- **Pause** holds the list still. The capture and the reading go on, and the button says how many calls wait: **Resume (120 waiting)** shows them. Pausing doesn't stop anything on the server; **■ Stop** does.
- **A selected call stays where it is** in the window, with its neighbours, while calls arrive above it. So does a list you scrolled down with **Auto-scroll** off.
- **Auto-scroll** keeps the newest call in view. It waits while a call is selected, or while the list is sorted by a column other than **Time**.
- The list keeps the newest **10,000** calls (5,000 before).

### When events are missed

The server keeps a capture's newest 1,000 events. If more than that arrive between two polls, the oldest go before SqlVitals reads them. The verdict turns amber and says how many, and still says so after **■ Stop**. A quiet server never shows it.

To miss fewer: raise **Min duration**, tick less under [What to capture](#what-to-capture), or pick a shorter **Poll**.

> Before 0.105.0 the page went by the server's own count of dropped events, which stays 0 when this happens, so nothing was said.

### Closing SqlVitals while a trace runs

SqlVitals drops the trace's event session from the server before it closes, so nothing keeps collecting there.

- **The server answers at once:** SqlVitals closes at once.
- **It is slow:** the window stays, greyed out, and says **Stopping the capture on …, then SqlVitals closes**, for up to 20 seconds.
- **It doesn't answer in time, or refuses:** SqlVitals closes anyway and writes it to the log. The session stays on the server until the next time you open that server in SqlVitals on the same PC, which drops it.
- **Windows is signing out or shutting down:** SqlVitals waits 2 seconds at most.

A session that a crash left behind goes the same way. SqlVitals drops only sessions it made itself on this PC, and never one that another running copy uses. A session made on **another** PC is dropped by SqlVitals on that PC.

### The calls

> From 0.103.0 the calls are the whole page. **By Procedure** is gone: for what each procedure costs, use [Resource Queries](Resource-Queries.md) → **Group by object**.

One row per call: **Time, Procedure, Parameters / SQL, Dur (ms), CPU (ms), Reads, Physical, Writes, Rows, Result, Called by, Level, Database, SPID, Login, Application, Host, Event**. A procedure another one called has its own row too; [Called by and Level](#called-by-and-level) say which.

**From 0.102.0 a call is one row**, with what it ran with and how it ended:

| Column | Shows |
|---|---|
| **Parameters / SQL** | The values the call ran with, such as `@CustId=8812, @From='2026-01-01'`. An output parameter shows what it returned, a table-valued one how many rows it had. For SQL sent as text, the query on one line, then its values. A statement SqlVitals can't parse shows as captured. |
| **Result** | **OK**, **Error** or **Abort**. *Error* is an error that nothing caught, in the call or in what it called; hover it, or open the drawer, for the message. A client timeout is *Abort*, or *Error* on SQL Server 2025. |
| **CPU, Reads, Physical, Writes** | **Blank when the server doesn't report them**, as for a procedure called by another one; tick [Statements inside procedures](#what-to-capture) to have them. Blank isn't 0. |

- **`EXEC` sent as text** (a query window), or inside `sp_executesql` (EF Core, Dapper), shows as the procedure's call, with its real values.
- **A batch that does more than call one procedure** has a row of its own, *(T-SQL)*, and the procedures it ran show it as their caller.
- **`@Id=@CustId (variable)`** is a variable's name, not a value: for a procedure called by another one the trace has only what was written. The application's own call, above it, has the real values.

> **Parameter values can be personal data.** They stay in memory while the page has them, and never go to the history, the cache or Export / AI. **Copy** and **Export to CSV** do write them.

Narrow the list with the filters above it:

| Filter | Shows |
|---|---|
| **Filter rows…** | Calls that have every word you type, in any column or in the statement (from 0.105.0; before, **Search** looked at the name and the statement only). Use "double quotes" for a phrase. |
| **Database / Login / Application / Host / Event / Result** | Only the values ticked (from 0.83.0). Each box opens a list with a check box per value captured, and **(All)** at the top. Tick as many as you like: a call shows when its value is any of those ticked, and when it matches every box. Nothing ticked, or **(All)**, means no filter. |
| **SPID** | One session |
| **Dur ≥ / CPU ≥ / Reads ≥** | Only calls at least this heavy |
| **Hide sp_reset_connection** | Hides connection-pool resets, which are noise for most investigations |
| **Top-level only** | Off by default (from 0.84.0). Shows only the calls the application made (**Level** 1). Totals over the rows then aren't counted twice. A call whose caller isn't known yet stays (see [below](#called-by-and-level)). |
| **Hide SqlVitals calls** | On by default (from 0.83.0). Hides the calls SqlVitals itself makes while the trace runs: reading the trace's ring buffer, refreshing its pages, and the [collector service](Collector-Service.md) if it watches this server. They show as application **SqlVitals** or **SqlVitals Collector**. Untick it to see them again: the trace keeps running. |

A closed box shows what's ticked: **(All)**, the value itself when one is ticked, or **3 selected**; hover it for the full list. Values you've ticked stay in the list after their calls have left the buffer (it keeps the newest 10,000), and the list stays open, with its ticks, while new calls arrive. **Esc** closes it.

> **Known limit:** **Hide SqlVitals calls** knows SqlVitals's calls by their application name. If you gave a connection its own `Application Name` in its [additional connection parameters](Connections.md), SqlVitals keeps that name, so its calls aren't recognised and still show. To hide them too, take `Application Name` out of that connection's additional parameters, so its calls are named **SqlVitals** again.

**Clear filters** puts every filter back to how the page opens: nothing ticked, **Hide sp_reset_connection** and **Hide SqlVitals calls** on, **Top-level only** off. Click a row to open it in the [details drawer](Working-with-Grids.md#details-beside-the-grid) (from 0.65.0, instead of the statement pane under the list): each parameter with its full value, its figures, its **Statement** with **Copy** (it can be run in SSMS as it is), and, for a procedure in the connection's database, its cached execution plan as a [graphical plan](Execution-Plans.md), drawn there by **Show the plan** or in a window by **Open in window** (what **View Plan** did). The drawer shows **Called by** and **Level** too, and fills them in if the caller is read while the call is open. **Copy All** and **Export to CSV** on the grid include both columns.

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
- **The procedure was run without the word `EXEC`** (`dbo.A 1` as the first line of a batch). With only stored procedures ticked, only batches that contain `EXEC` are captured, so its caller isn't known, and it has no CPU, reads or result.
- **The application prepared the call and runs it by its handle** (`sp_execute`, as some ODBC and JDBC drivers do). What a handle runs isn't known on the server, so only **T-SQL** captures these. Tick it for their values, CPU and result.
- **The caller's event was lost**: pushed out of the buffer under load (the verdict [says so](#when-events-are-missed)), or the caller is in another database and only **This one** is captured.
- **The event has no activity id.** Then Level is empty too; a client's event is still the client's.

**Min duration** doesn't break it: a procedure never runs longer than the one that called it, so if a call was captured, its caller was too. A function or trigger in between isn't captured, so a procedure it called shows the procedure above it as its caller.

> **Known limit:** the server's event timestamps are in whole milliseconds. A call that took under a millisecond, made straight before another one, can be read as called by that next one (its level one too deep). It's still counted as nested, so **Top-level only** totals stay right. For the calls a batch or an `sp_executesql` makes itself, its text mostly settles it: where every `EXEC` in it runs (none is in an `IF`, a loop or a `TRY`), all of them were captured and only one reading fits, they're shown as called by the batch. With **Statements inside procedures** ticked it happens less, as the `EXEC` that made a nested call is captured too; where many calls fall in one millisecond, some can still be misread.

## Permissions

**Changed in 0.103.0.** Opening the page needs none of these. SqlVitals checks them when the page opens and again at **Start**. If one is missing, the verdict names it, **Show the GRANT script** has the lines for your login and server version, and **Check again** reads them again once a DBA has run it.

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

Tracing a busy server isn't free, so Profiler:

- **never starts on its own**; you press Start;
- captures **only stored-procedure calls in the connected database** unless you tick more, and only the events of what is ticked;
- caps its buffer (4 MB, 1,000 events) and applies **Min duration** on the server, so fast calls cost almost nothing;
- reads the buffer **once per poll** (twice before 0.105.0);
- **warns you** in the verdict if [events are missed](#when-events-are-missed), instead of making the server look quiet.

---

### Under the hood

**Event session lifecycle.** The session is named after the copy that made it (`TraceSessionName`): `SqlVitals_SpTrace` (`TraceSettings:SessionName`), then a hash of the PC, the process id, when the process started and a number, such as `SqlVitals_SpTrace_1a2b3c4d_18484_6949a1c0_1`. So two running copies never share one. It uses a `ring_buffer` target, and is **created on Start and dropped on Stop**, on leaving the page and on exit (hiding the window to the notification area doesn't count). On exit `MainWindow.OnClosing` calls `ShellViewModel.StopTraceForExitAsync`, which cancels a poll or start in flight and drops the session off the window's thread; if that takes over 250 ms the window stays open until it ends, for up to 20 s. When Windows is ending the session, `Shutdown` allows it 2 s instead.

**Leftover sessions.** After connecting to a server, the shell calls `DropLeftoverTracesAsync` in the background. It drops the sessions whose name says they were made on this PC by a process that no longer runs (or by this one, for a trace that is over). When it can't tell whether the process runs, it leaves the session. Starting a trace also drops one named plain `SqlVitals_SpTrace`, which versions before 0.96.1 made.

**The events**, each asked for only when what it gives is ticked. **P** is stored procedures, **T** is T-SQL, **S** is statements:

| Event | For | Gives |
|---|---|---|
| `rpc_completed` | P, T | A call through `CommandType.StoredProcedure`, or `sp_executesql`: its values, figures and result |
| `sql_batch_completed` | P, T | SQL sent as text. For P alone, only batches whose text contains `EXEC`; one that turns out to call no procedure is left out |
| `module_end` | P | Each procedure that ran, nested ones included: its duration and rows, no CPU, reads or writes |
| `sp_statement_completed` | S | Each statement in a procedure: its text, duration, CPU, reads and rows |
| `error_reported` | Always | Errors over severity 10. `rpc_completed` says *OK* after `RAISERROR` and after a statement that failed, so its own result isn't enough. One a `TRY … CATCH` took doesn't count |

Each is narrowed on the server (`TraceSessionSql`): `module_end` and `sp_statement_completed` to stored procedures by `object_type`, the batches by their text, `rpc_completed` by `object_name` to procedures or to `sp_executesql` and its like. SQL Server 2017 to 2025 accept all of them. Where a server refuses one, `CreateAndStartSessionAsync` retries without it and `TraceCalls` leaves out the rows not asked for; without the batches' filter, though, no batches are captured, as every query would push the calls out of the buffer.

**Scope.** Azure SQL Database uses a database-scoped session (`ON DATABASE`, `sys.dm_xe_database_sessions` / `_session_targets`). On-premises uses the server-scoped equivalents. The branch follows `IsAzureSqlDatabaseAsync()`.

**Permission check.** `SpTrace/Permissions.sql` asks `HAS_PERMS_BY_NAME` for each name; `NULL` means the server doesn't have it. `TracePermissions.Evaluate`, a pure function, says what is missing and writes the script. `StartTraceAsync` checks again and throws `TracePermissionException` before it makes anything.

**Parsing.** Ring-buffer XML is shredded in C# (`SpTraceXmlParser`), not with T-SQL `.nodes()`, so the monitored server doesn't spend CPU on it. It is pure, and unit-tested.

**Events missed** are the target's `totalEventsProcessed` less the distinct events read since Start. Its `droppedCount` stays 0 when the ring buffer overwrites its oldest events, on SQL Server 2017 to 2025.

**The list** (`GridRows.Update`) adds and removes only the rows that changed at each poll, so 10,000 rows cost the window what the poll brought in.

**Values** are read by `CallTextReader`, with ScriptDom: Extended Events has no field for parameters, but writes the call as T-SQL. A variable is replaced by a value only when the text says what it holds.

**One row per call, Called by and Level** come from `TraceCalls.Resolve`, a pure function. It groups a request's events by the GUID of `attach_activity_id` (`GUID-sequence`), orders them by sequence (the order they ended), and walks them once: each call adopts the latest calls without a caller that began after it began (1 ms slack for the timestamps' precision) and ended after it began (the same slack for a client's event, and for a statement in the procedure it names). Where every `EXEC` in a batch's text runs, that text then tells its own calls apart from those the slack put inside one another. A client's event and the `module_end` of the procedure it called become one row. So do a nested procedure's `module_end` and the `sp_statement_completed` of the `EXEC` that ran it, which is the next event and has the same text. Durations are kept in microseconds (`SpTraceEvent.DurationUs`) for the spans. `SpTraceCallList` works out again only the requests with new events, and updates their rows in place.

**Removing a leftover session by hand** (only for one made on a PC that no longer runs SqlVitals). A trace that is running is listed too:

```sql
-- On-premises: lists the DROP for each one; run those you want
SELECT 'DROP EVENT SESSION ' + QUOTENAME(name) + ' ON SERVER;'
FROM sys.server_event_sessions WHERE name LIKE 'SqlVitals[_]SpTrace%';

-- Azure SQL Database
SELECT 'DROP EVENT SESSION ' + QUOTENAME(name) + ' ON DATABASE;'
FROM sys.database_event_sessions WHERE name LIKE 'SqlVitals[_]SpTrace%';
```
