# Building and Contributing

*For developers.* Build SqlVitals from source, run the tests, build the installer, release a new version, and add a new screen.

## Prerequisites

- **.NET 10 SDK**. The app, Engine and their tests target .NET 10 (#163); CI builds with the 10.0 SDK.
- **Windows 10/11**. WPF is Windows-only, and the Installer tests run on .NET Framework 4.7.2.
- A SQL Server or Azure SQL to point at, with `VIEW SERVER STATE` / `VIEW DATABASE STATE`.
- Optional: **Visual Studio 2026** (Visual Studio 2022 can't target .NET 10).

## Build, test, run

```powershell
git clone https://github.com/aselasampath/sqlvitals.git
cd sqlvitals

dotnet build SqlVitals.slnx              # all seven projects
dotnet test                              # Engine.Tests + Desktop.Tests + Installer.Tests
                                         # (+ Engine.IntegrationTests, skipped without a server)
dotnet run --project SqlVitals\Desktop   # start the app
```

**A warning fails the build** (#164). `Directory.Build.props` sets `TreatWarningsAsErrors`, `AnalysisLevel` *latest-recommended* (the .NET code-quality analyzers) and `EnforceCodeStyleInBuild` for every project, and `.editorconfig` holds the code style. When the build stops on a warning:

- **Fix it.** Most have a quick fix (Ctrl+. in Visual Studio).
- **Or suppress that one finding, next to the code, with the reason:** `[SuppressMessage("Design", "CA1001", Justification = "…")]` on the member, or `#pragma warning disable` / `restore` around the line with a comment. Never in a project file or for the whole codebase.
- `.editorconfig` turns a rule down only when it doesn't fit a whole kind of code, and says why: underscores in test names (`Method_Scenario_Result`), and CA1859's concrete types, which would replace the read-only interfaces the code keeps on purpose. Style rules the code doesn't follow everywhere yet (braces, `var`, expression bodies, collection expressions, primary constructors) are suggestions: the IDE hints, the build doesn't stop.
- The two LiveCharts projects (Desktop and Desktop.Tests) set `NoWarn` for `NU1701`: SkiaSharp.Views.WPF and OpenTK only ship .NET Framework builds, and they run fine on .NET 10.
- NuGet's vulnerability warnings (`NU1901`–`NU1904`) stay warnings: an advisory against a dependency shows in the build, but doesn't stop an unrelated fix from shipping. Dependabot opens the PR that updates it (see [Dependency updates](#dependency-updates)).

**Coverage**, as CI measures it:

```powershell
.\.github\scripts\Test-WithCoverage.ps1    # all three test projects, with coverlet
# artifacts\coverage\report\SummaryGithub.md: line and branch coverage per class
```

One test project at a time:

```powershell
dotnet test SqlVitals\Engine.Tests
dotnet test SqlVitals\Desktop.Tests      # the app's services; Windows only (WPF, DPAPI)
dotnet test SqlVitals\Installer.Tests
```

### Against a real SQL Server

`Engine.IntegrationTests` (#46) runs every repository method against a SQL Server: the queries, and the C# that maps their rows, so a column of another type than the code reads fails too. Without a server its tests are skipped. Give it one where the login is **sysadmin**, on a machine you can throw away, such as a container:

```powershell
docker run -d --name sqlvitals-sql -p 1433:1433 -e ACCEPT_EULA=Y -e MSSQL_PID=Developer `
  -e MSSQL_AGENT_ENABLED=true -e "MSSQL_SA_PASSWORD=Your-Strong-Pa55" mcr.microsoft.com/mssql/server:2022-latest
$env:SQLVITALS_TEST_SERVER = "Server=localhost,1433;User ID=sa;Password=Your-Strong-Pa55;TrustServerCertificate=True"
dotnet test SqlVitals\Engine.IntegrationTests
```

The fixture (`SqlServerFixture`) drops and creates the **SqlVitalsIT** database (`Setup/Database.sql`: tables, procedures, Query Store, a plan guide, an orphaned user, a full, differential and log backup), runs a workload, forces a plan, makes a deadlock, creates and runs two Agent jobs (`Setup/AgentJobs.sql`, only where Agent runs), and holds a blocking chain open until the tests end. It leaves the database, the jobs and the backup files behind; the next run replaces them.

- `RepositoryCoverageTests` fails for a method of `IWaitStatsRepository` that no test names in a `[Covers(...)]`, and runs without a server.
- `AzureSqlDatabasePathTests` tells the repositories the server is Azure SQL Database (through the `ServerCapabilitiesCache` they share) and runs the Azure queries that SQL Server can run too. The Azure-only DMVs (`sys.dm_db_wait_stats`, `sys.dm_db_resource_stats`) and database-scoped event sessions are covered by `SqlParseTests` only.
- On GitHub Actions a missing `SQLVITALS_TEST_SERVER` fails the tests rather than skipping them.

**Rebuild while the app is running** (otherwise the build fails with *file locked*). Closing the window doesn't exit SqlVitals by default: it keeps running in the notification area. Choose **Exit** from its icon's menu, or:

```powershell
Get-Process -Name "SqlVitals.Desktop" -ErrorAction SilentlyContinue | Stop-Process -Force
dotnet build SqlVitals\Desktop --nologo
Start-Process "SqlVitals\Desktop\bin\Debug\net10.0-windows\SqlVitals.Desktop.exe"
```

**Visual Studio:** open `SqlVitals.slnx`, set `SqlVitals.Desktop` as the startup project, press **F5**.

**Only one SqlVitals runs per Windows session**, whichever exe it is. If an installed copy is running (perhaps hidden in the notification area), starting your dev build just brings the installed copy to the front and exits. Exit the installed copy first. They share `settings.dat` and `history.db`, which is why they can't run side by side.

## Repository layout

```text
SqlVitals.slnx
.github/workflows/pr-setup.yml   CI: tests + coverage on every PR to main, + Setup build once it's ready for review
.github/workflows/release.yml    Release: tag vX.Y.Z → tests, Setup build, checksums, provenance, GitHub Release
.github/workflows/sql-integration.yml   The repositories' SQL against SQL Server 2017–2025 (Linux containers)
.github/scripts/Test-WithCoverage.ps1   Both workflows' test step: tests, coverlet, ReportGenerator
.github/dependabot.yml           Weekly NuGet and Actions updates, one PR each
.github/CODEOWNERS               Who must review what: the maintainer, with the build, CI and Setup paths named
Directory.Build.props            Build rules for every project: warnings are errors, analyzers on, lock files
nuget.config                     Packages come from nuget.org only, every id mapped to it
.editorconfig                    Code style; which rules fail the build
SqlVitals/
  Desktop/          WPF app: Pages/, ViewModels/, Controls/, Windows/, Helpers/, Services/, Styles/
                    (+ appsettings.json)
  Engine/           Models/, Repositories/, History/, Regressions/, Scripting/, Export/,
                    Filtering/, Monitoring/, Errors/ (a class library)
  Engine.Tests/     xUnit
  Engine.IntegrationTests/   xUnit against a real SQL Server (SQLVITALS_TEST_SERVER)
  Desktop.Tests/    xUnit for the app's services (settings file, monitoring), pages,
                    and the MVVM guard tests over the app's sources
  Installer/        Setup wizard: Core/ (logic, no WPF), Views/, Build-Installer.ps1
  Installer.Tests/  xUnit for Installer/Core
  Branding/         Icon sources + Build-Icon.ps1
```

See [Architecture](Architecture.md) for how the pieces fit together.

## Build the installer

```powershell
.\SqlVitals\Installer\Build-Installer.ps1                                # unsigned dev build
.\SqlVitals\Installer\Build-Installer.ps1 -CertificateThumbprint <sha1>  # signed release build
# artifacts\SqlVitals-Setup-<version>.exe (+ .sha256)
# artifacts\SqlVitals-<version>-win-x64-portable.zip (+ .sha256)
```

The script publishes `SqlVitals.Desktop` **self-contained** for win-x64 and zips that folder, inside a `SqlVitals-<version>` folder, as the portable zip. It then writes a manifest with each file's size and SHA-256, zips it, and embeds the zip in `SqlVitals.Setup.exe`. A plain `dotnet build` also builds Setup, but **without the payload**, and that Setup says so when it starts.

**Version:** `<Version>` in `SqlVitals/Desktop/SqlVitals.Desktop.csproj` is the release number. CI and the installer both read it.

## CI

`.github/workflows/pr-setup.yml` runs on every pull request to `main` (opened, pushed to, reopened, ready for review) on `windows-latest`, unless the PR changes only `docs/` and `.md` files:

1. Reads the version from the Desktop `.csproj`.
2. Runs `Installer.Tests`, `Engine.Tests`, then `Desktop.Tests` (Release) with coverlet, through `.github/scripts/Test-WithCoverage.ps1`. A build warning fails this step.
3. Posts the coverage, line and branch per assembly, as a comment on the PR, and updates that same comment on every later run. The run summary lists every class. Nothing fails on a low number yet.
4. Builds an **unsigned** Setup and collector zip with `Build-Installer.ps1 -SkipPortable`. The portable zip holds the same app as Setup, so PRs don't build it; releases do.
5. Posts the file names, sizes, SHA-256 hashes and commit to the run summary.
6. Uploads `SqlVitals-Setup-<version>-pr<N>` and `SqlVitals-Collector-<version>-win-x64-pr<N>` as artifacts, kept for up to **3 days** (Actions tab → run → *Artifacts*). Once they expire, re-run the workflow to build them again.

Steps 4–6 wait until the PR is ready for review: a **draft** PR runs the tests only, so pushing to a draft to try something in CI doesn't build Setup each time. Marking it *Ready for review* starts a full run.

Temporary files and NuGet packages go on the runner's work drive (*Use the faster drive*, here and in `release.yml`), because its `C:` is slow and the tests keep their SQLite files in `TEMP`. The packages are restored once for all the test projects.

A new push cancels the build still running for the previous one. PR builds are unsigned, so Windows SmartScreen may ask to confirm (*More info → Run anyway*).

`.github/workflows/sql-integration.yml` (#46, #313) runs on `ubuntu-latest`: one job per SQL Server version, each with that version's container (Developer edition, Agent on) as a service, running `Engine.IntegrationTests` (see [Against a real SQL Server](#against-a-real-sql-server)). A **pull request** runs the oldest and newest versions, **2017 and 2025**; a push to **`main`** runs all four, **2017, 2019, 2022 and 2025**, so a break only 2019 or 2022 shows appears after the merge. For a change that depends on the version, run all four on the branch by hand before merging. It runs on pull requests and pushes to `main` that change `SqlVitals/Engine/`, `SqlVitals/Engine.IntegrationTests/`, `Directory.Build.props`, `.editorconfig` or the workflow itself. A change elsewhere can't change the SQL, so it skips the run. Version tags don't run it either, because a tag points at a commit `main` has already tested. It also runs all four every Monday on `main`, to catch what changes without a commit: a new cumulative update in the `:<version>-latest` images, or a new .NET SDK whose analyzers add a warning. To run it by hand, for example before a release, use *Actions → SQL Server integration tests → Run workflow* or `gh workflow run sql-integration.yml --ref <branch>`. That runs all four; while trying something on a branch, pick one version (`-f sql=2022`) to use a quarter of the minutes. A version's failure doesn't cancel the others, and its test results are uploaded as an artifact (kept up to 3 days). Each job takes about three minutes.

**Artifact storage is billed** even though the runners are free for a public repository, so artifacts are kept only as long as they're useful. The repository's own limit (*Settings → Actions → General → Artifact and log retention*) caps the days set in the workflows. None of these checks is a required status check, so a workflow that skips a PR doesn't block its merge. If one becomes required, replace its `paths` filter with a job that always reports a result, or the PR waits forever.

### Dependency updates

Dependabot (#269) watches the NuGet packages and the GitHub Actions the workflows use.

- **Security updates** are on in *Settings → Advanced Security*. When an advisory is published against a package SqlVitals uses, the repository shows a Dependabot alert, and Dependabot opens a PR with the fixed version straight away, one per advisory.
- **Version updates** come from `.github/dependabot.yml`: every Monday, **one PR for NuGet and one for GitHub Actions**, each holding every update due. NuGet's is read from `SqlVitals.slnx`, so a new project is covered once it's in the solution.
- A version is offered only once it's **7 days old** (`cooldown`), so a hijacked release is likely to be pulled before it reaches a PR. Security updates don't wait.
- **No major versions of the runtime packages** (`Microsoft.Extensions.Configuration`, `.DependencyInjection`, `.Hosting` and `.Logging`, `Microsoft.Data.Sqlite`, `System.*`): they move with .NET, and SqlVitals stays on .NET 10, the LTS, until moving to the next one is a story of its own. Their 10.0.x patches still come. Other packages' major versions come in the weekly PR. If one breaks the build, comment `@dependabot ignore <package> major version` on that PR, and Dependabot rebuilds it without that update.

A Dependabot PR runs `pr-setup.yml` like any other, and `sql-integration.yml` when it changes the Engine, so check that both pass before merging it. Read what a major version changes before merging it, even when the build passes.

### Lock files

Every project has a `packages.lock.json` (#272) beside its `.csproj`. It pins every package the project restores, the ones it references and the ones those bring in, each with its exact version and content hash. Desktop, the collector and Engine also pin what they restore for `win-x64`, the runtime Setup publishes for, such as SqlClient's native SNI package. The two .NET Framework projects reference `Microsoft.NETFramework.ReferenceAssemblies` themselves, so their lock files are the same on every machine. `nuget.config` at the root allows only nuget.org and maps every package id to it, so no other feed on your PC or a runner can supply a package with the same name.

The three workflows restore in **locked mode** (`RestoreLockedMode: true` in their `env`). If a project's packages don't match its lock file, restore fails with `NU1004` instead of quietly resolving something new. On your PC restore still writes the lock files, so they change when you change a package.

To add, update or remove a package:

1. Change the `PackageReference` in the `.csproj`.
2. Run `dotnet restore SqlVitals.slnx --force-evaluate`. That rewrites the lock file of every project that uses the package, including the projects that reference it.
3. Commit the `.csproj` and the changed `packages.lock.json` files together. Read what changed in the lock files: a new package there is new code in the build.

Dependabot updates lock files in its own PRs, but a package that comes through a project reference is also in the lock files of the projects that reference it (Engine's packages are in all four test projects', for example), and Dependabot may miss some of them. If a Dependabot PR fails with `NU1004`, fix it on its branch: `gh pr checkout <number>`, run `dotnet restore SqlVitals.slnx --force-evaluate`, commit the lock files and push.

The lock files don't cover everything the build downloads:

- **The .NET runtime** bundled into Setup and the collector zip comes with the .NET SDK on the runner (`10.0.x` in the workflows), not from the lock files. So a new SDK patch brings that patch's runtime.
- **ReportGenerator**, the coverage report tool, is installed by `Test-WithCoverage.ps1` at the latest `5.*`. It only writes the report, and none of it ships.

### Pinned actions

Every `uses:` in the workflows names its action by the full 40-character commit SHA, with the release it is in as a comment (#273):

```yaml
uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
```

Whoever controls an action's repository can move a tag such as `v7` to another commit, but a commit SHA always names the same code. So the actions' code that runs in CI, and in the release build with its `contents: write` token, changes only when a PR here changes the SHA. (The .NET SDK and ReportGenerator still come at their latest patch: see [Lock files](#lock-files).)

Two settings in *Settings → Actions → General → Actions permissions* enforce it:

- **Require actions to be pinned to a full-length commit SHA** is on. A workflow that names an action by a tag or branch fails before its first step runs.
- **Only actions created by GitHub** (the `actions/` and `github/` organisations) are allowed, plus any listed by name in the same section. The list is empty today. Adding to it lets someone else's code run with the repository's token, so review it like a new package.

Dependabot's weekly GitHub Actions PR (see [Dependency updates](#dependency-updates)) changes the SHA and the version comment together. To add an action yourself, or move one to a new major version, look up the commit its release tag points at and paste both. Use the same command to review any PR that changes a pin, Dependabot's included: the SHA must be the one the tag in the comment points at in the action's own repository.

```powershell
gh api repos/actions/checkout/commits/v7.0.1 --jq .sha
```

The comment alone proves nothing. GitHub also runs `actions/checkout@<sha>` when that commit exists only in a fork of the repository, so a pin can carry the right comment and someone else's code.

The SQL Server images `sql-integration.yml` runs are still named by tag (`2022-latest` and so on), on purpose. That workflow tests the newest cumulative update of each version, and nothing from those images ships.

## Release a new version

Releases are built by `.github/workflows/release.yml` when a version tag is pushed. Nobody builds or uploads Setup by hand.

1. **Bump the version** in a PR: `<Version>` in `SqlVitals/Desktop/SqlVitals.Desktop.csproj` (and the version in this wiki's Home banner and footer). Merge it.

   In the same PR, **bring the list of SQL Server builds up to date** (#290): `SqlVitals/Engine/Data/SqlServerBuilds.json`. Open each version's `buildsUrl`, put the newest build of each branch in `newest`, with its `label`, `released` and `kb`; check the support dates on `supportUrl`; add a version that has come out; then set `asOf` to today. SqlVitals never downloads it, and says *Not checked* instead of *Pass* once it is 90 days old. `SqlServerBuildsTests` fails on a version without a support date or a link.
2. **Tag the merge commit on `main` and push the tag.** The workflow refuses a tag on a commit that isn't on `main`:

   ```powershell
   git switch main; git pull
   git tag v0.34.2              # "v" + <Version>, exactly
   git push origin v0.34.2
   ```

   > **Don't publish the release on GitHub's *Draft a new release* page.** A published release is immutable, so the workflow can't attach Setup to it. If you prefer the web page, create the tag there but click **Save draft**. The workflow then attaches Setup and publishes the draft for you.

3. **Watch the run:** *Actions → Release – Build and publish SqlVitals Setup*, or `gh run watch`. It takes about as long as a PR build.

What the workflow does, in two jobs. **Build and test** runs on Windows with a read-only token. **Hash, attest and publish** runs on Linux after it, holds the only write and signing permissions, and runs no code from the repository or its packages (#274):

1. Checks that the tagged commit is on `main` (`git merge-base --is-ancestor`). If it isn't, it stops before building anything, so every release is built from code that was reviewed and merged.
2. Checks that the tag is `v` + `<Version>`. If it isn't, it stops before building anything, so the tag, the Setup file name and the version in *Settings → Apps* always agree.
3. Runs `Installer.Tests`, `Engine.Tests` and `Desktop.Tests` (Release) with coverage, which goes to the run summary.
4. Builds Setup, the portable zip and the collector zip with `Build-Installer.ps1`.
5. Uploads `SqlVitals-Setup-<version>` (the `.exe` and `.sha256`), `SqlVitals-<version>-win-x64-portable` and `SqlVitals-Collector-<version>-win-x64` (each a `.zip` and `.sha256`) as run artifacts, kept for up to **7 days**. The publish job takes the files from there. The release itself keeps them; the run's copies only matter when the release can't take them (see the table below).
6. *(publish job)* Checks whether the tag's release is already published; if it is, the job neither attests nor changes anything (see the table below). Downloads the files, checks each against the `.sha256` the build wrote, and writes `SHA256SUMS.txt` (`sha256sum -c` format) for Setup and both zips.
7. Attests their **build provenance** with `actions/attest-build-provenance`, for the three files and `SHA256SUMS.txt`: a statement of the repository, workflow, tag and commit that built them, signed with a short-lived Sigstore certificate issued for this run and stored with the repository. `gh attestation verify` checks it (see [Installation → Check the download](Installation.md#check-the-download)). This needs `id-token: write` and `attestations: write`, given to the publish job only; the workflow itself has no permissions.
8. Creates the GitHub Release **as a draft**, titled *SqlVitals &lt;version&gt;*, with install, portable, collector and *Verify the download* sections (each download with its SHA-256) followed by notes generated from the PRs merged since the previous tag. It attaches all seven files and checks that the SHA-256 GitHub recorded for each matches the file built.
9. Publishes the release. A tag with a suffix, such as `v1.0.0-beta.1`, becomes a **pre-release**. Otherwise the release becomes *Latest*.

**Why a draft first:** releases in this repository are **immutable**. Once a release is published, its files can't be changed and its tag can't be reused. If anything fails before publishing, the release stays a draft you can fix or delete, and the tag can be pushed again.

| Problem | What to do |
|---|---|
| *vX points at &lt;commit&gt;, which isn't on main* | The tag is on a branch or a local commit. Merge the change to `main` first, delete the tag as in the next row, then tag the merge commit on `main`. |
| *Tag vX doesn't match &lt;Version&gt;* | Delete the tag (`git push origin :refs/tags/vX; git tag -d vX`), then either bump `<Version>` or tag the right number. |
| Tests or the build failed | Fix on `main` in a PR, delete the tag as above, then tag the new merge commit. |
| Failed after the draft was created (e.g. a network error) | Re-run the workflow: *Re-run failed jobs* runs only the publish job again, on the same build, while the run's artifacts are kept; *Re-run all jobs* builds again. The earlier draft is deleted (its tag stays) and made again from the re-run's files, so its notes and `SHA256SUMS.txt` always match them; then it is checked and published. If the problem is in the code, delete the draft on the Releases page and the tag, fix it, and tag again. |
| The tag already has a published release (e.g. published from the GitHub web page) | The release can't be changed, so it has no Setup, and the workflow makes no provenance for its rebuild, which would differ from anything on the release. The workflow says so in the run summary, and Setup is still in the run's **Artifacts** for 7 days (fewer if the repository's retention limit is lower). The tag of an immutable release can't be reused, so to put Setup on a release, bump `<Version>` (e.g. `0.34.0` → `0.34.1`) and push the new tag with `git`. |

**Release tags are protected** (#271). The *Release tags* ruleset covers every `v*` tag: only repository admins (today, only the maintainer) can create, move or delete one, and none can be force-pushed. Deleting a tag as the table above says therefore needs an admin. The ruleset is what keeps releases to reviewed code: a tag runs the `release.yml` of the commit it points at, so the workflow's *on `main`* check catches a mistake, not someone who could change the workflow.

Releases are **unsigned** for now; `SHA256SUMS.txt` and the build provenance let a user check a download by hand, but Windows doesn't check them. Code signing and an in-app update check are tracked in [#49](https://github.com/aselasampath/sqlvitals/issues/49).

## Contribution workflow

- Work is tracked in [issues](https://github.com/aselasampath/sqlvitals/issues). Branches are named `<issue>-<short-slug>`, e.g. `33-configure-health-thresholds-in-settings`.
- Open a PR to `main`. CI must pass, and reviewers can download the PR's Setup from the run's artifacts.
- **Keep a PR under about 800 changed lines** (added plus removed). Split bigger work into PRs that each build and pass on their own, for example the plumbing first and the screens that use it next. A mechanical change (a rename, a reformat) can go over if it's in a PR of its own.
- **Review before merging:** a person, or a `/code-review` pass in Claude Code. Fix what it confirms, with a test, and list the findings in the PR.
- Squash-merge titles follow `<Title> (#<issue>) (#<PR>)`.
- Bump `<Version>` in `SqlVitals.Desktop.csproj` when a change ships a feature. It reaches users when that version is tagged (see [Release a new version](#release-a-new-version)).
- Document what users see in this wiki: a feature's page, the sidebar, Home's feature map and the reference pages it touches. The README stays a short front page (what SqlVitals is, features in a line each, getting started, how it compares, links here); only touch it when one of those changes.
- Follow the MVVM rules in [Architecture](Architecture.md#mvvm). `MvvmGuardTests` names the file and line of a new offence. It also fails an allowlist entry that no longer offends, so when you move a page to its view model, take the page off the allowlists in the same PR.
- Changes to the build, CI or Setup files get a closer read: see [Reviewing outside pull requests](#reviewing-outside-pull-requests).
- Put pure logic in **Engine** and cover it with tests. Script generators, `RowFilter`, `DelimitedText`, `QueryRegressionDetector`, `HistoryDetailTracker`, `SpTraceXmlParser` and `ProcedureStatsDelta` are all database-free and unit-tested. Keep the WPF layer thin.

## Reviewing outside pull requests

The `mainbranch` ruleset requires a **code owner's review** before a pull request merges, and `.github/CODEOWNERS` (#270) names the maintainer as the owner of everything. The paths below are also listed there on their own, because they run with more power than the app itself. Read their changes line by line, not just the summary:

| What | Why it matters |
|---|---|
| `.github/` (workflows, `scripts/`, `dependabot.yml`, `CODEOWNERS`) | Runs in CI with the repository's token, builds the release, and decides who reviews what |
| `*.csproj`, `*.props`, `*.targets`, `*.slnx`, `nuget.config` (any casing), `packages.lock.json`, `global.json`, `.editorconfig` | MSBuild runs tasks and targets from project files at build time; a new package or source pulls in code; `.editorconfig` can turn off the analyzers that fail the build |
| `*.ps1` (`Build-Installer.ps1`, `Build-Icon.ps1`, `Test-WithCoverage.ps1`) | Runs on your PC or in CI |
| `SqlVitals/Installer/`, `*.manifest`, `SqlVitals/Collector/`, `Desktop/Services/CollectorControl.cs` | Setup runs as administrator; the collector runs as a Windows service, installed, started and stopped through an elevated `sc.exe` |
| `SqlVitals/Engine/Sql/SpTrace/` | The one SQL that writes: it creates, starts and drops an event session |

The same goes, wherever it is, for:

- **`.sql` that writes** outside `Engine/Sql/SpTrace/`: anything other than a read, in a new `.sql` file or a script generator's output. CODEOWNERS can't tell a read from a write, so this one is up to the reviewer. SqlVitals is read-only on the server apart from what [Server Impact and Permissions](Server-Impact-and-Permissions.md) lists.
- **Anything that downloads or runs a process**: `HttpClient`, `Process.Start`, a new URL, a new tool or action in a workflow step. A new action must be pinned by SHA (see [Pinned actions](#pinned-actions)).
- **A new or updated package**, including a Dependabot PR (see [Dependency updates](#dependency-updates)): check that the name is the one you expect, not a look-alike.

A first-time contributor's pull request doesn't run CI until the maintainer approves it (*Approve and run* on the PR). That's the *Require approval for first-time contributors* setting in *Settings → Actions → General*; keep it, or the stricter *all outside collaborators*. Approve it only after reading the diff, above all anything under `.github/` or a project file. CI for a fork's PR runs with a read-only token and no secrets, but it still runs the PR's code on a runner. That holds only while no workflow uses `pull_request_target`, which runs with the base repository's token and secrets: don't add one.

The maintainer is an admin, and admins can bypass the ruleset, so the maintainer's own pull requests merge without a second person's approval. A `/code-review` pass is the review then (see [Contribution workflow](#contribution-workflow)).

---

## Add a new screen: step by step

### 1. Write and test the query

Draft it in SSMS or Azure Data Studio. Make it work on both on-premises and Azure SQL Database (see [Azure branching](Architecture.md#azure-sql-database-branching)). Avoid reserved words as aliases (`ROWCOUNT`, `ROWS`, `TABLE`, `KEY`, `INDEX`, `VALUE`).

### 2. Add a model

`SqlVitals/Engine/Models/YourFeature.cs`:

```csharp
namespace SqlVitals.Engine.Models;

public record YourFeatureRow(
    string  SomeColumn,
    int     AnotherColumn,
    decimal ValueMB
);
```

### 3. Add the interface method

Add it to its area's interface, for example `SqlVitals/Engine/Repositories/IIndexRepository.cs`, and hand it on in `WaitStatsRepository.cs` (`=> _indexes.GetYourFeatureAsync();`). A feature that is an area of its own gets its own `IYourFeatureRepository` and `YourFeatureRepository`: add the interface to `IWaitStatsRepository`'s list and a field to `WaitStatsRepository`. The tests don't build until `Desktop.Tests/Fakes/FakeRepository.cs` has the method too: a property with its parameters and return type, and the method calling it, as for the others.

```csharp
Task<IEnumerable<YourFeatureRow>> GetYourFeatureAsync();
```

### 4. Write the query and implement it

The query is a file of its own, `SqlVitals/Engine/Sql/Index/YourFeature.sql` (the folder is the repository's area), which the build embeds:

```sql
SELECT some_column AS SomeColumn,
       another_col AS AnotherColumn,
       CAST(value_pages * 8.0 / 1024 AS DECIMAL(18,2)) AS ValueMB
FROM sys.some_dmv
ORDER BY ValueMB DESC
```

In `IndexRepository.cs`:

```csharp
// ── Your feature ──────────────────────────────────────────────────
public async Task<IEnumerable<YourFeatureRow>> GetYourFeatureAsync()
{
    using var conn = CreateConnection();
    return (await Q(conn, SqlScripts.Get("Index/YourFeature"))).Select(r => new YourFeatureRow(
        (string)r.SomeColumn,
        Convert.ToInt32(r.AnotherColumn),
        Convert.ToDecimal(r.ValueMB)));
}
```

> A part that depends on the server's version is a `/*MARKER*/` in the file, filled with `Replace` (see [Architecture → Where the SQL lives](Architecture.md#where-the-sql-lives)). `SqlScriptsTests` fails for a name that has no file, and `SqlParseTests` for SQL that doesn't parse under SQL Server 2016's or 2022's grammar.
>
> Always `Q(conn, sql)`, never `conn.QueryAsync`. Always `Convert.To*` for numbers, never casts or `?? 0`. See [DBNull-safe mapping](Architecture.md#dbnull-safe-mapping).
>
> Run it against a server in `Engine.IntegrationTests`: a test marked `[SqlServerFact]` and `[Covers(nameof(IIndexRepository.GetYourFeatureAsync))]`, with whatever the query needs to return rows added to `Setup/Database.sql`. `RepositoryCoverageTests` fails until a test covers the method.

### 5. Create the page

`SqlVitals/Desktop/Pages/YourFeaturePage.xaml`:

```xml
<Page x:Class="SqlVitals.Desktop.Pages.YourFeaturePage"
      xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
    <Grid Margin="20">
        <Grid.RowDefinitions>
            <RowDefinition Height="Auto"/>
            <RowDefinition Height="*"/>
        </Grid.RowDefinitions>
        <TextBlock Grid.Row="0" Text="Your Feature" Style="{StaticResource SectionHeader}" />
        <DataGrid x:Name="MainGrid" Grid.Row="1" ItemsSource="{Binding Rows}" AutoGenerateColumns="False" CanUserAddRows="False">
            <DataGrid.Columns>
                <DataGridTextColumn Header="Name"     Binding="{Binding SomeColumn}" Width="200"/>
                <DataGridTextColumn Header="Value MB" Binding="{Binding ValueMB, StringFormat=N2}" Width="100"/>
            </DataGrid.Columns>
        </DataGrid>
    </Grid>
</Page>
```

The page's view model reads the data. It goes in `SqlVitals/Desktop/ViewModels/Pages/YourFeatureViewModel.cs`, one file named after the page (see [Architecture → MVVM](Architecture.md#mvvm)):

```csharp
using CommunityToolkit.Mvvm.ComponentModel;
using SqlVitals.Engine.Repositories;
using SqlVitals.Engine.Verdicts;

namespace SqlVitals.Desktop.ViewModels.Pages;

public sealed partial class YourFeatureViewModel(IWaitStatsRepository repo) : PageViewModel
{
    [ObservableProperty]
    private IReadOnlyList<YourFeatureRow> _rows = [];

    // Run when the page opens, on Refresh and F5, and every RefreshInterval if you set one.
    protected override async Task LoadAsync(CancellationToken cancel) => Rows = (await repo.GetYourFeatureAsync()).ToList();

    protected override void OnAction(VerdictAction action) { }
}
```

`YourFeaturePage.xaml.cs` holds only the view. Page code that uses a repository fails `MvvmGuardTests`:

```csharp
using SqlVitals.Desktop.ViewModels.Pages;

namespace SqlVitals.Desktop.Pages;

public partial class YourFeaturePage : System.Windows.Controls.Page, IPageContext
{
    public PageKind Kind => PageKind.Snapshot;

    internal YourFeatureViewModel ViewModel { get; }

    public YourFeaturePage(YourFeatureViewModel viewModel)
    {
        InitializeComponent();
        ViewModel = viewModel;
    }
}
```

The page factory makes the view model the page's `DataContext` and runs it: it loads when the page opens, reads again on Refresh, and is cancelled when the page is left (see [Architecture → The page lifecycle](Architecture.md#the-page-lifecycle)).

Bind buttons to `[RelayCommand]` methods, not `Click=`. Add a `GridFilterBox` to filter the grid (see [Working with Grids](Working-with-Grids.md#under-the-hood)). Replacing `Rows` makes a new collection view, which drops the grid's sort and filter. Until the pilot (#184) settles how a bound grid keeps them, a page that needs them hands the view model's `Rows` to `DataGridRefresh.SetItemsSource` from code-behind instead of binding `ItemsSource`. Use theme brush keys, not hex colours.

### 6. Wire up navigation

The sidebar is built from `Desktop/Services/NavMenu.cs` (#124). Add the page to the group whose question it answers, with an icon no other page uses:

```csharp
new("Queries", "Queries", "Which queries cost the most, which got slower, and why?",
[
    ...
    new("YourFeature", "✨", "Your Feature", "Optional tooltip"),
]),
```

Then add its tag to `Desktop/Services/PageCatalog.cs`, and register it in `Desktop/Services/PageRegistrations.cs`, where the page factory finds it:

```csharp
.AddPage("YourFeature", (_, a) => new YourFeaturePage(new YourFeatureViewModel(a.Repo)), p => p.ViewModel)
```

`Desktop.Tests/NavMenuTests.cs` lists every page and the groups' layout, so update it too, and `PageFactoryTests` creates every page in `PageCatalog` through the factory. A tag `NavigateTo` is given with no button in `NavMenu` fails a `Debug.Assert`.

If the page has nothing to show on Azure SQL Database, also add it to `PagesAzureSqlLacks` with the reason. Its button is then disabled on such a connection, dimmed and marked **N/A** by the `NavButton` style, with the reason as its tooltip.

### 7. Add it to Export (optional)

In `ExportService.cs`:

```csharp
public const string G_YOUR_FEATURE = "Your Feature";
public static readonly string[] AllGroups = [ ..., G_YOUR_FEATURE ];

// In ExportAsync():
if (groups.Contains(G_YOUR_FEATURE)) tasks.Add((G_YOUR_FEATURE, FetchYourFeature()));

private async Task<string> FetchYourFeature()
{
    var rows = (await repo.GetYourFeatureAsync()).ToList();
    var sb = new StringBuilder();
    sb.AppendLine($"## Your Feature ({rows.Count} rows)");
    foreach (var r in rows)
        sb.AppendLine($"  {r.SomeColumn} | {r.ValueMB:N2} MB");
    return sb.ToString();
}
```

Then add a description for it to the `_descriptions` dictionary in `ExportPage.xaml.cs`.

### 8. Test and document

Add unit tests for any pure logic and for the view model, run `dotnet test` (the MVVM guard tests run with it), and document the screen in this wiki (its own page, the sidebar, [Home](Home.md)'s feature map, and [Architecture](Architecture.md)'s main flows).

---

## Common development errors

| Error | Cause | Fix |
|---|---|---|
| Build: *file locked by SqlVitals.Desktop* | The app is running | Kill it (see above) |
| `Invalid object name 'sys.master_files'` | Azure SQL Database | Add the `EngineEdition = 5` branch |
| `Cannot convert null to 'decimal'` | `DBNull` from Dapper | `Convert.ToDecimal(r.Col)` |
| `Error converting data type nvarchar to bigint` | A `sql_variant` column holding text | `CASE WHEN ISNUMERIC(CAST(value AS NVARCHAR(256))) = 1 THEN CAST(CAST(value AS NVARCHAR(256)) AS BIGINT) ELSE 0 END` |
| `Incorrect syntax near 'RowCount'` | Reserved word as an alias | Rename the alias |
| `Incorrect syntax near 'THEN'` | `CASE WHEN EXISTS (…)` in a GROUP BY, or an alias in `ORDER BY` after `GROUP BY` on Azure SQL | Use `LEFT JOIN` + `MAX(CASE …)`; order by the full expression |
| `NU1004: The package reference … has changed` or `… runtime identifiers have changed` | A package changed without its lock file (locked mode, as in CI) | `dotnet restore SqlVitals.slnx --force-evaluate` and commit the `packages.lock.json` files (see [Lock files](#lock-files)) |
| IDE: "type not found" for Models | Stale IntelliSense cache | Run `dotnet build`; it will report 0 errors |
