/// Works out a project's transitive packages from feed data alone, following NuGet's resolution rules: the lowest
/// applicable version, direct and nearer references win, and of cousins at the same depth the highest wins.
/// It is an approximation of a restore (no project references, no MSBuild evaluation).
module Shazmodan.DepCheck.Resolver

open System
open System.Collections.Generic
open NuGet.Versioning

/// What the resolver needs from the package feeds.
type Feed =
    { Versions: string -> Result<NuGetVersion list, string>
      Groups: string -> NuGetVersion -> Result<Nuspec.Group list, string> }

type Limits = { MaxPackages: int; MaxDepth: int }

let defaultLimits = { MaxPackages = 2000; MaxDepth = 50 }

type Package =
    { Id: string
      Version: string
      BroughtInBy: string list }

type Outcome =
    { Packages: Package list
      Warnings: string list }

let private ci = StringComparer.OrdinalIgnoreCase

let private memo (f: string -> 'b) =
    let cache = Dictionary<string, 'b>(ci)
    fun (key: string) ->
        match cache.TryGetValue key with
        | true, v -> v
        | _ ->
            let v = f key
            cache[key] <- v
            v

/// The packages chosen for one target framework (id -> version, depth) and which ids each chosen package depends on.
let private resolveFor
    (feed: Feed)
    (limits: Limits)
    (tfm: string)
    (roots: (string * VersionRange) list)
    (pins: IDictionary<string, VersionRange>)
    (warn: string -> unit)
    =
    let chosen = Dictionary<string, NuGetVersion * int>(ci)
    let edges = Dictionary<string, HashSet<string>>(ci)
    let pick (id: string) (range: VersionRange) =
        match feed.Versions id with
        | Error e ->
            warn e
            None
        | Ok versions ->
            match range.FindBestMatch versions with
            | null ->
                warn $"No version of {id} on the feeds matches {range.PrettyPrint()}."
                None
            | v -> Some v
    let mutable layer = []
    // the same id may be referenced several times (for example per target framework): the highest version is used
    for id, ranges in roots |> List.groupBy (fun (id, _) -> id.ToLowerInvariant()) |> List.map (fun (_, g) -> fst g.Head, List.map snd g) do
        let distinct = ranges |> List.distinctBy (fun r -> r.ToNormalizedString())
        if distinct.Length > 1 then
            let all = String.Join(", ", distinct |> List.map (fun r -> r.PrettyPrint()))
            warn $"{id} is referenced with several versions ({all}); the highest is used to resolve its dependencies."
        match distinct |> List.choose (pick id) |> List.sortDescending |> List.tryHead with
        | Some v ->
            chosen[id] <- (v, 0)
            layer <- layer @ [ id, v ]
        | None -> ()
    let mutable depth = 0
    let mutable stopped = false
    while not layer.IsEmpty && not stopped do
        if depth >= limits.MaxDepth then
            warn $"Stopped resolving for {tfm} at depth {limits.MaxDepth}; the transitive list is incomplete."
            stopped <- true
        else
            // id -> the ranges asked for at the next depth, with who asked
            let requests = Dictionary<string, ResizeArray<VersionRange * string>>(ci)
            for id, version in layer do
                match feed.Groups id version with
                | Error e -> warn e
                | Ok groups ->
                    for d in Nuspec.dependenciesFor tfm groups do
                        if not (edges.ContainsKey id) then
                            edges[id] <- HashSet<string>(ci)
                        edges[id].Add d.Id |> ignore
                        let asker = $"{id} {version.ToNormalizedString()}"
                        match chosen.TryGetValue d.Id with
                        | true, (current, _) ->
                            // already decided nearer to the project: it wins, even when that is a downgrade
                            if d.Range.HasLowerBound && current < d.Range.MinVersion then
                                warn
                                    $"Package downgrade: {d.Id} {current.ToNormalizedString()} is used, but {asker} asks for {d.Range.PrettyPrint()}."
                        | _ ->
                            if not (requests.ContainsKey d.Id) then
                                requests[d.Id] <- ResizeArray()
                            requests[d.Id].Add((d.Range, asker))
            let mutable next = []
            for kv in requests do
                if not stopped then
                    let id = kv.Key
                    let version =
                        match pins.TryGetValue id with
                        | true, pin -> pick id pin
                        | _ ->
                            // cousins: the highest of the lowest versions that satisfy each range
                            kv.Value
                            |> Seq.choose (fun (range, _) -> pick id range)
                            |> Seq.sortDescending
                            |> Seq.tryHead
                    match version with
                    | None -> ()
                    | Some _ when chosen.Count >= limits.MaxPackages ->
                        warn $"Stopped resolving for {tfm} after {limits.MaxPackages} packages; the transitive list is incomplete."
                        stopped <- true
                    | Some v ->
                        for range, asker in kv.Value do
                            if not (range.Satisfies v) then
                                warn $"Version conflict: {id} {v.ToNormalizedString()} is used, but {asker} asks for {range.PrettyPrint()}."
                        chosen[id] <- (v, depth + 1)
                        next <- next @ [ id, v ]
            layer <- next
            depth <- depth + 1
    chosen, edges

/// Resolves the transitive packages of a project from its direct packages, for each of its target frameworks, and
/// merges them the way `Assets.transitive` does: the highest version of each package, brought in by every direct
/// package whose dependencies lead to it. `pins` are central package versions that pin transitive packages
/// (`CentralPackageTransitivePinningEnabled`).
let resolve (feed: Feed) (limits: Limits) (tfms: string list) (direct: PackageRef list) (pins: Map<string, string>) : Outcome =
    let warnings = ResizeArray<string>()
    let warn (w: string) =
        if not (warnings.Contains w) then
            warnings.Add w
    let feed =
        let versions = memo feed.Versions
        let groups = Dictionary<string, Result<Nuspec.Group list, string>>(ci)
        { Versions = versions
          Groups =
            fun id v ->
                let key = id + "/" + v.ToNormalizedString()
                match groups.TryGetValue key with
                | true, g -> g
                | _ ->
                    let g = feed.Groups id v
                    groups[key] <- g
                    g }
    let range (id: string) (version: string) =
        match VersionRange.TryParse version with
        | true, r when not (String.IsNullOrWhiteSpace version) -> Some r
        | _ ->
            warn $"{id} has no usable version ('{version}'); its dependencies are not resolved."
            None
    let roots = direct |> List.choose (fun p -> range p.Id p.Version |> Option.map (fun r -> p.Id, r))
    let directIds = HashSet<string>(direct |> List.map (fun p -> p.Id), ci)
    let pinRanges = Dictionary<string, VersionRange>(ci)
    for KeyValue(id, version) in pins do
        if not (directIds.Contains id) then
            range id version |> Option.iter (fun r -> pinRanges[id] <- r)
    let versions = Dictionary<string, NuGetVersion>(ci)
    let broughtBy = Dictionary<string, SortedSet<string>>(ci)
    for tfm in tfms do
        let chosen, edges =
            if pinRanges.Count = 0 then
                resolveFor feed limits tfm roots pinRanges warn
            else
                // a pinned package in the graph is promoted to a top-level dependency (as NuGet does): find which
                // pins are in the graph, then resolve again with those as roots
                let first, _ = resolveFor feed limits tfm roots pinRanges ignore
                let promoted =
                    pinRanges |> Seq.filter (fun kv -> first.ContainsKey kv.Key) |> Seq.map (fun kv -> kv.Key, kv.Value) |> List.ofSeq
                resolveFor feed limits tfm (roots @ promoted) pinRanges warn
        for KeyValue(id, (v, _)) in chosen do
            if not (directIds.Contains id) then
                match versions.TryGetValue id with
                | true, existing when existing >= v -> ()
                | _ -> versions[id] <- v
        for rootId in roots |> List.map fst |> List.distinctBy (fun id -> id.ToLowerInvariant()) do
            let seen = HashSet<string>(ci)
            let stack = Stack<string>()
            stack.Push rootId
            while stack.Count > 0 do
                match edges.TryGetValue(stack.Pop()) with
                | true, deps ->
                    for d in deps do
                        if chosen.ContainsKey d && seen.Add d then
                            if not (broughtBy.ContainsKey d) then
                                broughtBy[d] <- SortedSet<string>(StringComparer.Ordinal)
                            broughtBy[d].Add rootId |> ignore
                            stack.Push d
                | _ -> ()
    { Packages =
        versions
        // only what the direct packages lead to (a promoted pin that nothing depends on any more is left out)
        |> Seq.filter (fun kv -> broughtBy.ContainsKey kv.Key)
        |> Seq.map (fun (KeyValue(id, v)) ->
            { Id = id
              Version = v.ToNormalizedString()
              BroughtInBy =
                match broughtBy.TryGetValue id with
                | true, s -> List.ofSeq s
                | _ -> [] })
        |> Seq.sortBy (fun p -> p.Id)
        |> List.ofSeq
      Warnings = List.ofSeq warnings }
