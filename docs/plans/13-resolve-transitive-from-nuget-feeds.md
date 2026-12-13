# Plan: resolve transitive packages from NuGet feeds (#13)

Status: **decisions made (2026-12-13), ready to implement**. Branch: `feature/resolve-transitive-from-nuget-feeds`.
Ships as **one PR**.

## Goal

`--transitive` should list transitive packages without running anything from the scanned repository, and it should
work for Azure DevOps repositories. Today it reads `obj/project.assets.json` (`Assets.transitive`) and runs
`dotnet restore` (`Restore.fs`) when that file is missing. Remote sources skip it (`Cli.fs:259-261`,
`Scan.fs:69`).

The new path starts from what depcheck already reads: each project's direct packages (with Central Package
Management already applied in `ProjectReader.fs:144-170`) and its target frameworks. It then fetches each package's
`.nuspec` from NuGet V3 feeds and resolves the graph with NuGet's rules.

## Decisions

| # | Question from the issue | Recommendation |
|---|---|---|
| D1 | Resolver | **Write our own graph walk**, using only `NuGet.Versioning` (version ranges, floating versions, comparison) and `NuGet.Frameworks` (choosing the nearest dependency group for a TFM). Both are small, have no dependencies outside NuGet, and are the official implementations of the parts that are hard to get right. Leave out `NuGet.Protocol`/`NuGet.Commands`: they bring their own HTTP stack and credential handling, which would get round our injected HTTP (tests could then touch the network) and our rule that tokens go only to one exact host. `RestoreCommand` would also download and extract every `.nupkg`. |
| D2 | Which feeds | **The scanned repository's own `nuget.config`, as restore would read it.** For each project, look for `nuget.config` files (any casing) from the project's folder up to the scan root (for Azure DevOps: the repository root), nearest first, and merge their `<packageSources>` the way NuGet does (`<clear/>`, `<add>`, `<remove>`; a nearer file wins for the same key). With no `nuget.config` (or after a `<clear/>` with nothing added), use nuget.org. A repeatable `--feed <url>` adds a feed for one run, after the repository's feeds. **A feed is only queried when the user has trusted it (D11).** Never usable, so always reported as untrusted: http feeds, local-folder or UNC feeds (they would open paths outside the scan root), and URLs that contain `%VAR%` (environment variables are never expanded). `<packageSourceCredentials>` and `<apikeys>` are never read. A `nuget.config` above the scan root, and the machine-wide `%APPDATA%\NuGet\NuGet.Config`, are not read. All XML goes through `Safe.loadXml`. |
| D3 | Auth | The same token as #12 (`DEPCHECK_ADO_TOKEN` / `SYSTEM_ACCESSTOKEN`). **Feeds can come from the repository, but trust and the token cannot.** The token is only ever sent to a trusted feed (D11), and only when its scheme, host and port exactly match (a) an Azure DevOps target being scanned in this run, or (b) a trusted feed entry with `"sendToken": true`. nuget.org never gets it. The same check applies to every redirect. Move `AzureDevOps.mayReceiveToken` into a shared place (`Safe` or a new `Http` module) so both use one check. A trusted feed that answers 401/403 without a token produces a warning that shows how to add `"sendToken": true`. |
| D4 | URLs from responses | A feed's service index (`index.json`) names its `PackageBaseAddress/3.0.0` URL. That URL is accepted only when it has the same scheme, host and port as the feed; otherwise the feed is reported and skipped. (nuget.org uses `api.nuget.org` for both, and on-prem Azure Artifacts uses its own host.) Package URLs are built from that base, the lowercased id and the normalised version, never taken from other response fields. |
| D5 | Which source wins | Honour `<packageSourceMapping>` from the same merged `nuget.config`, with NuGet's rules (the longest matching pattern wins; an id that matches no pattern is not resolved and gets a warning, as NuGet fails it with NU1100). An id that the mapping sends only to untrusted feeds is not resolved; it is listed under that feed in the untrusted-feed report (D11). Without any mapping, trusted feeds are tried in order and the first one that has the id wins; untrusted feeds are skipped, and the project's transitive list is marked as possibly incomplete (an internal package could otherwise be "found" under the same id on nuget.org). When there is more than one feed and no mapping, and an id is found on a later feed too, add a warning that suggests a mapping (dependency-confusion hint). |
| D6 | Central Package Management | Direct versions already use `Directory.Packages.props`. Add transitive pinning: when `CentralPackageTransitivePinningEnabled` is true, a `PackageVersion` for a transitive id acts as a floor/pin in the walk the way NuGet does (it is promoted to a top-level dependency). This needs `ProjectInfo` to carry the central versions and the pinning flag. |
| D7 | Restore | **`--transitive` no longer restores by default.** For a local project: use `obj/project.assets.json` when it is there (exact), otherwise resolve from feeds. Remote: always resolve from feeds. Add `--restore` as the opt-in to get the old behaviour. Keep `--no-restore` as an accepted flag that changes nothing (say so in its usage text) so existing pipelines don't break. |
| D8 | Caching / offline | Cache under the existing cache folder (`%LOCALAPPDATA%\depcheck`, passed into `Cli.run`): `nuget/<feed-hash>/<id>/<version>.nuspec`, kept forever (a published version doesn't change), and `nuget/<feed-hash>/<id>/index.json` (the version list), kept for 24 hours. When a fetch fails, an older cached copy is used with a warning, like `Radar.load` does. A separate `--offline` flag is left for a later PR. |
| D9 | Accuracy in the report | Every transitive package records how it was found: `assets` or `feeds`. JSON gets `"resolvedFrom": "assets" \| "feeds"`. Terminal and HTML show one note per solution that used feeds: "Transitive packages resolved from NuGet feeds without a restore; they may differ from a real restore (project references, conditional items and custom MSBuild logic are not evaluated)." |
| D10 | Project references | depcheck doesn't read `ProjectReference` today, so packages that come in through a referenced project are missed (restore would include them). **Out of scope for this PR**; tracked in #17, and named in the report note (D9). |
| D11 | Trusted and untrusted feeds | **The user sanctions feeds; the scanned repository only names them.** Trusted feeds are: nuget.org (`https://api.nuget.org/v3/index.json`, trusted by default; `"trustNuGetOrg": false` turns that off), feeds on an Azure DevOps server being scanned in this run (you named that server yourself; `--no-trust-server-feeds` turns this off), feeds given with `--feed`, and feeds listed in the user-profile `depcheck.json` as `"trustedFeeds": [{ "url": "https://pkgs.contoso.local/_packaging/Main/nuget/v3/index.json", "sendToken": true }]`. Matching is on the normalised URL (scheme, host and port compared case-insensitively, path compared ordinally, trailing slash ignored); a URL ending in `/*` trusts every feed under that path, for example all Azure Artifacts feeds of one collection. `trustedFeeds` in the current folder's `depcheck.json` is honoured only under the existing trust rule in `Cli.readConfig` (never when it is in or around the scanned tree). **An untrusted feed is never contacted**, not even anonymously, so a repository can't make depcheck call an internal host either. Instead, every report format gets an "Untrusted package feeds" section, one entry per feed: the URL (user info such as `user:pass@` removed before printing), the `nuget.config` files that name it (with the repository for Azure DevOps), the packages that could not be resolved because of it, and an example of how to trust it, with the real path of the user's `depcheck.json` filled in. See the example below. For an http, local-folder, UNC or `%VAR%` feed, the entry says why it can't be trusted instead of giving the example. |

### Example: untrusted feed in the terminal report

```text
Untrusted package feeds (not queried)
  https://pkgs.example.net/nuget/v3/index.json
    named in: src/nuget.config (Contoso/Shop/shop-api)
    not resolved: Example.Logging, Example.Http
    To trust it, add it to C:\Users\you\AppData\Roaming\depcheck\depcheck.json:
      "trustedFeeds": [
        { "url": "https://pkgs.example.net/nuget/v3/index.json" }
      ]
    Add "sendToken": true if the feed needs the Azure DevOps token.
```

JSON gets `"untrustedFeeds": [{ "url", "namedIn": [...], "unresolved": [...], "trustable": true, "howToTrust": "..." }]`.
HTML shows the same section, every value encoded. If `trustedFeeds` already exists in the file, the example still
shows a single entry to add to it; the text says "add this entry to `trustedFeeds`" in that case.

## Resolver rules (D1)

Per project and per target framework, then merged across frameworks the way `Assets.transitive` does now (highest
version shown, `broughtInBy` = the direct packages whose subgraph has it):

1. Direct references are roots. Their versions are ranges (`1.2.3` means `>= 1.2.3`; `[1,2)`, `1.*` are possible).
2. For each node, pick the **lowest version that satisfies the range** from the feed's version list (floating: the
   highest that matches the float). Prerelease versions only when the range allows them.
3. Read that version's `.nuspec`; choose the dependency `<group>` with `FrameworkReducer.GetNearest` for the
   project's TFM (a group without `targetFramework` is the fallback). Dependencies with `exclude` assets are
   kept, since restore still brings them in.
4. **Direct wins** (a direct reference beats any transitive range for the same id) and **nearest wins** (the
   dependency nearest to the root decides the version). For cousin dependencies at the same depth, take the highest
   of the lowest versions that satisfy each range.
5. Downgrades (a nearer reference with a lower version than a farther one wants) are kept as NuGet does, with a
   warning like NU1605.
6. Limits so a hostile or broken feed can't run away: at most 2,000 packages per project graph, depth 50, `.nuspec`
   and `index.json` capped at 1 MB each, at most 5,000 HTTP requests per run. Hitting a limit stops that project
   with a warning, not the whole run.

Accuracy test: run the resolver against fake feeds built from the packages in
`TestData/Transitive/App/obj/project.assets.json`, and check it produces the same list `Assets.transitive` gives.

## Changes, by file

New modules, placed after `Restore` and before `Radar` in the `.fsproj` so `Scan` stays unchanged and resolution is
a pass over the scanned `ProjectInfo`s in `Cli.run` (it needs each group's `FileSource` and scan root, which `Cli`
already has for both local and remote groups):

- `src/Shazmodan.DepCheck/NuGetConfig.fs`: find and merge `nuget.config` files through a `Source.FileSource`
  (so it works for the disk and for Azure DevOps repositories), from the project folder up to the scan root. Returns
  feeds (with the files that name them), package source mapping, and the entries that can never be trusted (D2, D5).
  Pure apart from the `FileSource`.
- `src/Shazmodan.DepCheck/FeedTrust.fs`: URL normalisation, matching against the trusted list (exact and `/*`),
  removing user info for display, and building the "how to trust it" text (D11). Pure.
- `src/Shazmodan.DepCheck/Nuspec.fs`: parse a `.nuspec` through `Safe.loadXml` into dependency groups
  (`targetFramework` → list of `id` + range). Pure.
- `src/Shazmodan.DepCheck/Resolver.fs`: the walk above, as a pure function over an injected
  `getVersions: id -> Result<NuGetVersion list>` and `getDependencies: id -> version -> tfm -> Result<(id * VersionRange) list>`.
- `src/Shazmodan.DepCheck/Feeds.fs`: service index, version list, `.nuspec` download, source mapping, token rule,
  size caps, cache. Refuses any request to a feed that `FeedTrust` did not accept, as a second line of defence. Takes the same kind of injected HTTP function as `AzureDevOps.Http`.

Existing files:

- `Domain.fs`: `PackageKind.Transitive` gains where it came from (`Assets | Feeds`); `ProjectInfo` gains
  `CentralVersions` and `TransitivePinning`.
- `ProjectReader.fs`: fill those two fields.
- `Assets.fs`: tag results as `Assets`.
- `AzureDevOps.fs`: move `mayReceiveToken` to the shared place (D3).
- `Cli.fs`: `--feed`, `--restore`, `--no-restore` as a no-op, `--no-trust-server-feeds`; `trustedFeeds` and `trustNuGetOrg` in `Config`
  (under the existing trust rule); collect untrusted feeds across all groups for the report;
  run feed resolution for projects without assets data and for remote groups; remove the "not supported for Azure
  DevOps" warning. `Cli.run` gets a feed HTTP parameter (or reuses `adoHttp` if its signature fits).
- `Program.fs`: pass the real HTTP function and the user-profile `depcheck.json` path (for the example text).
- `Report.fs`, `Output/Terminal.fs`, `Output/Json.fs`, `Output/Html.fs`: `resolvedFrom`, the accuracy note and the
  "Untrusted package feeds" section (terminal text through `Safe.clean`; HTML encodes every value and stays
  self-contained).
- `Shazmodan.DepCheck.fsproj`: add `NuGet.Versioning` and `NuGet.Frameworks` (pinned versions).
- `README.md`: rewrite "Transitive packages and restore": which `nuget.config` files are read and what is skipped,
  trusted and untrusted feeds, `trustedFeeds` (with `sendToken` and `/*`), `trustNuGetOrg`, `--feed`, `--restore`,
  the cache, and the Azure DevOps note. `CLAUDE.md`: compile order and the feed rules (feeds may be named by the
  repository but are queried only when trusted by the user; untrusted feeds are never contacted; the token goes only
  to trusted feeds on a scanned Azure DevOps host or marked `sendToken`).

## Tests (written first, per the tdd skill)

New `tests/Shazmodan.DepCheck.Tests/` files, all offline with fake feeds (in-memory HTTP returning fixture
`index.json` and `.nuspec` text):

- `NuGetConfigTests`: nearest file wins; `<clear/>`, `<add>`, `<remove>`; case-insensitive file name; no file means
  nuget.org; files above the scan root ignored; http, local-folder, UNC and `%VAR%` feeds skipped with warnings;
  credentials sections not read; source mapping parsed; works over an Azure DevOps `FileSource`; DTD refused.
- `FeedTrustTests`: exact match; `/*` prefix match, and that `/*` doesn't match a sibling path such as `/Main2`;
  host case ignored, path case kept; trailing slash ignored; another port or scheme doesn't match; user info removed
  for display; the example text contains the real config path and a `trustedFeeds` entry that parses as JSON; http,
  local and `%VAR%` feeds are never trustable.
- `NuspecTests`: groups, fallback group, missing ranges, DTD refused, size cap.
- `ResolverTests`: lowest applicable version; floating and prerelease ranges; direct wins; nearest wins; cousins;
  framework-specific groups (net8.0 vs netstandard2.0 picks different deps); cycles end; limits stop with a warning;
  CPM transitive pinning; result equals `Assets.transitive` on the `Transitive` fixture.
- `FeedsTests`: an untrusted feed gets no request at all (the fake HTTP records zero calls to it); token sent to
  trusted feeds on the scanned Azure DevOps host and to entries with `sendToken`, and nowhere else: not to nuget.org,
  not to a trusted feed without `sendToken`, not to the same host on another port or scheme, not after a redirect to
  another host; 401 without a token gives the `sendToken` hint; `PackageBaseAddress` on another host is refused; http feeds refused; source mapping
  (longest pattern wins, mapped id never taken from another feed); duplicate-id warning without a mapping; cache hit
  avoids HTTP; stale cache used on failure with a warning.
- `CliTests` / `AzureDevOpsTests` / `ConfigTrustTests` additions: `--transitive` on a project without assets data
  resolves from feeds and calls `restore` zero times; `--restore` restores as before; `--no-restore` still accepted;
  Azure DevOps scan with `--transitive` lists transitive packages, using the repository's `nuget.config`; with
  `--no-trust-server-feeds` a feed on the scanned server is reported as untrusted and gets no request, unless it is in
  `trustedFeeds`; untrusted feeds never change the exit code, with or without `--fail-on-hold`;
  `trustedFeeds` in an untrusted current-folder `depcheck.json` is ignored; a repository `nuget.config` naming an
  unknown feed produces the "Untrusted package feeds" section in terminal, JSON and HTML, with the files that name it,
  the unresolved packages and the example; the same feed in `trustedFeeds` is queried and not reported; a feed name
  or URL with ESC characters or HTML in it is cleaned in the terminal and encoded in HTML; JSON has `resolvedFrom`;
  terminal/HTML show the accuracy note.

Existing restore tests that expect restore to run by default will need `--restore` added. That changes what they
call, not what they check; I'll list each one for you before changing it.

## Acceptance criteria

1. `depcheck --transitive <local path>` never runs `dotnet` unless `--restore` is given.
2. `depcheck --transitive <Azure DevOps URL>` lists transitive packages.
3. On the `Transitive` fixture, feed resolution gives the same packages, versions and `broughtInBy` as the assets file.
4. Feeds and source mapping come from the scanned repository's `nuget.config` files (inside the scan root) and
   `--feed`; only trusted feeds (D11) are ever contacted.
5. Untrusted feeds never fail the run. Every untrusted feed is listed in every report format with where it was named, what it left unresolved and a
   working example of how to trust it (or why it can't be trusted).
6. The token reaches only trusted feeds on a scanned Azure DevOps host or marked `sendToken` (exact scheme, host and
   port), over https, redirects included. Nothing in the scanned repository can make a feed trusted or add a token
   host.
7. Every report format shows whether transitive data came from assets or feeds, with the accuracy note.
8. `dotnet build -c Release`, `dotnet test -c Release` and `dotnet test -c Debug` pass, warnings as errors.
9. `reviewer` and `security-reviewer` (network, tokens, parsing, new dependencies) find nothing left open.

## Order of work (one PR)

1. `Nuspec` + `Resolver` + the two NuGet packages (pure, no wiring).
2. `NuGetConfig` + `FeedTrust` + `Feeds` (config files, trust, HTTP, auth, mapping, cache).
3. Wiring in `Cli`, report formats, flags, docs.

All three go in one PR.

## Decisions log (2026-12-13)

- **D2:** feeds and source mapping come from the scanned repository's `nuget.config`; trust and the token never do.
  The machine-wide `%APPDATA%\NuGet\NuGet.Config` is not read (pass such feeds with `--feed`).
- **D7:** yes. `--transitive` stops restoring by default; `--restore` opts in; `--no-restore` stays accepted and does
  nothing.
- **D8:** caching now; `--offline` later.
- **D10:** project references are tracked separately in #17.
- **D11:** untrusted feeds are reported, never contacted, and **never fail the run** (no exit-code change, not even
  with `--fail-on-hold`). Feeds on a scanned Azure DevOps server are trusted automatically; `--no-trust-server-feeds`
  turns that off for the run, so those feeds then need a `trustedFeeds` entry like any other.
- One PR.
- **Security review (S5):** `trustedFeeds` and `trustNuGetOrg` are honoured only from the user-profile
  `depcheck.json`, never from the current folder's one (stricter than D11's "existing trust rule"), so no file outside
  the profile can make a feed trusted or give it the token.
- **Code review:** `--feed` feeds are tried for every package, after the feeds the package source mapping picks (so
  they still work when nuget.config has a mapping). A pinned transitive package found in the graph is promoted to a
  top-level dependency and walked from there. A direct package referenced with several versions resolves from the
  highest, with a warning.
