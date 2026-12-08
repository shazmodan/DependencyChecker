# depcheck

Lists the external NuGet packages and target frameworks used by .NET solutions, and flags the ones your
tech radar says to get rid of (ring **Caution**).

```
dotnet tool install --global Shazmodan.DepCheck
```

It needs the .NET 10 runtime. To install without nuget.org, see
[Install it as a tool, also without nuget.org](#install-it-as-a-tool-also-without-nugetorg).

```
depcheck [<path>] [--format terminal|json|html] [--out <file>] [--transitive] [--no-restore]
         [--radar <csv-path|google-sheets-url>] [--radar-map <file>]
         [--include <glob|all>]... [--exclude <glob>]... [--only-radar]
         [--fail-on-hold] [--fail-on-ring <ring>]...
```

Without `<path>` the current folder is searched. If it holds no solution and is inside a repository, the nearest
parent folder that has one is used, up to the repository root (the folder holding `.git`).

`<path>` is a `.sln`/`.slnx` file, or a folder. A folder is searched recursively and every solution found is
reported separately (`bin`, `obj`, `node_modules`, `.git`, `.vs` and dot-folders are skipped).

## Output

- **terminal** (default): one table per solution.
- **json**: `solutions` (each with `targetFrameworks` and `packages`), `packages` and `frameworks` (each with the
  solutions using every version), `flagged`, `warnings`.
- **html**: one self-contained file. Without `--out` it is written to the current folder, as
  `<solution>-depcheck.html` for one solution and `depcheck-report.html` for several, replacing an earlier one. *By solution* lists each solution with its target frameworks and
  dependencies; *By package* lists each package with its versions and the solutions that use it, and marks
  version mismatches. Search, and a "flagged only" filter. On narrow screens the tables stack.

Warnings go to stderr.

## Radar

`--radar` takes a local CSV (columns `name,ring,quadrant,...,description`) or a Google Sheets URL, which must be
readable by anyone with the link. The sheet is downloaded as CSV and cached in the `depcheck` folder under your local application data folder (`%LOCALAPPDATA%\depcheck` on Windows, `~/.local/share/depcheck` on Linux); if a
later download fails the cache is used and a warning is printed.

Radar names are not NuGet ids, so a package matches a radar entry when:

1. a glob in the **radar map** (`radar-map.json`, `{ "<radar name>": ["<package id glob>"] }`) for that entry matches, or
2. its id equals the entry name or starts with `name.` (case-insensitive), e.g. `Serilog.Sinks.Console` matches `Serilog`.

Target frameworks match runtime entries by name: `net6.0` is `.NET6`, `net472` is `.NET Framework 4.7.2`,
`netcoreapp3.1` is `.NET Core 3.1`.

### Config file

Defaults can live in a `depcheck.json` (flags win):

```json
{ "radar": "https://docs.google.com/spreadsheets/d/<id>/edit?gid=0", "radarMap": "C:/tools/radar-map.json" }
```

- The file in your **user profile folder** is always used.
- A `depcheck.json` in the **current folder** is used only when that folder is unrelated to the scanned folder. If it
  is the scanned folder, inside it, or contains it, it is ignored with a warning: a scanned repository must not be
  able to choose its own radar and hide Caution packages. Use `--radar` or the profile file instead.
- A `depcheck.json` in a *parent* folder of the scanned repository counts as part of the scanned tree's surroundings and is
  ignored too (it contains the scan). Only the profile file is trusted there.
- Relative paths are resolved against the config file's folder. Network (UNC) paths are refused.

## What is read

Projects are only read from inside the scan root. For a folder argument that is the folder. For a single `.sln`/`.slnx`
it is the nearest enclosing repository root (a folder holding `.git`), or the solution's folder if there is none, so
projects in sibling folders of the same repo are found. Absolute, UNC and drive-letter project paths are never opened,
and projects outside the scan root are skipped with a warning. Symlinks and junctions are not followed while
searching for solutions.

## Transitive packages and restore

`--transitive` reads `obj/project.assets.json`. When a project of a solution has none, depcheck runs
`dotnet restore` on that solution first.

**Restoring runs code from the scanned repository** (MSBuild targets, SDKs and packages it names), with your rights,
and uses the package sources it configures. Use `--no-restore` on code you do not trust. Without `--transitive`
nothing is ever run.

A solution that was found in a parent folder (no `<path>` given) is scanned but not restored; pass it as `<path>` to
restore it.

A solution that lists a project outside the scan root, of any type, is not restored. That check covers the solution
file only: restore also follows what the projects themselves reference. A failed restore is reported with its error
codes; run `dotnet restore` yourself for the full output.

Only `obj/project.assets.json` next to the project is looked for. With `UseArtifactsOutput` or a custom
`BaseIntermediateOutputPath`, every `--transitive` run restores again and the transitive packages are not listed.

## Filtering

`Microsoft.*`, `System.*`, `NETStandard.*`, `runtime.*` and `Azure.*` are hidden by default. `--include <glob>`
shows matching ones again; `--include all` turns the default exclusions off. A package that matches a radar
entry is always shown. `--exclude <glob>` always hides. `--only-radar` hides packages that are not on the radar.

## Exit codes

`0` ok. `1` `--fail-on-hold` (or `--fail-on-ring`, which implies it) was given and a package or target framework is in a
failing ring (default `Caution`). `2` usage or input error, including when no solution could be read.

## Building and running without nuget.org

depcheck itself needs no network at run time: give it a local radar CSV (`--radar radar.csv`, exported from the
sheet) and it reads everything from disk. Only *restoring the NuGet packages* needs a package source. The .NET SDK
named in `global.json` (10.0.404, newer feature bands allowed) is the only other requirement.

Packages used: `Argu` and `Microsoft.VisualStudio.SolutionPersistence` (the tool), `xunit.v3` and `FsCheck.Xunit.v3`
(the tests), and their dependencies.

Packages run code on your machine during `dotnet build` and `dotnet test` (analyzers, MSBuild targets, test code), so
every package source below is a trust boundary. Keep NuGet's signature validation on (the default) and never put an
untrusted folder or feed in the list.

### 1. After one restore, it works offline

Every restore fills the global packages folder (`%USERPROFILE%\.nuget\packages`, or `~/.nuget/packages`). Once the
packages are there, `dotnet build`, `dotnet test` and `dotnet run` work with no connection. To move that state to
another machine, copy the folder across, from a restore you trust.

### 2. A local folder as the only package source

The global packages folder is itself a valid local feed. Copy it (or just the packages above) to a folder, for
example `C:\local-feed`, and restore from it:

```
dotnet restore Shazmodan.DepCheck.slnx --source C:\local-feed
dotnet build Shazmodan.DepCheck.slnx --no-restore
dotnet test --no-restore
```

To guarantee that nuget.org is never contacted, use a config file that clears every other source. Keep it **outside
the repository** (for example `C:\depcheck-setup\nuget.local.config`, a sibling of the feed folder, not inside it; `nuget.local.config` is also ignored by git here) and
pass it explicitly. A committed config with a machine path breaks restores for everyone else:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="C:\local-feed" />
  </packageSources>
</configuration>
```

```
dotnet restore Shazmodan.DepCheck.slnx --configfile C:\depcheck-setup\nuget.local.config
```

Treat the feed folder as code you run: make it write-protected and access-controlled. Anyone who can write to it can
replace a package with a trojaned one. If you need stronger guarantees than a trusted folder, enable NuGet lock files
in your own fork (`RestorePackagesWithLockFile`, then restore with `--locked-mode`) so every package must match the
recorded content hash. This repository does not ship lock files.

### 3. An internal feed

If your organisation mirrors packages in an internal feed (Azure Artifacts, Artifactory, a file share ...), make sure
the packages above are available in it, and restore with `dotnet restore --source <feed-url>` or a config file that
contains `<clear />` and your feed.

- If the feed is combined with nuget.org (an upstream proxy, for example), configure
  [package source mapping](https://learn.microsoft.com/nuget/consume-packages/package-source-mapping) so each package id
  can only come from the source you intend. Otherwise a package with the same id on the public source can win.
- Never put credentials in a committed `nuget.config` (and never use `ClearTextPassword`). Use a user-level config, a
  credential provider, or environment variables, as your feed documents.

### Run it from source

```
dotnet run --project src/Shazmodan.DepCheck -c Release -- C:\Projects --radar radar.csv --format html --out report.html
```

### Install it as a tool, also without nuget.org

The tool package bundles its dependencies, so installing it needs only the folder holding the `.nupkg`. The same package
id is published on nuget.org, so install your own build from that folder **only**: a plain `--add-source` still queries
every configured source (nuget.org included) and picks the highest version, and `--ignore-failed-sources` would hide a
missing folder. Use a config file that contains `<clear />` and just that folder (same format as above), and pin the
version:

```
dotnet pack src/Shazmodan.DepCheck -c Release -o C:\depcheck-setup\nupkg
dotnet tool install --global Shazmodan.DepCheck --version 0.1.0 --configfile C:\depcheck-setup\nuget.tool.config
```

where `nuget.tool.config` lists only the folder that holds the `.nupkg` (the `-o` folder of `dotnet pack`). Keep it
outside the repository and outside the restore feed folder from section 2. The `<clear />` line is mandatory: without it NuGet merges in your user and machine config, nuget.org included, and the protection is gone:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="C:\depcheck-setup\nupkg" />
  </packageSources>
</configuration>
```

Then run `depcheck <path>`.

A `.nupkg` you build yourself is unsigned and, once installed, the tool runs with your full rights. Share it only through a trusted channel
and publish its SHA-256 through a different channel than the file, since a hash next to a tampered file proves nothing
(PowerShell: `Get-FileHash Shazmodan.DepCheck.0.1.0.nupkg`; Linux and macOS: `sha256sum Shazmodan.DepCheck.0.1.0.nupkg`).
Alternatively sign it (`dotnet nuget sign`) and verify with `dotnet nuget verify`.

Fetching the radar from a Google Sheets URL does need internet access; offline, use a CSV file, or a radar that was
fetched earlier (it is cached in the `depcheck` folder under your local application data folder and used if a later
download fails).

## Limitations

Projects are read statically, with no build (and no restore, except as described under `--transitive`). Property conditions are ignored (the last value wins),
and only simple `$(Property)` references are resolved. With `--transitive`, the packages of all target frameworks in `obj/project.assets.json` are merged; when a package has several versions, the highest is shown.

## Publishing

Releases go to nuget.org from GitHub Actions ([publish.yml](https://github.com/shazmodan/DependencyChecker/blob/main/.github/workflows/publish.yml)) with
[Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing): no API key is stored. The publish
job gets a short-lived GitHub OIDC token and exchanges it for a nuget.org key that is valid for one hour.

One-time setup:

1. On nuget.org, open your user menu, then **Trusted Publishing**, and add a policy: repository owner `shazmodan`,
   repository `DependencyChecker`, workflow file `publish.yml` (the file name only), environment `nuget`.
2. In the GitHub repository, open **Settings → Environments** and create the environment `nuget`:
   - Under deployment branches and tags, allow only tags matching `v*`.
   - Add a **required reviewer** (yourself). Every release then waits for your approval. With more than one
     maintainer, also turn on *Prevent self-review*.
   - Add a secret `NUGET_USER`: your nuget.org profile name, not your email address.
3. Under **Settings → Rules → Rulesets**, add a tag ruleset for `v*` that restricts creation, update and deletion to
   you, and protect `main` so changes arrive through reviewed pull requests.

Why the approval matters: the nuget.org policy trusts whatever `publish.yml` the tagged commit contains. Anyone who
can push a tag could tag a commit with an edited workflow that skips the checks. The workflow refuses tags that are
not on `main`, but only the required reviewer and the tag ruleset stop an edited workflow. Before approving a run,
check that the tag points at the commit on `main` you meant to release.

To release, set `<Version>` in [Shazmodan.DepCheck.fsproj](https://github.com/shazmodan/DependencyChecker/blob/main/src/Shazmodan.DepCheck/Shazmodan.DepCheck.fsproj), merge
it to `main`, then tag that commit and push the tag:

```
git tag v0.1.0
git push origin v0.1.0
```

The workflow fails if the tag does not equal `v<Version>`. A version on nuget.org can be unlisted but never replaced,
so every release needs a new version number.

## License

[MIT](https://github.com/shazmodan/DependencyChecker/blob/main/LICENSE)
