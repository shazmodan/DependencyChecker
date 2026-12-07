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

Compile order matches the `.fsproj`: `Domain` → `Glob` → `Csv` → `TargetFrameworks` → `Discovery` →
`ProjectReader` → `Assets` → `Scan` → `Restore` → `Radar` → `Filtering` → `Report` → `Output/{Terminal,Json,Html}` → `Cli` →
`Program`. `Cli.run` takes its network, config folders, cache folder, current folder, restore and writers as
parameters so tests never touch the network, run `dotnet` or use the console.

## Conventions

- Never do culture-sensitive string comparison on text that may hold control characters (BOM, ESC): use ordinal.
  This caused real bugs in `Csv` and in tests (`StartsWith`, `Assert.Contains` without `StringComparison.Ordinal`).
- Radar text is untrusted: descriptions are reduced to plain text in `Radar.stripHtml`, and the HTML output
  encodes every value. The HTML must stay self-contained (no external URLs).
- Config trust: only the user-profile `depcheck.json` is always honoured; the current folder's one is ignored when it
  contains, is inside, or equals the scanned tree (`Cli.readConfig`). Project paths must stay inside the scan root
  (`Scan.projectFilesIn`, `Cli.scanRootFor`); absolute/UNC paths are never opened.
- Untrusted XML goes through `Safe.loadXml` only (no DTDs, size cap); never call `XDocument.Load(path)` directly.
- Terminal output goes through `Safe.clean`.
- The radar URL is restricted to https `docs.google.com`; redirects only to Google hosts; 5 MB cap.
