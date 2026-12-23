# Security and Privacy

What SqlVitals stores, where, how it's protected, and what leaves your PC.

## At a glance

- **No telemetry, no cloud service of its own.** SqlVitals connects to the SQL Servers you configure and, only when you set them up, to your [chat channels](Chat-Notifications.md)' Slack or Teams webhooks, mail server and heartbeat ping URLs, and to Microsoft's sign-in for an Entra MFA connection. The [collector service](#collector-service) does the same from its own PC.
- **Credentials are encrypted** with Windows DPAPI, per Windows user. That keeps them from other Windows users and off copies of the file; it doesn't keep them from other programs running as you. See [What DPAPI protects](#what-dpapi-protects-and-what-it-doesnt).
- **Passwords are optional on disk.** Untick *Remember password* and they stay in memory for the session only.
- **Secrets are scrubbed from everything that leaves the app**: passwords, access and bearer tokens, and webhook URLs are masked in the log files, the activity log, error messages and Export for AI reports. See [Secrets in messages, logs and reports](#secrets-in-messages-logs-and-reports).
- **History is local and unencrypted.** From 0.77.0 it keeps query text **without literals** by default, or none at all if you choose. See [Query text in the history](#query-text-in-the-history).
- **Cached results are encrypted** (from 0.90.0) with DPAPI for your Windows user, in their own file, with no server name, login or password in it, and query text cached only as *Store query text in history* allows. See [Cached results](#cached-results).
- **The activity log never holds a secret.** It records who changed what, but for a password or connection string only that it changed.

## What is stored, and where

| Data | Location | Protection | Contains |
|---|---|---|---|
| Saved connections and settings | `%AppData%\SqlVitals\settings.dat` | **DPAPI** (current user) | Server, database, auth type, login, password (only if *Remember password*), thresholds, preferences |
| Monitoring history | `%LocalAppData%\SqlVitals\history.db` | Windows file permissions (your profile) | Metrics, waits, file I/O, and the busiest queries' **text** (up to 4,000 characters per query hash), kept as *Store query text in history* says: **without literals** by default from 0.77.0 |
| [Cached results](#cached-results) (from 0.90.0) | `%LocalAppData%\SqlVitals\cache.db` | **DPAPI** (current user, SqlVitals' entropy) per result | Server info (edition, version, the login's permissions), Index Health and Stale Stats (from 0.91.0), Query Store's ended intervals, query text and plans (from 0.92.0), Table Statistics' table and index sizes and statistics histograms (from 0.93.0), Config Checks and the Security Audit (from 0.94.0). Keyed by each connection's id: **no server name, login, password or connection string** |
| Activity log | The same `history.db`, table `activity_log` | Windows file permissions | When monitoring started and stopped, app starts and exits, settings and connection changes with their old and new values, **your Windows user name and PC name**; 365-day retention |
| Diagnostic logs | `%AppData%\SqlVitals\logs\SqlVitals-yyyyMMdd.log` | Windows file permissions | Errors and warnings; **passwords, tokens, webhook URLs and connection strings removed**; 14-day retention |
| Exported reports / CSVs / scripts | Wherever you save them | Your responsibility | Whatever you exported |
| Setup log | `%TEMP%\SqlVitals-Setup-*.log` | — | Install steps and paths only |
| [Collector service](Collector-Service.md) settings (optional, from 0.73.0) | `%ProgramData%\SqlVitals\Collector\collector.json` | Folder locked to SYSTEM, Administrators, the service's account and the installing user; secrets **DPAPI** (*LocalMachine*) | Servers, logins, SQL passwords (protected), chat channels with their webhook and ping URLs and email passwords (protected), sampling settings |
| Collector service history and logs | `%ProgramData%\SqlVitals\Collector\history.db`, `logs\Collector-yyyyMMdd.log` | The same locked folder | As the app's history and logs; the activity log has the service's account and PC name |

## Credentials

- `settings.dat` is encrypted with the Windows **Data Protection API** in *CurrentUser* scope. Only your Windows account on this PC can decrypt it. Copying the file to another PC or user doesn't reveal it.
- **It isn't lost to a bad read.** If another program (a sync or antivirus tool) has `settings.dat` open, SqlVitals tries again, and until it can read the file it won't save over it: a change you make says so, and you can try again. If the file can't be read at all (damaged, or copied from another Windows user or PC, so it can't be decrypted), a copy is kept as `settings.unreadable-<date>-<time>.dat` beside it before anything replaces it; settings that aren't encrypted are still read. Saves go to a temporary file first and then replace `settings.dat`, so a crash mid-save can't leave half a file. Added in 0.44.1 (#109).
- Credentials never appear in the connection list, the sidebar, the server menu or error messages.
- The *Additional parameters* field rejects `Password` and `User ID`, so a secret can't be stored outside the encrypted fields.
- **Entra MFA** uses the interactive Microsoft sign-in, through Windows' account manager (WAM) from 0.67.0. SqlVitals never sees your Microsoft password.
- **Windows Authentication** stores no secret.

### What DPAPI protects, and what it doesn't

`settings.dat` holds the connections (with any remembered password) and the chat channels (with their webhook URLs and email passwords) encrypted by DPAPI in **CurrentUser** scope, with no extra secret of SqlVitals' own. The key is your Windows account's, unlocked by your Windows sign-in.

| Who | Can they read the passwords and webhook URLs in `settings.dat`? |
|---|---|
| Another Windows user on the same PC | **No.** Their DPAPI key isn't yours. |
| Anyone with a copy of the file: a backup, a synced folder, a support zip, another PC | **No.** It only decrypts as your account, signed in. |
| **Any program running as you**, while you're signed in | **Yes.** DPAPI decrypts for any process of your account, without asking. A script, a tool or malware running as you can read them, just as SqlVitals does. |
| An administrator of the PC | Not directly. But an administrator can run programs as you while you're signed in, and **domain administrators** can recover DPAPI keys with the domain's backup key. |

So DPAPI protects against other users and lost copies, not against software you run. That's the usual limit for a desktop tool, and why SqlVitals recommends **Windows authentication** (no password stored) or a low-privilege login with only `VIEW SERVER STATE`, and *Remember password* off on shared or unmanaged PCs. What isn't in `settings.dat` (the history, the activity log, the log files) isn't encrypted at all: only Windows file permissions on your profile protect it, and any program running as you, or an administrator, can read it.

The [collector service](#collector-service) uses DPAPI's **LocalMachine** scope instead, with the limits described there.

## Collector service

The optional [collector service](Collector-Service.md) (0.73.0, #172) runs as its own Windows account, so it can't read your `settings.dat`, and keeps its own `collector.json`. **The decision:** its secrets (SQL passwords, webhook and ping URLs, email passwords) are encrypted with **DPAPI in LocalMachine scope**, with an entropy of SqlVitals' own, because the service, the admins and the app (which hands servers over to it) are different Windows users who all read the file. LocalMachine means any process on that PC could decrypt them, so the **folder's permissions** are what keep other users out: install, and the first command that writes the file, set full control for SYSTEM and Administrators, Modify for the service's account and the installing user, and nothing inherited from `%ProgramData%`. The encryption makes a copy of the file taken off the PC useless.

- **Windows authentication is recommended**: the service's account (or the PC's domain account) gets a login, and no secret is stored at all. SQL logins are for servers outside the domain. Entra MFA can't be used, since nobody is there to sign in.
- **Secrets are never command-line arguments.** The command line takes them at a hidden prompt or from standard input, and never prints them; a secret typed into `collector.json` in clear text is refused rather than used.
- The service's logs are scrubbed as the app's are.
- **The share copy** (from 0.74.0, off by default) is the whole history, query text included, written to the folder you choose for other PCs to read. It holds no secret: the settings stay in the locked folder. But anyone who can read the share can read the history, so share it only with the people who could see these servers in SqlVitals.
- **Handing a server over** gives the service the connection's SQL login and password (only when it's saved), encrypted for the PC as above, and the webhook URLs and email passwords of its chat channels.
- **Email** (0.101.0, #297): the mail server's certificate is always checked, and a password is never sent without encryption. See [Email](Chat-Notifications.md#email).

## Connections to your servers

- Encryption defaults to **Mandatory**. **Strict** (TDS 8.0) is available for SQL Server 2022 and Azure SQL.
- **Trust server certificate** is off by default. Turn it on only for servers with self-signed certificates on networks you trust.
- Use a **dedicated low-privilege login** with just `VIEW SERVER STATE` (or `VIEW DATABASE STATE`). See [Server Impact and Permissions](Server-Impact-and-Permissions.md#permissions).
- SqlVitals' connections name themselves **SqlVitals** (`Application Name`, the `program_name` in `sys.dm_exec_sessions`), so they can be told apart in traces, audits and logon triggers, or limited with Resource Governor. An `Application Name` in *Additional parameters* takes precedence.
- **Generated scripts** keep names from the server (tables, users, logins) to one line inside `--` comments, so a name holding a line break can't turn part of itself into T-SQL that runs. The security audit never scripts away the access you are connected with. **CSV exports** write text that Excel would run as a formula with a leading `'`.

## Activity log

From 0.46.0 SqlVitals keeps an [activity log](Settings.md#activity-log): when monitoring was started and stopped and by what, when SqlVitals started and exited, every settings and connection change, and when history was cleared.

- **What it records about you:** each row has the **Windows account** (`DOMAIN\user`) SqlVitals ran as and the **PC name**, so a shared or copied history file still says who did it. It also records connection names, server names and setting values.
- **What it never records:** passwords, connection strings (including a connection's *Additional parameters*), access tokens, webhook URLs or any other secret. For those the row only says *changed*. Changes are worked out by comparing the settings file before and after each save against a fixed list of secret names, in one place (`SettingsDiff`), and tests check that no secret reaches the table.
- **Not a security audit trail.** It's a local file your Windows account can edit or delete. It is kept for 365 days, survives **Clear history**, and starts again if the history file is damaged and replaced.

## Query text in the history

Every snapshot saves the numbers of the busiest queries (CPU, reads, executions) by their **query hash**, and the text of each query once. A query's text can hold **literal values**: customer names, email addresses, amounts, and sometimes a password in dynamic SQL (`CREATE LOGIN … WITH PASSWORD = '…'`). From 0.77.0 (#175), **Settings → Monitoring & history → Store query text in history** decides what is kept:

| Choice | What `history.db` keeps |
|---|---|
| **Without literals** (default for a new installation) | The statement with every string, number, money and binary value replaced by `?`, found by the T-SQL lexer (ScriptDom): `WHERE Email = 'ann@example.com' AND Id IN (1, 2)` is kept as `WHERE Email = ? AND Id IN (?, ?)`. Names of tables, columns and variables, and comments, are kept; text in "double quotes" goes too, since with `QUOTED_IDENTIFIER OFF` it is a string. The statement inside `EXEC('…')` and `sp_executesql N'…'` is kept the same way, its own values replaced; any other string is a value. Text cut off at 4,000 characters inside a string loses all of that string. |
| **Full** | The text exactly as SQL Server has it, as every version before 0.77.0 kept it. |
| **Off** | No text at all, only the hash. The numbers are kept; pages that show history show those queries without text. |

- **An installation from before 0.77.0 keeps Full** until you choose: SqlVitals asks once, the first time its window opens after the upgrade. Closing the question keeps Full.
- **Changing the setting doesn't touch what's already saved.** Text read from then on is kept the new way. To remove what's there, press **Clear stored query text…** in the same place: it deletes the text of every query, for every connection, and overwrites the freed space in the file so the text can't be read back out of it. The numbers stay, text is read again as the setting says, and the activity log records the clear. When the [collector service](Collector-Service.md) is installed on this PC, it is asked to clear its own history's text too, within a few seconds (or with `SqlVitals.Collector clear-query-text`).
- **The collector service** keeps its own setting: the app passes its choice on when it hands a server over and whenever you change it, and `SqlVitals.Collector set --query-text full|without-literals|off` sets it by hand. A service set up before 0.77.0 keeps Full until then.
- **Not covered:** the pages read query text live from the server and show it in full, and **Export for AI** writes it as the server has it (with secrets masked, below). Read an export before pasting it into an external service. **Clear history** deletes the history but keeps the activity log (with your Windows user and PC names); delete the file itself, with SqlVitals closed, to remove that too.

## Values captured by SP Trace

From 0.102.0 [SP Trace](SP-Trace.md#live-calls-tab) shows the parameter values and the SQL text other users send, which can hold personal data. They are kept in memory only while the page has them: never in the history, the cache, the log or an Export / AI report. **Copy**, **Copy All** and **Export to CSV** write them where you choose, so treat those like the data itself.

## Cached results

From 0.90.0 ([#257](https://github.com/aselasampath/sqlvitals/issues/257)) SqlVitals can keep slow, rarely changing results in `%LocalAppData%\SqlVitals\cache.db`, apart from the history. What it holds, and how to turn it off, is on [Cache](Cache.md); here is how it's protected.

- **What is cached:** from 0.90.0 server info (edition, version, whether it's Azure SQL Database, the login's permissions); from 0.91.0 Index Health and Stale Stats (object names and figures); from 0.92.0 Query Store's ended intervals (figures only), and its query text and plans (see below); from 0.93.0 Table Statistics' table and index sizes (names and figures) and statistics histograms, whose keys are real values (see below); from 0.94.0 Config Checks (settings and database names) and the Security Audit (the names of logins, sysadmin members, databases and orphaned users, and the fix scripts, exactly as the page shows them, which for an orphaned user includes its SID; no password or password hash).
- **How it's encrypted:** each result is JSON, compressed, then encrypted with DPAPI in **CurrentUser** scope with SqlVitals' own entropy (`SqlVitals.Cache.v1`). Another Windows user, or anyone with a copy of the file, can't read it; one that can't be decrypted is treated as missing and deleted.
- **What isn't encrypted:** each entry's key columns: the connection's id (a GUID, not its name), the kind (`server-info`), a scope within it (a SHA-256 hash of a database's name, object and statistics ids, a query or plan id), when it was read and last used, and a SHA-256 **hash** of the value checked before it's used (for server info, the version string and start time).
- **What another process running as you can read:** everything, as with `settings.dat`: DPAPI decrypts for any program of your account without asking (see [What DPAPI protects](#what-dpapi-protects-and-what-it-doesnt)). Choose *Only while SqlVitals is open* to leave nothing behind when SqlVitals closes, turn **Cache query text, plans and statistics values** off to keep real data out of it, or turn the cache off.
- **Query text follows the history's setting:** Query Store's query text and plans, which hold the literals and parameter values a query ran with (a plan's `ParameterCompiledValue`), are cached only with *Full*; with *Without literals* or *Off*, or with **Cache query text, plans and statistics values** off, no query text or plan XML is written to `cache.db`. Making that setting, or the cache's own, stricter deletes the cached entries it no longer allows straight away.
- **Histogram values only with your say-so:** a statistics histogram's `RANGE_HI_KEY` values are real values from your tables (emails, names). From 0.93.0 they are cached, encrypted like everything else, only while **Cache query text, plans and statistics values** is on; turned off, the histograms already cached are deleted and none are written again (a test scans `cache.db` for a key to make sure).
- **No credentials:** the file never holds a server name, login, password or connection string; a test scans it for them.

## Histogram keys on Table Statistics

A histogram's `RANGE_HI_KEY` values are real values from the table, and could be names or email addresses. From 0.86.0 [Table Statistics](Index-and-Statistics-Maintenance.md#histogram-keys-are-real-values) shows them in its chart, the chart's tooltip and the histogram grid only. They aren't written to the history database, the activity log or notifications, and Export for AI doesn't include them. **Copy**, **Copy All** and **Export to CSV** on that grid do include them, because you're plainly exporting that grid.

## Secrets in messages, logs and reports

A driver, a parser or a web service can echo a secret back in an error message. From 0.77.0 (#175) one shared redaction is applied wherever text leaves SqlVitals: the **log files**, the **activity log** (old value, new value and detail), **error messages** (every message box, the top bar's errors and the Settings status lines) and **Export for AI** reports. It masks:

- `Password=`, `Pwd=` and `Access Token=` values in connection strings, and `PASSWORD = '…'` in SQL: `Password=*****`.
- **Bearer tokens** (`Authorization: Bearer …`), OAuth token fields (`access_token`, `refresh_token`, `id_token`) and JSON web tokens anywhere in the text.
- **Webhook URLs** of Slack, Teams, Power Automate and Logic Apps: `[webhook URL removed]`.

The log files also replace whole connection strings with `[connection string removed]`. The collector service uses the same code. **Logs** are then safe to attach to bug reports as far as credentials go, but may include server and database names.

## Installer

- Setup contains every file it installs and downloads nothing.
- Every file is verified against a SHA-256 manifest before being installed. Manifest paths are validated so nothing is written outside the install folder.
- Installs per-user without admin rights by default. Release builds can be code-signed.
- Uninstall leaves your data unless you tick the box to remove it.
- Releases after 0.94.1 have `SHA256SUMS.txt` and a signed build provenance attestation for Setup and both zips (#274), so you can check that a download is intact and that this repository's release workflow built it, even for a copy someone passed on. See [Installation → Check the download](Installation.md#check-the-download). They don't replace code signing ([#49](https://github.com/aselasampath/sqlvitals/issues/49)): Windows doesn't check them for you.
- Releases are built by GitHub Actions from a version tag, never by hand. Only repository admins (today, only the maintainer) can create, move or delete a release tag, and the release build also stops when the tagged commit isn't on `main`, which catches a tag put on the wrong commit by mistake. See [Building and Contributing → Release a new version](Building-and-Contributing.md#release-a-new-version).

## Dependencies

- Dependabot alerts and security updates are on for the repository: when a package SqlVitals uses, or a GitHub Action its builds use, has a known vulnerability, the maintainer is told and Dependabot opens a pull request with the fix.
- Every NuGet package SqlVitals references, including the ones those packages bring in, is pinned with its content hash in lock files, and comes only from nuget.org. CI and the release build refuse a package that doesn't match, so a release is built from exactly the packages that were reviewed. The .NET runtime bundled with the app comes with the .NET SDK the release is built with, the latest 10.0 patch. See [Building and Contributing → Lock files](Building-and-Contributing.md#lock-files).
- The GitHub Actions the builds use are pinned to exact commits, and only actions published by GitHub may run, so an action's code changes only through a reviewed change here, not when its publisher moves a tag. See [Building and Contributing → Pinned actions](Building-and-Contributing.md#pinned-actions).
- Routine updates come once a week, and only for versions released at least 7 days earlier. See [Building and Contributing → Dependency updates](Building-and-Contributing.md#dependency-updates).
- A contributor's pull request needs the maintainer's review, as code owner, before it merges, and its CI doesn't run on a first-time contributor's PR until the maintainer has read it. The maintainer's own pull requests are reviewed with a `/code-review` pass instead. Changes to the build, CI and Setup files are asked to be read line by line. See [Building and Contributing → Reviewing outside pull requests](Building-and-Contributing.md#reviewing-outside-pull-requests).

## Reporting a vulnerability

Please open an issue at [github.com/aselasampath/sqlvitals/issues](https://github.com/aselasampath/sqlvitals/issues). For anything sensitive, ask for a private contact in the issue rather than posting details publicly.
