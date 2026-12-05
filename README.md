# depcheck

Lists the external NuGet packages and target frameworks used by .NET solutions, and flags the ones your
tech radar says to get rid of (ring **Caution**).

```
depcheck <path> [--format terminal|json|html] [--out <file>] [--transitive]
         [--radar <csv-path|google-sheets-url>] [--radar-map <file>]
         [--include <glob|all>]... [--exclude <glob>]... [--only-radar]
         [--fail-on-hold] [--fail-on-ring <ring>]...
```

`<path>` is a `.sln`/`.slnx` file, or a folder. A folder is searched recursively and every solution found is
reported separately (`bin`, `obj`, `node_modules`, `.git`, `.vs` and dot-folders are skipped).

## Output

- **terminal** (default): one table per solution.
- **json**: `solutions` (each with `targetFrameworks` and `packages`), `packages` and `frameworks` (each with the
  solutions using every version), `flagged`, `warnings`.
- **html**: one self-contained file. *By solution* lists each solution with its target frameworks and
  dependencies; *By package* lists each package with its versions and the solutions that use it, and marks
  version mismatches. Search, and a "flagged only" filter.

Warnings go to stderr.

## Radar

`--radar` takes a local CSV (columns `name,ring,quadrant,...,description`) or a Google Sheets URL, which must be
readable by anyone with the link. The sheet is downloaded as CSV and cached in `%LOCALAPPDATA%\depcheck`; if a
later download fails the cache is used and a warning is printed.

Radar names are not NuGet ids, so a package matches a radar entry when:

1. a glob in the **radar map** (`radar-map.json`, `{ "<radar name>": ["<package id glob>"] }`) for that entry matches, or
2. its id equals the entry name or starts with `name.` (case-insensitive), e.g. `Serilog.Sinks.Console` matches `Serilog`.

Target frameworks match runtime entries by name: `net6.0` is `.NET6`, `net472` is `.NET Framework 4.7.2`,
`netcoreapp3.1` is `.NET Core 3.1`.

### Config file

Defaults can live in a `depcheck.json` (flags win):

```json
{ "radar": "https://docs.google.com/spreadsheets/d/<id>/edit?gid=0", "radarMap": "C:\tools\radar-map.json" }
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

## Filtering

`Microsoft.*`, `System.*`, `NETStandard.*`, `runtime.*` and `Azure.*` are hidden by default. `--include <glob>`
shows matching ones again; `--include all` turns the default exclusions off. A package that matches a radar
entry is always shown. `--exclude <glob>` always hides. `--only-radar` hides packages that are not on the radar.

## Exit codes

`0` ok. `1` `--fail-on-hold` (or `--fail-on-ring`, which implies it) was given and a package or target framework is in a
failing ring (default `Caution`). `2` usage or input error, including when no solution could be read.

## Limitations

Projects are read statically, with no restore or build. Property conditions are ignored (the last value wins),
and only simple `$(Property)` references are resolved. `--transitive` needs `obj/project.assets.json`, so run a
restore first; the packages of the first target framework in it are used.
