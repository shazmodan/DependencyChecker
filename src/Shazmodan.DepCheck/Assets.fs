module Shazmodan.DepCheck.Assets

open System
open System.Collections.Generic
open System.IO
open System.Text.Json

let private split (lib: string) =
    let i = lib.LastIndexOf '/'
    if i < 0 then lib, "" else lib.Substring(0, i), lib.Substring(i + 1)

let private maxBytes = 100L * 1024L * 1024L

/// Reads obj/project.assets.json next to the project and returns every transitive package, each with the
/// direct packages that bring it in. All target frameworks are merged; when a package has several versions the
/// highest is shown. Returns Error when the file is missing or unreadable.
let transitive (projectDir: string) (direct: PackageRef list) : Result<PackageRef list, string> =
    let file = Path.Combine(projectDir, "obj", "project.assets.json")
    if not (File.Exists file) then
        Error $"No obj/project.assets.json in {projectDir}; run a restore to see transitive packages"
    else
        try
            use doc = JsonDocument.Parse(Safe.readText maxBytes file)
            let graph = Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
            let versions = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            match doc.RootElement.TryGetProperty "targets" with
            | false, _ -> Ok []
            | true, targets ->
                for target in targets.EnumerateObject() do
                    for lib in target.Value.EnumerateObject() do
                        let id, ver = split lib.Name
                        match versions.TryGetValue id with
                        | true, existing when Versions.order existing ver >= 0 -> ()
                        | _ -> versions[id] <- ver
                        if not (graph.ContainsKey id) then graph[id] <- HashSet<string>(StringComparer.OrdinalIgnoreCase)
                        match lib.Value.TryGetProperty "dependencies" with
                        | true, d when d.ValueKind = JsonValueKind.Object ->
                            for dep in d.EnumerateObject() do
                                graph[id].Add dep.Name |> ignore
                        | _ -> ()
                let directIds = direct |> List.map (fun p -> p.Id) |> Set.ofList
                let broughtBy = Dictionary<string, Set<string>>(StringComparer.OrdinalIgnoreCase)
                for d in direct do
                    let seen = HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    let stack = Stack<string>()
                    stack.Push d.Id
                    while stack.Count > 0 do
                        match graph.TryGetValue(stack.Pop()) with
                        | true, deps ->
                            for c in deps do
                                if seen.Add c then
                                    let existing = match broughtBy.TryGetValue c with | true, s -> s | _ -> Set.empty
                                    broughtBy[c] <- Set.add d.Id existing
                                    stack.Push c
                        | _ -> ()
                Ok(
                    broughtBy
                    |> Seq.filter (fun kv -> not (directIds.Contains kv.Key))
                    |> Seq.map (fun kv ->
                        { Id = kv.Key
                          Version = (match versions.TryGetValue kv.Key with | true, v -> v | _ -> "")
                          Kind = Transitive(Set.toList kv.Value) })
                    |> Seq.sortBy (fun p -> p.Id)
                    |> List.ofSeq
                )
        with ex ->
            Error $"Could not read {file}: {ex.Message}"
