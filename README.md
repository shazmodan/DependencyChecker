# depcheck

[![NuGet](https://img.shields.io/nuget/v/Shazmodan.DepCheck)](https://www.nuget.org/packages/Shazmodan.DepCheck)
[![CI](https://github.com/shazmodan/DependencyChecker/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/shazmodan/DependencyChecker/actions/workflows/ci.yml)
[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-support-FFDD00?logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/shazmodan)

Lists the external NuGet packages and target frameworks used by .NET solutions, and flags the ones your
tech radar says to get rid of (ring **Caution**).

```
dotnet tool install --global Shazmodan.DepCheck
```

It needs the .NET 10 runtime. To install without nuget.org, see
[Install it as a tool, also without nuget.org](#install-it-as-a-tool-also-without-nugetorg).

```
depcheck [<path|azure-devops-url>]... [--format terminal|json|html] [--out <file>]
         [--transitive] [--restore] [--feed <url>]... [--no-trust-server-feeds]
         [--radar <csv-path|google-sheets-url>] [--radar-map <file>]
         [--include <glob|all>]... [--exclude <glob>]... [--only-radar]
         [--fail-on-hold] [--fail-on-ring <ring>]... [--vulnerable]
         [--fail-on-vulnerable [low|moderate|high|critical]] [--color auto|always|never]
```

Without `<path>` the current folder is searched. If it holds no solution and is inside a repository, the nearest
parent folder that has one is used, up to the repository root (the folder holding `.git`).

`<path>` is a `.sln`/`.slnx` file, or a folder. A folder is searched recursively and every solution found is
reported separately (`bin`, `obj`, `node_modules`, `.git`, `.vs` and dot-folders are skipped). A value starting with
`https://` is an [Azure DevOps URL](#azure-devops). Several paths and URLs can be given; they make one report.

**Projects without a solution.** When a folder (or, with no `<path>`, the current folder and its parents in the
repository) has no `.sln`/`.slnx` anywhere, every `*.csproj`, `*.fsproj` and `*.vbproj` in it is read instead. They
form one group named `<folder> (no solution)`. A folder that has solutions is read as before: only the projects its
solutions list.

## Output

- **terminal** (default): one table per solution, then the repositories that were not scanned and the untrusted
  package feeds. Caution rings are shown in red when the output is coloured: with `--color auto` (the default) that
  is in a terminal and in an Azure Pipelines log (`TF_BUILD` is set), unless `NO_COLOR` or `FORCE_COLOR=0` is set; any other
  `FORCE_COLOR` turns it on anywhere else. `--color always` and `--color never` override all of these. A report written with `--out` is
  never coloured.
- **json**: `solutions` (each with `kind`, `"solution"` or `"projects"`, `targetFrameworks`, `packages`, and for
  Azure DevOps a `repository`), `packages` and `frameworks` (each with the solutions using every version), `flagged`,
  `warnings`, `notScanned` (`{ repository, reason }`), and `untrustedFeeds` (`{ url, namedIn, unresolved, trustable,
  reason, howToTrust }`). With `--transitive`, each package has `resolvedFrom` (`"assets"`, `"feeds"`, or `null` for
  a direct one) and each solution `transitiveFromFeeds`.
- **html**: one self-contained file. Without `--out` it is written to the current folder, as
  `<solution>-depcheck.html` for one solution and `depcheck-report.html` for several, replacing an earlier one. *By solution* lists each solution with its target frameworks and
  dependencies; *By package* lists each package with its versions and the solutions that use it, and marks
  version mismatches. Search, and a "flagged only" filter. On narrow screens the tables stack. A collapsible
  *Not scanned* section lists the repositories that were skipped, and an *Untrusted package feeds* section the feeds
  that were not contacted.

With `--vulnerable`, every format also shows [known vulnerabilities](#vulnerabilities): the terminal adds a
*Vulnerabilities* column (High and Critical in red, Low and Moderate in yellow), a count in the summary line and a
*Vulnerable packages* list with each advisory's URL; json gives every package (and every `packages` summary) a
`vulnerabilities` array of `{ version, severity, url }` and sets the top-level `vulnerable` (the number of package rows
with an advisory; `null` when vulnerabilities were not looked up); html adds a column of severity badges that link to
the advisories and a "vulnerable only" filter. The advisory links are the only links in the page; it still loads nothing
from elsewhere.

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
{
  "radar": "https://docs.google.com/spreadsheets/d/<id>/edit?gid=0",
  "radarMap": "C:/tools/radar-map.json",
  "trustedFeeds": [
    { "url": "https://pkgs.contoso.local/_packaging/Main/nuget/v3/index.json", "sendToken": true },
    { "url": "https://pkgs.contoso.local/_packaging/*" }
  ],
  "trustNuGetOrg": true
}
```

`trustedFeeds` lists the [package feeds](#transitive-packages) depcheck may contact. A URL is matched exactly (host
and port case-insensitively, the path as written, a trailing `/` ignored); one ending in `/*` trusts every feed under
that path. `sendToken` (default `false`) lets the feed receive the Azure DevOps token.

- The file in your **user profile folder** is always used.
- A `depcheck.json` in the **current folder** is used only when that folder is unrelated to the scanned folder. If it
  is the scanned folder, inside it, or contains it, it is ignored with a warning: a scanned repository must not be
  able to choose its own radar, hide Caution packages or trust its own feeds. Use `--radar` or the profile file instead.
- A `depcheck.json` in a *parent* folder of the scanned repository counts as part of the scanned tree's surroundings and is
  ignored too (it contains the scan). Only the profile file is trusted there.
- Relative paths are resolved against the config file's folder. Network (UNC) paths are refused.

## What is read

Projects are only read from inside the scan root. For a folder argument that is the folder. For a single `.sln`/`.slnx`
it is the nearest enclosing repository root (a folder holding `.git`), or the solution's folder if there is none, so
projects in sibling folders of the same repo are found. Absolute, UNC and drive-letter project paths are never opened,
and projects outside the scan root are skipped with a warning. Symlinks and junctions are not followed while
searching for solutions.

## Transitive packages

`--transitive` also lists the packages your packages bring in, and for each the direct packages it comes through.
Nothing from the scanned repository is run.

- A project that has an `obj/project.assets.json` (written by a restore) is read from that file. That is exact.
- Every other project, and every Azure DevOps repository, is **resolved from NuGet feeds**: depcheck starts from the
  project's direct packages and target frameworks, reads each package's dependencies (`.nuspec`) from the feeds, and
  applies NuGet's rules (lowest applicable version, direct and nearer references win, the highest of cousins at the
  same depth). With `CentralPackageTransitivePinningEnabled`, central versions pin transitive packages too.
  `<ProjectReference>`s are followed as restore does: a referenced project's packages flow in (not those with
  `PrivateAssets="all"`), for the target framework NuGet would pick, and they say which project brought them in (for
  example `Lib.csproj`). Only references inside the scan root are read; others are skipped with a warning. The
  result can still differ from a real restore: conditional items and custom MSBuild logic are not evaluated. Each
  solution that used feeds says so in the report, and JSON gives every transitive package a `resolvedFrom` of
  `"assets"` or `"feeds"`.

**Which feeds.** The ones the project's `nuget.config` files name, as restore would merge them: from the project's
folder up to the scan root (the repository root for Azure DevOps), nearest last, with `<clear/>`, `<add>`, `<remove>`,
`<disabledPackageSources>` and `<packageSourceMapping>`. The list starts with nuget.org, as the machine-wide
`NuGet.Config` usually does; that file, and `nuget.config` files above the scan root, are not read. Pass more feeds
with `--feed <url>` (repeatable): they are tried for every package, after the feeds the `packageSourceMapping` picks.
Without a mapping, an untrusted feed next to trusted ones gets a warning that the lists may be incomplete, and a feed
that fails while a later one has the package gets a warning that names where it came from. Credentials and API keys in `nuget.config` are never read.

**Trusted feeds.** A repository may *name* a feed, but only you decide which feeds depcheck contacts. Trusted are:

- nuget.org, unless your `depcheck.json` says `"trustNuGetOrg": false`;
- feeds on an Azure DevOps server you are scanning in this run (`--no-trust-server-feeds` turns that off);
- feeds given with `--feed`;
- feeds in `trustedFeeds` in the `depcheck.json` in your user profile folder (see [Config file](#config-file)); in a
  `depcheck.json` in the current folder, `trustedFeeds` and `trustNuGetOrg` are always ignored.

**An untrusted feed is never contacted.** It is listed under *Untrusted package feeds* in every report format, with
the `nuget.config` files that name it, the packages it left unresolved, and the `trustedFeeds` entry to add to your
profile `depcheck.json` to trust it. Untrusted feeds never change the exit code. An `http://` feed, a local folder or
file share, a URL with an environment variable (`%NAME%`), a user name or password, a backslash or an encoded slash
can never be trusted, and the report says why.

**Token.** `DEPCHECK_ADO_TOKEN` (or `SYSTEM_ACCESSTOKEN`) is sent only to trusted feeds on a scanned Azure DevOps
server, or marked `"sendToken": true`, and only to that exact host and port over https. Feed requests, with or
without the token, follow redirects only on the same host. A feed must keep its packages on its own host; one that
points elsewhere is not used.

**Cache.** Answers from the feeds are cached in the `depcheck` folder under your local application data folder:
package dependencies for good, version lists and feed indexes for a day. When a feed cannot be reached, older cached
data is used with a warning.

**Restore.** For exact results on code you trust, `--restore` runs `dotnet restore` first where
`obj/project.assets.json` is missing. **Restoring runs code from the scanned repository** (MSBuild targets, SDKs and
packages it names), with your rights, and uses the package sources it configures. `DEPCHECK_ADO_TOKEN` and
`SYSTEM_ACCESSTOKEN` are removed from the environment `dotnet restore` runs in, so the scanned code cannot read the
Azure DevOps token; a feed that needs credentials must get them another way (for example a NuGet credential provider).
A project file that is a symbolic link is not restored. For a folder without a solution, each project file without an
assets file is restored on its own. A solution or project found in a parent folder (no `<path>` given) is not
restored; pass it as `<path>`. A solution that lists a project outside the scan root, of any type, is not restored
(that check covers the solution file only: restore also follows what the projects themselves reference). A failed
restore is reported with its error codes and the project falls back to the feeds; run `dotnet restore` yourself for
the full output. Remote repositories are never restored. `--no-restore` is still accepted and changes nothing.

Only `obj/project.assets.json` next to the project is looked for. With `UseArtifactsOutput` or a custom
`BaseIntermediateOutputPath`, the feeds are used.

## Vulnerabilities

`--vulnerable` shows the known vulnerabilities of each package version, like `dotnet list package --vulnerable`. The
data comes from the `VulnerabilityInfo` resource of the feeds you trust: nuget.org (unless `"trustNuGetOrg": false`),
every `--feed`, the `trustedFeeds` of your user-profile depcheck.json (entries ending in `/*` are only used when
`--transitive` resolved packages from them), and the feeds `--transitive` used. Untrusted feeds are never asked. The data
must be on the feed's own host over https; it is cached for a day. Without `--transitive` only direct packages are
checked. A version given as a range or floating version (`1.*`) is not checked; when its package has advisories that is a
warning. When no trusted feed has vulnerability data there is a warning and no vulnerabilities are shown. Entries in the
data that cannot be read are left out, with a warning.

`--fail-on-vulnerable [severity]` implies `--vulnerable` and exits with code 1 when a package has an advisory of at least
that severity: `low` (the default), `moderate`, `high` or `critical`. It fails closed: when no vulnerability was found but
the data could not be read completely (no trusted feed had any, or a trusted feed's data failed to load), the report is
still written and the exit code is 2. Single entries that could not be read, and versions that could not be checked,
are warnings only: they do not make the run fail.

## Azure DevOps

depcheck reads repositories on an on-prem **Azure DevOps Server** (2019 or newer) over its REST API, without cloning
anything and without running code from them:

```
depcheck https://ado.example.com/                         # every repository in every collection
depcheck https://ado.example.com/DefaultCollection        # every repository in every team project
depcheck https://ado.example.com/DefaultCollection/Team   # every repository of one team project
depcheck https://ado.example.com/DefaultCollection/Team/_git/Repo
```

The server must sit at the host root (no `/tfs/` virtual directory). Only each repository's default branch is read.
Every solution is labelled with its `project/repo` (`collection/project/repo` when the run spans several collections).

**Token.** depcheck reads it from `DEPCHECK_ADO_TOKEN`, or from `SYSTEM_ACCESSTOKEN` when that is not set; there is no
command-line option for it, so it never shows up in logs or process lists. Locally, use a personal access token with
*Code (read)* scope. In a pipeline, map the built-in token:

```yaml
- script: depcheck https://ado.example.com/DefaultCollection --format html --out $(Build.ArtifactStagingDirectory)/depcheck.html --fail-on-hold
  env:
    SYSTEM_ACCESSTOKEN: $(System.AccessToken)
```

By default the pipeline token only sees its own team project. For collection-wide and server-wide scans, turn off
*Limit job authorization scope to current project* in the project settings, or store a PAT as a secret variable and
map it to `DEPCHECK_ADO_TOKEN`. Listing the collections of a server may need rights the token lacks; pass collection
URLs instead.

**Safety.** Only `https://` URLs are accepted (`http://` is an error). The token is sent only to the exact host and
port of each URL given, so it goes to every host you name: never build the URLs from untrusted input. Redirects to any
other host, or to http, are refused. Files are read under the same size caps
as local ones, and a repository with more than 100,000 files is skipped. Nothing is restored for remote repositories:
with `--transitive` their transitive packages are [resolved from the feeds](#transitive-packages) their `nuget.config`
names, and feeds on the scanned server are trusted and get the token. When any target is an Azure DevOps URL, the current folder's `depcheck.json` is ignored with a
warning, since a pipeline may have checked out one of the scanned repositories there; the profile file and flags still
count.

**Not scanned.** Repositories that were skipped are listed with a reason: disabled, empty or no default branch, over
the file cap, failed (with the error, also printed as a warning), or no .NET solution or project, with a guess at the
ecosystem from marker files (Node: `package.json`; Java: `pom.xml`, `build.gradle`; Python: `pyproject.toml`,
`requirements.txt`; Go: `go.mod`). A repository with .NET code is always scanned, whatever else it holds. One failing
repository does not stop the run.

## Filtering

`Microsoft.*`, `System.*`, `NETStandard.*`, `runtime.*` and `Azure.*` are hidden by default. `--include <glob>`
shows matching ones again; `--include all` turns the default exclusions off. A package that matches a radar
entry is always shown. `--exclude <glob>` always hides. `--only-radar` hides packages that are not on the radar.

## Exit codes

`0` ok. `1` `--fail-on-hold` (or `--fail-on-ring`, which implies it) was given and a package or target framework is in a
failing ring (default `Caution`), or `--fail-on-vulnerable` was given and a package has a known vulnerability of at least
that severity. `2` usage or input error, including when no solution or project could be read
anywhere, when an Azure DevOps URL that was given fails (401, 403, 404, host unreachable), and when
`--fail-on-vulnerable` could not read the vulnerability data completely.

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
