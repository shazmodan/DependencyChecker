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
/// direct packages and the referenced projects (by file name, e.g. `Lib.csproj`) that bring it in. All target frameworks are merged; when a package has several versions the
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
                // referenced projects: library id -> project file name
                let projects = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                match doc.RootElement.TryGetProperty "libraries" with
                | true, libs when libs.ValueKind = JsonValueKind.Object ->
                    for lib in libs.EnumerateObject() do
                        let str (name: string) =
                            match lib.Value.TryGetProperty name with
                            | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                            | _ -> None
                        if str "type" = Some "project" then
                            let path = defaultArg (str "path") (fst (split lib.Name))
                            projects[fst (split lib.Name)] <- Path.GetFileName(path.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar))
                | _ -> ()
                // the project's own references to them
                let projectRoots =
                    match doc.RootElement.TryGetProperty "projectFileDependencyGroups" with
                    | true, groups when groups.ValueKind = JsonValueKind.Object ->
                        [ for g in groups.EnumerateObject() do
                              if g.Value.ValueKind = JsonValueKind.Array then
                                  for e in g.Value.EnumerateArray() do
                                      if e.ValueKind = JsonValueKind.String then
                                          let name = e.GetString().Split(' ').[0]
                                          match projects.TryGetValue name with
                                          | true, label -> yield name, label
                                          | _ -> () ]
                        |> List.distinct
                    | _ -> []
                let directIds = direct |> List.map (fun p -> p.Id) |> Set.ofList
                let broughtBy = Dictionary<string, Set<string>>(StringComparer.OrdinalIgnoreCase)
                for start, label in (direct |> List.map (fun d -> d.Id, d.Id)) @ projectRoots do
                    let seen = HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    let stack = Stack<string>()
                    stack.Push start
                    while stack.Count > 0 do
                        match graph.TryGetValue(stack.Pop()) with
                        | true, deps ->
                            for c in deps do
                                if seen.Add c then
                                    // a project further down is walked through, never listed
                                    if not (projects.ContainsKey c) then
                                        let existing = match broughtBy.TryGetValue c with | true, s -> s | _ -> Set.empty
                                        broughtBy[c] <- Set.add label existing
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
