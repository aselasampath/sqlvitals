# Index and Statistics Maintenance

Two screens find index and statistics problems **and write the T-SQL to fix them**, and a third shows where the space goes and what each statistics object holds:

| Screen | Finds | Generates |
|---|---|---|
| [🔍 Index Health](#index-health) | Missing, unused, duplicate and fragmented indexes | `CREATE INDEX`, `DROP INDEX`, `ALTER INDEX … REORGANIZE / REBUILD` |
| [📉 Stale Stats](#stale-statistics) | Out-of-date statistics | `UPDATE STATISTICS` |
| [📏 Table Statistics](#table-statistics) | Which tables are largest, how much of each goes to its indexes, and which statistics may mislead the optimizer | `UPDATE STATISTICS` for one object |

> 🛡️ **SqlVitals never runs these scripts.** Each one opens in a preview window where you read it, then **Copy Script** or **Save as .sql**. You decide when and where to run it, ideally in a maintenance window, after testing.

## How the script buttons work (all of them)

- **Select rows** (Ctrl+click, Shift+click) to script just those. **Select nothing** to script every row shown.
- Rows are scripted **in the grid's current sort order**.
- If a [filter](Working-with-Grids.md) is on, only the rows it shows are scripted. The button then reads **(N shown)** instead of **(all)**.
- Every statement is **guarded** (`IF EXISTS` / `IF NOT EXISTS`), so a saved script stays safe to run later, even if things have changed.
- A header at the top explains what to check before running.

---

## Index Health

> **Where:** sidebar → 🔍 Index Health · **Use it when:** planning index tuning or routine maintenance

**The verdict** (from 0.66.0) names the most valuable missing index, the one with the highest **Impact Score** (*3 missing indexes suggested, 1 critical; the most valuable on SalesDb.dbo.Orders*), in amber when one is critical: how many seeks and scans it would serve, on which columns, how it compares with the table's existing indexes, how many unused indexes only cost writes, and (from 0.99.0) how many duplicate another and the space they take. **Show it** opens the Missing Indexes tab with it selected and its `CREATE` statement in the [details drawer](Working-with-Grids.md#details-beside-the-grid), with **Copy**; **Unused indexes** and **Duplicate indexes** open those tabs. See [The page template](Getting-Started.md#verdict-first-then-the-detail).

![Index Health: the verdict names the most valuable missing index, above the five tabs](images/page-template/index-health.png)

Five tabs, which fill the page and are kept when you come back to it (from 0.66.0).

**From the cache** (from 0.91.0): with the [cache](Cache.md) on, opening Index Health again shows the last results straight away instead of asking the server, and the chip beside the title says how old they are. The fragmentation scan, the heaviest query here, is kept for 12 hours (Normal) unless the database is restored or an index in it is created or rebuilt; the other tabs for 30 minutes, and not past a restart either. See [Cache → What is cached](Cache.md#what-is-cached). **Refresh**, F5 or the chip reads everything live.

### Missing Indexes

Indexes SQL Server's optimizer wished it had, sorted by **Impact Score** (from 0.95.0; before that, by severity first).

| Column | Meaning |
|---|---|
| **Impact Score** | How much this index could help, combining cost, estimated improvement and how often it would be used |
| **Seeks / Scans** | How many times queries could have used it |
| **Equality Cols / Include Cols** | The suggested key and `INCLUDE` columns |
| **Severity** | **CRITICAL**: impact score of 100,000 or more **and** wanted 100 times or more · **WARNING**: 10,000 or more and wanted 10 times or more · **INFO**: the rest |
| **Existing Indexes** | How it compares with the indexes the table already has: see [below](#compared-with-existing-indexes) |
| **CREATE Statement** | A ready-made statement for this row |

**Generate CREATE Script** builds one script with a generated name (`IX_<Table>_<key columns>`) and an `IF NOT EXISTS` guard per index.

The severity takes use into account (from 0.95.0): one expensive query that wanted an index once never makes it CRITICAL, and a million cheap ones can. Uses are counted since SQL Server last started, so all the figures are low just after a restart.

#### Compared with existing indexes

SQL Server doesn't compare its suggestions with the indexes there are. From 0.95.0 SqlVitals does:

| **Existing Indexes** says | Meaning | In the script |
|---|---|---|
| **Covered by** *index* | That index already has the key and the columns it needs. Look at why the queries don't use it, such as an [implicit conversion](Query-Performance.md#implicit-conversions) or old statistics | Commented out, with the reason |
| **Extend** *index*: *key …; include …* | That index has a matching leading key and lacks only the columns named | A comment names the index to consider widening. The `CREATE` stays live: choose one or the other |
| **New** | Nothing similar exists | As before |
| **Not compared** | The existing indexes couldn't be read: a lock, or the login can't see them | A comment says to check by hand |

**· overlaps N other suggestions** says how many others on the same table could each share one index with this one, often differing only in their `INCLUDE` columns. That goes pair by pair: `(A)` overlaps both `(A, B)` and `(A, C)`, but no one index serves all three.

- **Equality** columns match in any order. **Inequality** columns must come right after them.
- A nonclustered index also holds the clustered index's key columns, and a clustered index holds every column.
- **Filtered, disabled, hypothetical, columnstore** and **hash** indexes never count.
- A unique index is offered for more `INCLUDE` columns but not more key columns, which would change what it enforces. A primary key or `UNIQUE` constraint isn't offered at all.
- The script never alters or drops an existing index.

> ⚠️ **Don't create them all.** Several may be served by one wider index, and each new index slows down inserts and updates.

### Unused Indexes

Nonclustered indexes with **zero reads since the last restart**, which still cost writes (**User Updates**).

**Clustered indexes aren't listed** (from 0.95.0), clustered columnstore ones included, nor are primary keys and `UNIQUE` constraints. A clustered index isn't an extra copy that only costs writes: it is the table. Dropping it would rewrite the table as a heap and rebuild every other index on it.

**Generate DROP Script** builds a `DROP INDEX` script. **Unique indexes are commented out**, because they may enforce a business rule even if nothing reads them. If the script is ever given a clustered index, it comments that out too.

> ⚠️ "Since the last restart" matters. If the server restarted yesterday, a month-end report's index will look unused. Check how long the server has been up before dropping anything.

### Duplicate Indexes

From 0.99.0 ([#292](https://github.com/aselasampath/sqlvitals/issues/292)): indexes that another index on the same table makes redundant. Every write updates both, and only one is needed. **Unused Indexes** misses them, because SQL Server may read either one, so both can look used.

Each row is one index that could go, with **the one to keep**, why, and both indexes' columns, size, reads and writes. Three equal indexes are two rows with the same index to keep.

| Finding | Meaning | In the script |
|---|---|---|
| **Duplicate** | The same key columns in the same order and direction, the same included columns, and the same filter, compression and storage (filegroup or partitioning) | Dropped, but only while the index to keep still exists. Commented out if both are unique |
| **Overlapping** | Its key columns are the leading key columns of the other index, which also holds its included columns: `(Customer)` beside `(Customer, OrderDate)`. Also the same columns with another compression or storage | Commented out, for review. The other index is usually wider, so a query that reads much of this one may read more pages without it |

**Which one is kept:** the primary key, then a `UNIQUE` constraint, then a unique index, then the one read most since SQL Server started, then the narrower. The clustered index is always kept. When only the narrower of two overlapping indexes is read, the row says so: the wider one may be on **Unused Indexes** too, and you should drop one of them, not both.

- **Primary keys, `UNIQUE` constraints, unique indexes and the clustered index are never offered for removal.** Two unique indexes on the same columns are listed, but the script leaves both alone.
- **A different order, direction or filter** makes it a different index: `(A, B)` and `(B, A)` are never listed together, nor is a filtered index beside an unfiltered one.
- **The clustered key counts.** Every nonclustered index also holds the clustered index's key, so with a clustered key of `Id`, `(Customer)` does all that `(Customer, Id)` does.
- **Left out:** disabled, hypothetical, columnstore, XML, spatial, full-text and hash indexes, indexed views and memory-optimized tables.
- An overlapping index that is itself offered for review is never named as the one to keep for another overlap. So a row can appear only after you've dealt with another.

**Generate DROP Script** covers the rows selected, or those shown. Double-click a row, or **Open in Table Statistics**, for the table's sizes.

> ⚠️ **Search your code for the index's name first.** A query or plan guide that names it in a hint (`WITH (INDEX(...))`) fails once it is dropped, even though the index kept is the same.

### Index Usage

Seeks, scans, lookups and updates per index, with a **Health** assessment and when it was last sought and scanned. Use it to spot indexes that are written far more than read.

### Fragmentation

How fragmented each index is, filtered by:

- **Min Page Count** (default 1000). Small indexes don't benefit from maintenance.
- **Min Frag %** (default 10).

Change them and press **↻ Refresh** (or **Enter**). Only this tab reloads, and it keeps its sort. This **↻ Refresh** always scans the database, bypassing the [cache](Cache.md).

The line beside it says what was found and when: *12 indexes with ≥ 10% fragmentation and ≥ 1,000 pages · updated 09:41:12* for a scan just made, or *· scanned 3 h ago* for one from the cache, whose age moves on while the page is open. Each pair of criteria is kept on its own, so going back to the defaults may show an earlier scan.

**Records** is the row count SQL Server keeps for the index, one row per partition. Page density isn't shown: measuring it means reading far more of each index. Up to 0.105.0 both columns were always 0 ([#316](https://github.com/aselasampath/sqlvitals/issues/316)).

**Maintenance Script** settings:

| Setting | Default | Meaning |
|---|---|---|
| **Reorganize from** | 5 % | From here up to the rebuild threshold → `REORGANIZE` (light, always online) |
| **Rebuild from** | 30 % | At or above this → `REBUILD` (thorough, heavier) |
| **ONLINE = ON** | On where supported | Rebuild without locking the table. Only enabled on editions that support it. |

**Generate Maintenance Script** writes one `ALTER INDEX` per index. Indexes below the page count, and heaps (tables without a clustered index), are skipped, with the reason written into the script.

---

## Stale Statistics

> **Where:** sidebar → 📉 Stale Stats · **Use it when:** queries got slower after lots of data changed, or plans look badly estimated

**Statistics** tell SQL Server's optimizer how data is distributed. When lots of rows change, they go out of date and the optimizer makes poor choices. This screen lists statistics with pending modifications, most-modified first. To see what one holds, double-click its row or press **Open in Table Statistics** (from 0.87.0): [Table Statistics](#opened-from-another-page) opens on that database, table and statistics object.

**The verdict** (from 0.66.0) counts the statistics past [their automatic update threshold](#the-automatic-update-threshold) and names the one furthest past it, changes divided by threshold (*2 statistics are past their automatic update threshold; the furthest, SalesDb.dbo.OrderLines (…)*), in amber, with how many rows changed and when it was last updated. With none past it, it names the nearest one. It also says whether SQL Server will update it by itself: only when `AUTO_UPDATE_STATISTICS` is on for the database and `NORECOMPUTE` isn't set on the statistic. **Show it** selects it, so **Generate UPDATE STATISTICS Script** scripts just that one. From 0.79.1 a refresh keeps the statistic selected and the grid's sort. What statistics are for folds to one line. From 0.91.0, with the [cache](Cache.md) on, opening it again within 30 minutes (Normal) shows the last read, after checking that the server hasn't restarted and no statistics have been updated since; the chip says so, and **Refresh** reads live. See [The page template](Getting-Started.md#verdict-first-then-the-detail).

![Stale Stats: the verdict names the most changed statistic, above the statistics](images/page-template/stale-stats.png)

| Column | Meaning |
|---|---|
| **Last Updated**, **Days Old** | When the statistic was last rebuilt. Blank when it never has been: it was built on an empty table |
| **Rows**, **Modifications** | Table size when it was last rebuilt (blank if never), and rows changed since then |
| **Threshold** | How many changes start an automatic update |
| **Past Threshold** | Whether it has more changes than that |
| **Sample %** | How much of the table was read last time |
| **Auto Created / User Created** | Who created it |

#### The automatic update threshold

From 0.95.0 a statistic is out of date when it is past the number of changes at which SQL Server itself would update it, by the [same rule as Table Statistics](#statistics-health). Before that, the page used a flat 20 % of the table, which missed large tables:

| Rows in the table | Threshold (compatibility level 130 and later) | Share of the table |
|---|---|---|
| Up to 500 | 500 changes | |
| 10,000 | 2,500 | 25 % |
| 1,000,000 | about 31,600 | 3.2 % |
| 100,000,000 | about 316,000 | 0.3 % |

Below level 130 it is `500 + 20 % of rows` at any size. If the compatibility level can't be read, the page uses the rule for 130 and later, and says so.

**Sampling** for the script:

| Choice | Does | When |
|---|---|---|
| **Default** | SQL Server picks the sample size (or reuses a persisted sample percent). Fast. | Most of the time |
| **FULLSCAN** | Reads every row for the most accurate statistics. Heavy I/O. | Skewed data where sampled statistics gave bad plans. Run it off-peak. |

**Generate UPDATE STATISTICS Script** writes one `UPDATE STATISTICS <schema>.<table> (<statistic>)` per row, each guarded by `IF EXISTS`. The script warns you when:

- a statistic was last built with a **full scan** and you chose Default (a sampled update would make it *less* accurate);
- you chose **FULLSCAN** (it gives the approximate number of rows that will be read);
- a statistic is **incremental** (it suggests `WITH RESAMPLE ON PARTITIONS`).

---

### Under the hood

| | Source | Script generator |
|---|---|---|
| Missing indexes | `sys.dm_db_missing_index_details`, `_groups`, `_group_stats` | `Engine/Scripting/MissingIndexCreateScript.cs` |
| Unused / usage | `sys.dm_db_index_usage_stats` + `sys.indexes` | `Engine/Scripting/UnusedIndexDropScript.cs` |
| Duplicates | `sys.indexes`, `sys.index_columns`, `sys.dm_db_partition_stats`, `sys.dm_db_index_usage_stats` | `Engine/Scripting/DuplicateIndexDropScript.cs` |
| Fragmentation | `sys.dm_db_index_physical_stats` (`LIMITED`), `sys.dm_db_partition_stats` for the row counts | `Engine/Scripting/IndexMaintenanceScript.cs` |
| Stale statistics | `sys.stats` + `sys.dm_db_stats_properties` | `Engine/Scripting/UpdateStatisticsScript.cs` |
| Table Statistics: identity columns (`Engine/TableStatistics/IdentityRange.cs`) | `sys.identity_columns` | None |
| Table Statistics: health and details (ratings in `Engine/TableStatistics/StatisticsFindings.cs`) | `sys.stats`, `sys.dm_db_stats_properties`, `sys.dm_db_stats_histogram`, `DBCC SHOW_STATISTICS` | `Engine/Scripting/UpdateStatisticsScript.cs` |

- **Impact Score** = `(user_seeks + user_scans) × avg_total_user_cost × avg_user_impact / 100`.
- **Severity** and the comparison with existing indexes are worked out in `Engine/Indexes/MissingIndexAdvice.cs`, from `sys.indexes` and `sys.index_columns` of the tables with a suggestion.
- **Duplicate and overlapping indexes** are found in `Engine/Indexes/DuplicateIndexes.cs`. What an index holds, the clustered key included, is in `Engine/Indexes/IndexColumns.cs`, which both comparisons use. A table under a schema change holds the read up for 2 seconds at most. If it fails, its tab says why and the other tabs are still shown.
- **ONLINE = ON** is offered only when `SERVERPROPERTY('EngineEdition')` is 3 (Enterprise/Developer), 5 (Azure SQL Database) or 8 (Managed Instance). Even then it's left off index types that reject it (columnstore, XML, spatial), with a note in the script.
- `dm_db_index_physical_stats` returns one row per partition. The maintenance script **collapses** them into one statement per index.
- Script generators are pure functions (rows + options → text) with unit tests in `SqlVitals.Engine.Tests`. The preview is `Desktop/Windows/SqlScriptWindow`.
- Usage DMVs reset on restart, and on Azure SQL also on failover or scaling. That's why *unused* always means "since the last restart".
- Names from the server (tables, indexes, statistics, users) can hold line breaks. In a script's `--` comments a line break would end the comment and run the rest of the name, so every name in a comment is kept to one line (`Engine/Scripting/ScriptText`). In live statements a name stays inside `[...]` or `N'...'`, where a line break is part of it. Added in 0.44.1 (#109).
- A statistic that has never been updated has no `STATS_DATE` and no row counts in `sys.dm_db_stats_properties`; they read as blank. Before 0.44.1 such a statistic made the whole page fail. `sys.stats.is_incremental` is SQL Server 2014+, so it's only named where `sys.all_columns` says it exists.
- The **usage** tab takes the table's name from `sys.indexes`: before 0.44.1 it came from the usage row, which an index that was never used doesn't have, so exactly the *Unused* rows had no table name.

---

## Table Statistics

> **Where:** sidebar → Maintenance → Table Statistics · **Use it when:** finding where a database's space goes and which indexes may not be worth it, or [why a query got a bad row estimate](How-To-Recipes.md#why-did-this-query-get-a-bad-row-estimate)

From 0.85.0; statistics health and the Statistics tab from 0.86.0. Nothing runs until you open the page, and it never polls: it reads again on **Refresh**, or when you choose another database or table. It uses documented views and functions and `DBCC SHOW_STATISTICS`, reads no table rows and changes nothing. See [Server Impact and Permissions](Server-Impact-and-Permissions.md#table-statistics-reading-statistics) for the permission it needs to read statistics.

**From the cache** (from 0.93.0): with the [cache](Cache.md) on, a database's table list, a table's index sizes and a statistic's histogram open from the cache after one cheap check, and the chip beside the title says so. The table list shows at once even on a database with thousands of tables; past its maximum age (1 hour, Normal) it is read again in the background, the chip saying **Getting live data…**, and replaced under your selection and filters. A histogram is reused only while its statistic's `last_updated` is the same: the Statistics tab then says *Histogram and density: Cached · verified*. A locked table still shows **Locked**. Statistics health is always read live. **Refresh**, F5 or the chip reads everything live. See [Cache → What is cached](Cache.md#what-is-cached).

### Choose a database

On SQL Server the **Database** box at the top right lists the online databases the login can open, starting on the connection's. Choosing one reads that database for this page only: the connection and the other pages stay where they were. On Azure SQL Database, where a connection can't change database, the page shows the connected database and no box.

### The tables

One row per user table, largest first:

| Column | Meaning |
|---|---|
| **Rows** | Rows in the heap or clustered index, added up across partitions |
| **Data size** | Space reserved for the heap or clustered index, LOB and row-overflow included. A clustered index is the table's data, so it counts here |
| **Index size** | Space reserved for its other indexes |
| **Total size** | Data + index size, with a bar against the largest table. It matches `sp_spaceused`'s *reserved* for a table with no XML or spatial index |
| **Identity used** | How much of its numbers the table's identity column has given out, amber from 80 % and red from 95 %: see [Identity columns](#identity-columns). *Unused* when it has given out none; empty for a table without one |
| **Statistics health** | The worst rating among the table's statistics: **Good**, **Fair**, **Poor** or **Locked**, or a dash, with a tooltip saying why, when there's nothing to rate or the login can't read them. Sorting on it puts the worst first |
| **Most changed** | The largest share of rows changed since one of its statistics was last updated |
| **Oldest update** | When the least recently updated of its statistics was last updated |
| **Identity column**, **Last identity value** | The column and its type, and the last number it gave out |

The verdict names the largest table and how much of it its indexes take; **Show it** selects it. When an identity column is running out of numbers, that comes first. Memory-optimized tables show as 0, because their memory isn't in these pages.

**Locked** means a schema change (`ALTER TABLE`, an offline rebuild, `TRUNCATE`) holds the table right now. The other tables still load, without waiting for it, and **Refresh** reads it again once the change is over.

### Statistics health

Sizes show first. Health then fills in, largest table first, 50 tables at a time, and **Rating statistics: N of M tables** shows while it reads. **Refresh**, choosing another database and leaving the page cancel it.

Health rates each statistics object from its header only: changes, sample rate, and whether it was ever built. That keeps it short enough to run over a whole database. A columnstore index never has a histogram, so it isn't rated.

| Rating | When |
|---|---|
| **Poor** | Modifications are past the auto-update threshold |
| **Fair** | A frequent value hidden in a range, or a low sample rate, as on the [Statistics tab](#the-statistics-tab). The grid can't see those, so there it means statistics never built on a table with rows, or a sample under 1 % of a million rows or more |
| **Good** | None of those. Skew, parameter sensitivity, few steps and NULL share leave it Good: the statistics describe the data correctly, and what to do is in the query |

**The auto-update threshold:** 500 changes for a table of up to 500 rows, including statistics built on an empty table. Above that, at compatibility level 130 and later, the lower of `500 + 20 % of rows` and `SQRT(1000 × rows)`; below 130, `500 + 20 % of rows`. A million rows at level 130 gives 31,623.

An object you open can rate differently from the grid. It usually rates lower, because the tab can see its density and histogram. It can also rate higher: a sample under 1 % is Fair in the grid, but does little harm on a nearly unique column, so the tab leaves it Good.

### Identity columns

From 0.98.0 ([#291](https://github.com/aselasampath/sqlvitals/issues/291)). An `int` identity column stops at 2,147,483,647. After that every insert into the table fails with error 8115, and changing the column to `bigint` can take hours on a large table, so it pays to know early.

**Identity used** is the share of the column's numbers already given out, counted from its seed to its type's limit in the direction of its increment. So a column that starts at -2,147,483,648 has twice the range, and one that counts down runs to the smallest number. It works for `tinyint`, `smallint`, `int`, `bigint`, `decimal` and `numeric`, and is rounded down.

| Share | Shown | |
|---|---|---|
| Under 80 % | As text | Nothing to do |
| 80 % and over | Amber, and a warning verdict | Plan the change |
| 95 % and over | Red, and a critical verdict | Do it now |

The verdict names the table nearest to running out and says how many more are over 80 %; **Show it** selects it, and the **Sizes** tab says how many numbers are left. Hover **Identity used** on any table for the advice. SqlVitals writes no script for this, as the right one depends on your keys and applications. The choices:

- **Change the column to a wider type** (`bigint`), together with every foreign key column that refers to it. On a large table this rewrites the rows and blocks the table meanwhile, so plan the downtime. This is the lasting fix.
- **Reseed to the unused negative numbers**, as a stopgap: `DBCC CHECKIDENT` with `RESEED` restarts an `int` column at -2,147,483,648. It is quick, but check first that no row uses those numbers and that your applications accept them, and that nothing relies on newer rows having higher numbers. `tinyint` has no negative numbers.

A column reseeded to before its seed shows **0 %**, since none of the range from the seed on counts as used again, and the **Sizes** tab says it was reseeded. Watch those yourself: when it reaches the seed, it meets the numbers of older rows.

The figures are of the numbers given out, not of the rows: deleted rows, rolled back inserts and gaps after a restart use numbers too. A table under a schema change shows a dash. Sequences aren't covered.

### A table's sizes

On the **Sizes** tab, select a table to see its data, indexes, total and rows, then:

- **A bar** of the whole table: its data, each index, and any flagged index in amber. Hover a part for its name and size. It always shows the whole table, whatever the grid's filters hide.
- **A grid of its indexes:** name, type, rows, reserved and used size, share of the table's total, **Reads** (seeks + scans + lookups) and **Writes**.

Reads and writes count from the last restart, and the page says when that was. A count that's low soon after a restart doesn't mean much.

**A flagged index** reads *Few reads, many writes*, with a link to [Index Health](#index-health). It's flagged when it's a nonclustered index of at least 100 MB that doesn't enforce uniqueness, written at least 1,000 times, and read at most once per 10 writes. That makes it worth a look, not a reason to drop it. Index Health reads the connection's database: when another one is chosen here, the page says so.

Choosing another table or database cancels what's still being read for the last one, on the server too. Space used by XML and spatial indexes' internal tables isn't counted.

### Opened from another page

From 0.87.0 you can follow a problem here without finding the table again:

| From | How | Opens on |
|---|---|---|
| [Stale Stats](#stale-statistics) | Double-click a row, or **Open in Table Statistics** | The database and table, on the **Statistics** tab with that statistics object |
| [Index Health](#index-health): **Unused Indexes**, **Duplicate Indexes** (from 0.99.0) or **Fragmentation** | Double-click a row, or **Open in Table Statistics** | The database and table, on **Sizes** |
| An [execution plan](Execution-Plans.md#working-with-it), in its window or the details drawer | Click an operator on a table, then **Open Table Statistics** in **Properties** | The database and table, on **Statistics** if the plan names the statistics the optimizer used |

A banner says which page it was opened from, **Back** returns there with its selection as it was, and the active connection doesn't change.

If it can't open what was asked for, it says so under the tables, and the page still works:

| What happened | What it does |
|---|---|
| The table was dropped or renamed, or the login can't see it | Stays on the database, with no table selected. **Refresh** looks again |
| The statistics object is gone | Opens the table on another statistics object |
| The login can't open that database, or it's offline | Shows the connection's database |
| Azure SQL Database, and the target is in another database | Shows the connected database, and says to connect to the other one |
| The plan came from a server you've since switched away from | Doesn't look for the table here: one of the same name would be a different table |

### The Statistics tab

Select a table and open **Statistics**. It reads only while the tab is showing, and choosing another object cancels what's still being read. From top to bottom:

**Statistics object** lists the table's statistics, index and column ones, with a line saying which kind it is and which column its histogram is on. The tab starts on the clustered index's statistics. With no clustered index, or a clustered columnstore index, it starts on the first statistics object that isn't on a columnstore index.

**FULLSCAN** and **Generate UPDATE STATISTICS Script** open a script for the chosen object in a window for review, as on [Stale Stats](#stale-statistics). SqlVitals never runs it.

**A login that can't read the object** (from 0.87.0) sees *This login can't read these statistics*, what would allow it and what that also allows, in place of the figures and chart, and the script is off. Another object on the same table may still be readable, as a grant can be per column. See [Reading statistics](Server-Impact-and-Permissions.md#table-statistics-reading-statistics).

**The figures:**

| Figure | Meaning |
|---|---|
| **Last updated** | When these statistics were last built. Plans compiled since use what they said then |
| **Rows** | Rows in the table, or in the filter, when they were last built |
| **Rows sampled**, **Sample rate** | Rows read to build them, and that as a share of rows |
| **Steps** | Steps in the histogram: at most 200, and one for NULL |
| **Modifications** | Changes to the leading column since they were last built |

**The verdict and What to look at** give the object's rating, then each finding: what was found and what to try. Finding text names steps by number, never by key.

| Finding | Shows when | Rating | Try |
|---|---|---|---|
| **Past the auto-update threshold** | Modifications are past the [threshold](#statistics-health) | Poor | Check `AUTO_UPDATE_STATISTICS` is on and a query has compiled since, or generate the script |
| **Low sample rate** | A sample under 10 %, fewer than 10 rows read per distinct value, and distinct values under 90 % of the rows | Fair | `FULLSCAN`, or a higher `SAMPLE` with `PERSIST_SAMPLE_PERCENT = ON` |
| **Frequent value hidden in a range** | A step's `AVG_RANGE_ROWS` is at least 100, and 10× or more above the steps beside it | Fair | `FULLSCAN`, which can give the value a step of its own, or filtered statistics |
| **Skew** | One step holds 25 % or more of the rows, and its key's rows or its average per value is 10× or more above the unknown-value estimate | Good | A filtered index or filtered statistics |
| **Parameter sensitivity** | A step key's `EQ_ROWS` is 10× or more above or below the unknown-value estimate | Good | `OPTION (RECOMPILE)` or `OPTIMIZE FOR`, and compare the plans |
| **Few steps** | Under 100 steps, with 1,000 or more distinct values per step | Good | Fine for evenly spread values. If not, filtered statistics for the busy ranges |
| **NULL share** | The NULL step holds 25 % or more of the rows | Good | A filtered index or filtered statistics with `WHERE column IS NOT NULL` |

Only the first two apply to a histogram of under 1,000 rows, whose shape doesn't move a plan enough to mention.

**Histogram** is a chart with one column per step, in step order: `EQ_ROWS` and `RANGE_ROWS` stacked, the key below, and a dashed line at the unknown-value estimate. Hover a step for its values and how the optimizer uses them. **Log scale** keeps small steps visible next to a huge one.

**The histogram grid** holds the same steps, with **Filter rows…**, **Copy All** and a **Steps** choice: **All steps**, **Keys 10x or more from the unknown-value estimate** or **Above-average AVG_RANGE_ROWS**. The chart and the findings always show the whole object, whatever the grid's filters hide.

**Density vector** has **Filter rows…** and **Copy All**:

| Column | Meaning |
|---|---|
| **Column prefix** | The leading column, then it with the next, and so on. A nonclustered index's vector also includes the clustering keys, which SQL Server adds to its rows |
| **All density** | 1 / the distinct values of the prefix |
| **Distinct values** | 1 / all density: also the estimate for `GROUP BY` on the prefix |
| **Average rows per value** | All density × rows |

**No histogram:** a message says so instead of an empty chart: the statistics were never built, or the table is empty. A columnstore index has none, and has no script, as `UPDATE STATISTICS` fails on one.

### Reading a histogram

| The query asks for | The estimate comes from |
|---|---|
| `= value`, a step's key | `EQ_ROWS` |
| `= value` between two keys | `AVG_RANGE_ROWS` (`RANGE_ROWS` / `DISTINCT_RANGE_ROWS`), whatever the value's real count |
| `= @variable` the optimizer can't see | The unknown-value estimate: all density × rows, the dashed line |
| `IS NULL` | The NULL step's `EQ_ROWS` |
| `GROUP BY` on a column prefix | **Distinct values** in the density vector |

See the recipe [Why did this query get a bad row estimate?](How-To-Recipes.md#why-did-this-query-get-a-bad-row-estimate)

### Histogram keys are real values

`RANGE_HI_KEY` values are real values from the table, and could be emails or names. They show only in the chart, its tooltip and the histogram grid. They aren't written to the history database, the activity log or notifications, and Export for AI doesn't include them. The [cache](Cache.md) (from 0.93.0) keeps them, encrypted for your Windows user, only while **Cache query text, plans and statistics values** is on in Settings → Cache; off, each histogram is read live. **Copy**, **Copy All** and **Export to CSV** on the grid do include them, because you're plainly exporting that grid.

### Filters

Both grids work as described in [Working with Grids](Working-with-Grids.md#filter): **Copy**, **Copy All** and **Export to CSV** take the rows shown, and **Refresh** and leaving the page keep the filters. The tables also have a **Schema** filter and a **Health** filter (Fair, Good, Locked, Poor) that take several values; a table whose health hasn't arrived matches no Health choice until it does. The indexes have a **Type** filter and **Flagged only**. **Clear filters** turns off every filter on its grid. Filtering the tables never changes the table selected, even when it hides that row.

**Refresh** and leaving the page also keep the tab, the statistics object, the **Steps** choice, **Log scale** and **FULLSCAN**.
