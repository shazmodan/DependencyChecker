module Shazmodan.DepCheck.Report

open System
open System.IO

/// A feed a scanned repository names that the user has not trusted; it was not contacted.
type UntrustedFeed =
    { Url: string
      NamedIn: string list
      Unresolved: string list
      /// Why it can never be trusted, or None when the user can trust it.
      Reason: string option
      /// How to trust it, when it can be.
      HowToTrust: string option }

type BuildOptions =
    { Filter: Filtering.FilterOptions
      FailRings: string list }

type FrameworkUsage =
    { Moniker: string
      Display: string
      Entry: RadarEntry option
      Projects: string list }

type PackageUsage =
    { Id: string
      Versions: string list
      Entry: RadarEntry option
      IsTransitive: bool
      Via: string list
      /// For a transitive package: from a restore's assets file, or from the feeds (when any project used them).
      ResolvedFrom: TransitiveSource option
      Projects: string list
      /// Known vulnerabilities of its versions, most severe first. Empty unless they were looked up.
      Advisories: Vulnerabilities.Advisory list }

type SolutionReport =
    { Name: string
      Path: string
      Kind: GroupKind
      Repository: string option
      Frameworks: FrameworkUsage list
      Packages: PackageUsage list
      /// Some transitive packages were resolved from feeds rather than read from a restore.
      UsedFeeds: bool }

/// One package (or framework) across all solutions.
type Summary =
    { Name: string
      Entry: RadarEntry option
      /// version -> solutions using it at that version
      Versions: (string * string list) list
      Solutions: string list
      VersionMismatch: bool
      /// Known vulnerabilities of its versions (packages only), most severe first.
      Advisories: Vulnerabilities.Advisory list }

type Report =
    { Solutions: SolutionReport list
      Packages: Summary list
      Frameworks: Summary list
      Flagged: int
      FailRings: string list
      /// Package rows (per solution) with a known vulnerability; None when vulnerabilities were not looked up.
      Vulnerable: int option
      Warnings: string list
      /// Repositories that were not scanned, and why. Report.build leaves it empty.
      NotScanned: NotScanned list
      /// Package feeds a scanned repository names that the user has not trusted. Report.build leaves it empty.
      UntrustedFeeds: UntrustedFeed list }

let private ci = StringComparer.OrdinalIgnoreCase

let private compareVersions = Versions.order

let private isFailRing (rings: string list) (e: RadarEntry option) =
    match e with
    | Some e -> rings |> List.exists (fun r -> r.Equals(e.Ring, StringComparison.OrdinalIgnoreCase))
    | None -> false

let private commonDir (dirs: string list) : string =
    match dirs with
    | [] -> ""
    | first :: rest ->
        let seps = [| Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar |]
        let common =
            rest
            |> List.fold
                (fun (acc: string[]) (d: string) ->
                    Seq.zip acc (d.Split seps)
                    |> Seq.takeWhile (fun (a, b) -> String.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                    |> Seq.map fst
                    |> Array.ofSeq)
                (first.Split seps)
        let joined = String.Join(string Path.DirectorySeparatorChar, common)
        if joined = "" || joined.EndsWith ":" then joined + string Path.DirectorySeparatorChar else joined

/// Unique display label per solution. Solutions sharing a name are told apart by their folder relative to the
/// common parent, and by file extension when they live in the same folder.
let private labels (solutions: SolutionInfo list) : SolutionInfo -> string =
    let dirOf (s: SolutionInfo) = if s.Kind = Projects then s.Path else Path.GetDirectoryName s.Path
    let common = commonDir (solutions |> List.map dirOf)
    let rel (s: SolutionInfo) =
        let r = if common = "" then dirOf s else Path.GetRelativePath(common, dirOf s)
        if r = "." then "" else r
    let withFolder (name: string) (s: SolutionInfo) =
        match rel s with
        | "" -> name
        | r -> $"{name} ({r})"
    let simple (s: SolutionInfo) =
        if solutions |> List.filter (fun (x: SolutionInfo) -> x.Name = s.Name) |> List.length > 1 then withFolder s.Name s else s.Name
    let counts = solutions |> List.countBy simple |> Map.ofList
    fun (s: SolutionInfo) ->
        let l = simple s
        if counts[l] > 1 then withFolder (Path.GetFileName s.Path) s else l

let build
    (o: BuildOptions)
    (radar: RadarEntry list)
    (map: Map<string, string list>)
    (solutions: SolutionInfo list)
    (warnings: string list)
    : Report =
    // labels are made unique within each repository; the repository itself tells repositories apart
    let labelOf =
        let byRepository = solutions |> List.groupBy (fun s -> s.Repository) |> List.map (fun (r, ss) -> r, labels ss) |> Map.ofList
        fun (s: SolutionInfo) -> byRepository[s.Repository] s

    let solutionReports =
        solutions
        |> List.map (fun s ->
            let projectName (p: ProjectInfo) = Path.GetFileNameWithoutExtension p.Path

            let packages =
                s.Projects
                |> List.collect (fun p -> p.Packages |> List.map (fun pkg -> projectName p, (pkg, p.TransitiveFrom)))
                |> List.map (fun (name, (pkg, from)) -> (name, from), pkg)
                |> List.groupBy (fun (_, pkg) -> pkg.Id.ToLowerInvariant())
                |> List.choose (fun (_, group) ->
                    let id = group |> List.head |> snd |> fun p -> p.Id
                    let entry = Radar.matchPackage radar map id
                    if not (Filtering.keep o.Filter entry.IsSome id) then
                        None
                    else
                        let pkgs = group |> List.map snd
                        let via =
                            pkgs
                            |> List.collect (fun p -> match p.Kind with | Transitive v -> v | Direct -> [])
                            |> List.distinct
                            |> List.sortWith (fun a b -> String.Compare(a, b, StringComparison.OrdinalIgnoreCase))
                        Some
                            { Id = id
                              Versions =
                                pkgs |> List.map (fun p -> p.Version) |> List.filter (fun v -> v <> "") |> List.distinct |> List.sortWith compareVersions
                              Entry = entry
                              IsTransitive = pkgs |> List.forall (fun p -> p.Kind <> Direct)
                              Via = via
                              ResolvedFrom =
                                if pkgs |> List.exists (fun p -> p.Kind = Direct) then
                                    None
                                else
                                    let sources = group |> List.choose (fun ((_, from), _) -> from)
                                    if List.contains FromFeeds sources then Some FromFeeds
                                    elif List.contains FromAssets sources then Some FromAssets
                                    else None
                              Projects = group |> List.map (fst >> fst) |> List.distinct
                              Advisories = [] })
                |> List.sortWith (fun a b -> String.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase))

            let frameworks =
                s.Projects
                |> List.collect (fun p -> p.TargetFrameworks |> List.map (fun t -> projectName p, t))
                |> List.groupBy (fun (_, t) -> t.ToLowerInvariant())
                |> List.map (fun (_, group) ->
                    let m = group |> List.head |> snd
                    { Moniker = m
                      Display = TargetFrameworks.displayName m
                      Entry = Radar.matchFramework radar m
                      Projects = group |> List.map fst |> List.distinct })
                |> List.sortWith (fun a b -> String.Compare(a.Moniker, b.Moniker, StringComparison.OrdinalIgnoreCase))

            { Name = labelOf s
              Path = s.Path
              Kind = s.Kind
              Repository = s.Repository
              Frameworks = frameworks
              Packages = packages
              UsedFeeds = s.Projects |> List.exists (fun p -> p.TransitiveFrom = Some FromFeeds) })

    let summaries (items: (string * string * RadarEntry option * string) list) mismatchApplies =
        // items: name, version, entry, solution
        items
        |> List.groupBy (fun (n, _, _, _) -> n.ToLowerInvariant())
        |> List.map (fun (_, g) ->
            let name, _, entry, _ = List.head g
            let versions =
                g
                |> List.groupBy (fun (_, v, _, _) -> v)
                |> List.sortWith (fun (a, _) (b, _) -> compareVersions a b)
                |> List.map (fun (v, xs) -> v, xs |> List.map (fun (_, _, _, s) -> s) |> List.distinct)
            { Name = name
              Entry = entry
              Versions = versions
              Solutions = g |> List.map (fun (_, _, _, s) -> s) |> List.distinct
              VersionMismatch = mismatchApplies && (versions |> List.map fst |> List.filter (fun v -> v <> "") |> List.length) > 1
              Advisories = [] })
        |> List.sortWith (fun a b -> String.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase))

    // across repositories a solution is named with its repository, so By package shows where each version lives
    let qualified (s: SolutionReport) =
        match s.Repository with
        | Some r -> $"{r}: {s.Name}"
        | None -> s.Name

    let packageItems =
        solutionReports
        |> List.collect (fun s ->
            s.Packages
            |> List.collect (fun p ->
                (if p.Versions.IsEmpty then [ "" ] else p.Versions)
                |> List.map (fun v -> p.Id, v, p.Entry, qualified s)))

    let frameworkItems =
        solutionReports
        |> List.collect (fun s -> s.Frameworks |> List.map (fun f -> f.Display, f.Moniker, f.Entry, qualified s))

    let flagged =
        solutionReports
        |> List.sumBy (fun s ->
            (s.Packages |> List.filter (fun p -> isFailRing o.FailRings p.Entry) |> List.length)
            + (s.Frameworks |> List.filter (fun f -> isFailRing o.FailRings f.Entry) |> List.length))

    { Solutions = solutionReports
      Packages = summaries packageItems true
      Frameworks = summaries frameworkItems false
      Flagged = flagged
      FailRings = o.FailRings
      Vulnerable = None
      Warnings = warnings
      NotScanned = []
      UntrustedFeeds = [] }

/// What a report says where transitive packages were resolved from feeds.
let feedsNote =
    "Transitive packages were resolved from NuGet feeds without a restore; they may differ from a real restore (conditional items and custom MSBuild logic are not evaluated)."

let isFlagged (r: Report) (e: RadarEntry option) = isFailRing r.FailRings e

/// The report with the known vulnerabilities of every package version filled in.
let withVulnerabilities (db: Vulnerabilities.Db) (r: Report) : Report =
    let advisories (id: string) (versions: string list) =
        versions
        |> List.collect (Vulnerabilities.find db id)
        |> List.sortWith (fun a b ->
            match compare b.Severity a.Severity with
            | 0 -> compareVersions a.Version b.Version
            | c -> c)
    let solutions =
        r.Solutions
        |> List.map (fun s ->
            { s with Packages = s.Packages |> List.map (fun p -> { p with Advisories = advisories p.Id p.Versions }) })
    let uncheckable =
        solutions
        |> List.collect (fun s -> s.Packages)
        |> List.collect (fun p -> p.Versions |> List.filter (Vulnerabilities.uncheckable db p.Id) |> List.map (fun v -> $"{p.Id} {v}"))
        |> List.distinct
    { r with
        Solutions = solutions
        Packages = r.Packages |> List.map (fun p -> { p with Advisories = advisories p.Name (List.map fst p.Versions) })
        Warnings =
            r.Warnings
            @ (uncheckable
               |> List.map (fun x -> $"{x} has known vulnerabilities in some versions, but is not a single version, so it was not checked."))
        Vulnerable = Some(solutions |> List.sumBy (fun s -> s.Packages |> List.filter (fun p -> not p.Advisories.IsEmpty) |> List.length)) }

/// Some package has a known vulnerability of at least this severity.
let vulnerableAtLeast (severity: Vulnerabilities.Severity) (r: Report) : bool =
    r.Solutions |> List.exists (fun s -> s.Packages |> List.exists (fun p -> p.Advisories |> List.exists (fun a -> a.Severity >= severity)))
