/// The packages that flow into a project through its `<ProjectReference>` items, for one target framework, as NuGet
/// has them: each referenced project's direct packages (not `PrivateAssets="all"`) on the framework NuGet would pick,
/// and so on down its own references (not through a `PrivateAssets="all"` reference). References that leave the scan
/// root are never opened.
module Shazmodan.DepCheck.References

open System
open System.Collections.Generic
open System.IO

/// How deep a chain of project references is followed.
let maxDepth = 32

/// How many referenced project files one project opens.
let maxProjects = 500

/// The referenced projects of `consumer` for `tfm`, and warnings. `read` opens a project; it is only called for
/// paths inside `root`, and at most once per project and framework.
let build
    (read: string -> Result<ProjectInfo, string>)
    (root: string)
    (consumer: ProjectInfo)
    (tfm: string)
    : Resolver.ProjectNode list * string list =
    let warnings = ResizeArray<string>()
    let warn (w: string) =
        if not (warnings.Contains w) then
            warnings.Add w
    let projects = Dictionary<string, Result<ProjectInfo, string>>(StringComparer.Ordinal)
    let mutable capped = false
    let readOnce (path: string) =
        match projects.TryGetValue path with
        | true, r -> r
        | _ when projects.Count >= maxProjects ->
            if not capped then
                warn $"Stopped following project references after {maxProjects} projects; the transitive lists may be incomplete."
                capped <- true
            Error ""
        | _ ->
            let r = read path
            projects[path] <- r
            r
    // a project reached again by another route reuses the node built on the first route (the resolver expands it
    // once anyway); so a cycle warning depends on which route comes first, but what flows does not
    let nodes = Dictionary<string, Resolver.ProjectNode>(StringComparer.Ordinal)
    let rec referencesOf (project: ProjectInfo) (tfm: string) (chain: string list) : Resolver.ProjectNode list =
        project.ProjectReferences
        // a private reference keeps what lies behind it from flowing further than the project that has it
        |> List.filter (fun r -> chain.Length = 1 || not r.PrivateAssets)
        |> List.choose (fun r ->
            try
                if r.Include.Contains("$(", StringComparison.Ordinal) then
                    warn $"{project.Path}: skipped the project reference {r.Include}: it uses a property that could not be resolved."
                    None
                else
                    match Scan.inside root (Path.GetDirectoryName project.Path) r.Include with
                    | Error reason ->
                        warn $"{project.Path}: skipped the project reference {r.Include} {reason}."
                        None
                    | Ok full when chain |> List.exists (fun c -> String.Equals(c, full, StringComparison.OrdinalIgnoreCase)) ->
                        warn $"{project.Path}: the project reference {r.Include} makes a cycle; it is not followed again."
                        None
                    | Ok _ when chain.Length > maxDepth ->
                        warn $"{project.Path}: project references nested deeper than {maxDepth} are not followed."
                        None
                    | Ok full -> nodeOf project full tfm (full :: chain)
            with ex ->
                warn $"{project.Path}: skipped the project reference {r.Include}: {ex.Message}"
                None)
    and nodeOf (referencedBy: ProjectInfo) (full: string) (tfm: string) (chain: string list) =
        match readOnce full with
        | Error "" -> None
        | Error e ->
            warn $"{referencedBy.Path}: {e}"
            None
        | Ok p ->
            match TargetFrameworks.nearest tfm p.TargetFrameworks with
            | None ->
                warn
                    $"{referencedBy.Path}: {Path.GetFileName full} has no target framework compatible with {tfm}; its packages are left out for {tfm}."
                None
            | Some picked ->
                let key = full + "|" + picked
                match nodes.TryGetValue key with
                | true, n -> Some n
                | _ ->
                    let flowing =
                        p.Packages
                        |> List.filter (fun x -> x.Kind = Direct && not (p.PrivatePackages.Contains(x.Id.ToLowerInvariant())))
                        |> List.map (fun x -> x.Id, x.Version)
                    let node: Resolver.ProjectNode =
                        { Key = key
                          Name = Path.GetFileName full
                          Packages = flowing
                          References = referencesOf p picked chain }
                    nodes[key] <- node
                    Some node
    // the consumer starts the chain, so a reference back to it is a cycle
    let result = referencesOf consumer tfm [ consumer.Path ]
    result, List.ofSeq warnings
