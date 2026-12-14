# Plan: follow project references when resolving transitive packages (#17)

Status: **approved (2026-12-14)**. Two changes made while building it: `Resolver.resolve` keeps its signature and
`Resolver.resolveWith` takes the project references. `ProjectNode` has a `Key` (path and framework), so that a
project reached twice is read and expanded once.
After review: referenced projects reached through a symlink or junction are refused (local sources); a malformed
reference is a warning, never an exception; one project follows at most 500 referenced projects; the consumer starts
the cycle check, so a reference back to it is a cycle.

Branch: `feature/follow-project-references` (from `main`). One PR. A copy of this plan goes to
`docs/plans/17-follow-project-references.md`, like the one for #13.

## Context

depcheck ignores `<ProjectReference>`. With `--transitive`, packages that a project gets through a referenced
project are missing, but `dotnet restore` would include them. Today the report notes this as a known difference
(`Report.feedsNote`, README "Transitive packages"). #17 asks for these references to be read (staying inside the
scan root) and followed the way NuGet does, and for `broughtInBy` to name the project.

## Decisions

| # | Question | Decision |
|---|---|---|
| D1 | What flows | A referenced project's **direct** packages flow into the referencing project as transitive ones, followed by their own dependencies. Not those with `PrivateAssets="all"` (attribute or child element, case-insensitive, as one entry in a `;` list). References are followed recursively (A→B→C). A `ProjectReference` with `PrivateAssets="all"` does not pass on what lies behind it. |
| D2 | Depth | NuGet puts a project reference at the same depth as a direct package. Its packages are one level deeper. So "nearer wins" and "cousins: highest wins" work across packages and projects. A package the project references directly stays `Direct`. |
| D3 | Framework | For each of the consumer's TFMs, pick the referenced project's TFM with NuGet's nearest-framework rule (`FrameworkReducer.GetNearest`). If none is compatible, that reference is not followed for that TFM, with a warning (restore fails it with NU1201). |
| D4 | Where references may point | Same rule as solution entries in `Scan.projectFilesFrom`: rooted, UNC or drive paths, unresolved `$(` and paths outside the scan root are never opened; each one gives a warning. Missing or unreadable project: warning, and the run goes on. Cycles: warning, and the cycle is not followed again. Nesting depth is capped at 32. |
| D5 | `broughtInBy` label | The referenced project's file name, e.g. `Lib.csproj`. The extension shows it is a project, and the JSON shape stays the same. |
| D6 | Reading referenced projects | A referenced project that is not in the group is read through the same `Source.FileSource`, so it works for Azure DevOps too. It is only a source of packages and is **not** added to the report. |
| D7 | Assets path | **In scope:** `Assets.transitive` also starts its walk at the project's project-reference libraries (`"type": "project"` in `targets`), so the same repository gives the same `broughtInBy` with or without `obj/`. Project libraries are traversed but never listed as packages. |
| D8 | Out of scope | Conditional items and custom MSBuild logic (as the issue says). Checking `ProjectReference` paths before `--restore` (the comment at `Cli.fs:339`) is left for a follow-up issue. |

## Changes

1. **`Domain.fs`**: add `type ProjectReference = { Include: string; PrivateAssets: bool }`. `ProjectInfo` gets
   `ProjectReferences: ProjectReference list` and `PrivatePackages: Set<string>` (lower-cased ids with
   `PrivateAssets=all`). Update the ~10 places that build a `ProjectInfo` (`ProjectReader`, `OutputTests`, `ReportTests`,
   `ReviewFixTests`).
2. **`ProjectReader.readFrom`**: read `ProjectReference` items from `roots` with the existing `items`/`resolve`
   helpers, and turn backslashes into the platform separator. Keep `Include` as written (relative). Record
   `PrivateAssets` on `PackageReference`. No paths are opened here.
3. **`Scan.fs`**: take the per-entry rule out of `projectFilesFrom` as
   `Scan.inside (root) (baseDir) (raw) : Result<string, string>`, which gives the full path or the warning. Both
   solution entries and project references use it.
4. **`TargetFrameworks.fs`**: add `nearest (consumer: string) (candidates: string list) : string option`
   (NuGet.Frameworks).
5. **`Resolver.fs`**: add
   `type ProjectNode = { Name: string; Packages: (string * string) list; References: ProjectNode list }`. `resolve`
   gets one more argument, `projects: string -> ProjectNode list` (per TFM). In `resolveFor` the first layer holds the
   direct packages plus the project nodes (depth 0). Expanding a node asks for its packages at depth+1 (asker
   `Lib.csproj`) and puts its child nodes in the next layer. Edges are recorded so that the `broughtInBy` walk starts
   at each direct package **and** each direct project node. Project nodes are keyed apart from package ids and never
   listed. Update the module comment ("no project references").
6. **New `References.fs`** (after `Resolver` in the `.fsproj`): builds
   `build (read: string -> Result<ProjectInfo,string>) (root) (consumer: ProjectInfo) (tfm) : ProjectNode list * string list`.
   It applies D1, D3 and D4 (it uses `Scan.inside` and `TargetFrameworks.nearest`, keeps a visited set and the depth
   cap) and has no I/O of its own.
7. **`Feeds.resolveGroup`**: build a memoised `read` that uses the group's own projects first (their `Direct`
   packages only) and falls back to `ProjectReader.readFrom source`. Pass `References.build … tfm` to
   `Resolver.resolve`, and prefix its warnings with the project path like the others.
8. **`Assets.fs`** (D7): also start the walk at the libraries with `"type": "project"` that the project's
   `projectFileDependencyGroups` lists (a real restore writes `"Lib >= 1.0.0"` there and the library's `path`). Label them with the file name of their `path`, and leave project libraries out of the
   result.
9. **Docs**: in `Report.feedsNote` and the README, remove "project references" from the caveat, and add a sentence
   on how references are followed (inside the scan root only; the `broughtInBy` label). `CLAUDE.md`: add `References`
   to the compile order and a convention line for project references under the scan-root rule.

## Tests (write each one first, `tdd` skill)

- **ProjectReaderTests**: `ProjectReference` Include with a `$(Prop)` is read; `PrivateAssets="all"` on a package
  (attribute and child element) and on a project reference is recorded. The existing "project references are not
  packages" test still passes.
- **ResolverTests** (fake feed, pure):
  - a project node's package and its dependencies show up with `broughtInBy = ["Lib.csproj"]`;
  - a direct package of the same id stays direct;
  - nearer wins over a deeper version of the same id;
  - A→B→C nesting;
  - the TFMs of a multi-target node are handled separately.
- **New ReferencesTests**:
  - nearest TFM is picked (`net8.0` consumer against `netstandard2.0;net6.0` → `net6.0`);
  - an incompatible TFM gives a warning and is not followed;
  - a private package or reference is not passed on;
  - absolute, UNC, `..` outside the root and unresolved `$(` give warnings, and a **recording `read` shows they are
    never opened**;
  - a missing project gives a warning;
  - a cycle A→B→A ends with a warning.
- **FeedResolutionTests** (through `Cli.run`, fake nuget.org):
  - `App` references `Lib`, which is not in the solution. `Lib` references `Contoso.App`, so App's JSON lists
    `Contoso.App` and `Serilog` as transitive, `resolvedFrom: "feeds"`, with `broughtInBy` containing `Lib.csproj`;
  - a reference outside the scan root warns and is not read;
  - the report note no longer mentions project references.
- **AzureDevOpsTests / FeedResolutionTests**: an Azure DevOps repository with App→Lib resolves Lib's packages through
  the remote source.
- **Assets test**: a temp `project.assets.json` with a project library gives the same packages and `broughtInBy` as
  the feed path.

## Verification

- `dotnet build -c Release`, `dotnet test -c Release` and `dotnet test -c Debug`, all through `test-runner`. Single
  new tests are run directly while working.
- Manual run: `dotnet run --project src/Shazmodan.DepCheck -- <a local repo with project references> --transitive --format json`
  (or the new test fixture). Check that `broughtInBy` shows `X.csproj` and that a real `dotnet restore` of the same
  repo lists the same packages.
- Then `reviewer` gets this plan and the list of changed files. `security-reviewer` runs alongside it, because the
  change adds file access (paths from untrusted project files) and parsing.
