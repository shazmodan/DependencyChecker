# CLAUDE.md

`depcheck`: an F# dotnet tool that lists the NuGet packages and target frameworks of .NET solutions and flags
the ones the tech radar puts in the Caution ring. README.md covers behaviour; this covers the rest.

## Build and test

```sh
dotnet build -c Release
dotnet test -c Release
dotnet test -c Debug      # always as well
```

`global.json` pins SDK 10.0.404 and opts into the Microsoft.Testing.Platform runner. `Directory.Build.props` sets
`TreatWarningsAsErrors`. Tests copy `tests/Shazmodan.DepCheck.Tests/TestData` next to the test assembly; those are
fixture solutions (their `bin`/`obj` folders are intentional and un-ignored in `.gitignore`).

## Layout

Compile order matches the `.fsproj`: `Domain` → `Safe` → `Source` → `Versions` → `Glob` → `Csv` → `TargetFrameworks` →
`Discovery` → `ProjectReader` → `Assets` → `Scan` → `AzureDevOps` → `Restore` → `Nuspec` → `Resolver` → `References` → `FeedTrust` →
`NuGetConfig` → `Vulnerabilities` → `Feeds` → `Radar` → `Filtering` → `Report` → `Output/{Terminal,Json,Html}` → `Cli` → `Program`.
`--transitive` reads `obj/project.assets.json` where it exists (local only) and otherwise resolves from NuGet feeds
(`Feeds.resolveGroup`, run on every group after scanning; `AzureDevOps.scan` takes it as its `Transitive` function).
Feed resolution follows `<ProjectReference>`s (`References.build`, which reads referenced projects through the same
source).
`Cli.run` takes its network (radar fetch and Azure DevOps HTTP), environment lookup, config folders, cache folder,
current folder, restore and writers as parameters so tests never touch the network, run `dotnet` or use the console.
Discovery, Scan and ProjectReader read only through a `Source.FileSource` (the disk, or one Azure DevOps repository's
item listing, mapped under a virtual root that is never touched on disk).

## Conventions

- Never do culture-sensitive string comparison on text that may hold control characters (BOM, ESC): use ordinal.
  This caused real bugs in `Csv` and in tests (`StartsWith`, `Assert.Contains` without `StringComparison.Ordinal`).
- Radar text is untrusted: descriptions are reduced to plain text in `Radar.stripHtml`, and the HTML output
  encodes every value. The HTML must stay self-contained: it loads nothing from elsewhere. Its only external URLs are
  advisory links (`<a>`, https only, `rel="noopener noreferrer"`).
- Config trust: only the user-profile `depcheck.json` is always honoured; the current folder's one is ignored when it
  contains, is inside, or equals the scanned tree (`Cli.readConfig`). Project paths must stay inside the scan root
  (`Scan.projectFilesIn`, `Cli.scanRootFor`); absolute/UNC/drive paths are never opened. `Scan.inside` is that rule,
  for solution entries and `<ProjectReference>`s alike.
- Untrusted XML goes through `Safe.loadXml` only (no DTDs, size cap); never call `XDocument.Load(path)` directly.
- Terminal output goes through `Safe.clean`.
- The radar URL is restricted to https `docs.google.com`; redirects only to Google hosts; 5 MB cap.
- Azure DevOps: https only; the token comes from `DEPCHECK_ADO_TOKEN`/`SYSTEM_ACCESSTOKEN`, never argv, and goes only to
  the exact host and port of the target (`AzureDevOps.mayReceiveToken`, also applied to redirects). URLs are built from
  the target, never taken from responses. Remote sources never restore or read `project.assets.json`.
- NuGet feeds: a scanned repository's `nuget.config` may *name* feeds, but only the user trusts them (`FeedTrust`):
  nuget.org (unless `trustNuGetOrg: false`), feeds on a scanned Azure DevOps server (unless `--no-trust-server-feeds`),
  `--feed`, and `trustedFeeds` from the user-profile depcheck.json only (`trustedFeeds`/`trustNuGetOrg` in the current
  folder's file are always ignored). Untrusted feeds are never contacted, only reported, and never fail
  the run. The token goes only to trusted feeds on a scanned server or marked `sendToken`. A feed's
  `PackageBaseAddress` must be on its own host; package ids are validated before they enter a URL or cache path.
  An empty token passed to `AzureDevOps.Http` means an anonymous request; redirects stay on the same origin either
  way. Feed URLs with a backslash, user info or an encoded slash are never trusted, and requests use the parsed Uri
  that `FeedTrust.classify` judged; `FeedTrust.display` is for output only.
- Vulnerabilities (`--vulnerable`): `Feeds.vulnerabilities` reads the `VulnerabilityInfo` resource of trusted feeds
  only; its index and pages must be https on the feed's own host. The data is untrusted: `Vulnerabilities.parsePage`
  skips bad ids, severities and ranges and keeps only https advisory URLs.
- Restore runs only with `--restore`; `--no-restore` is accepted and does nothing.
