module Shazmodan.DepCheck.Discovery

open System
open System.IO
open Shazmodan.DepCheck.Source

let private skipped =
    set [ "bin"; "obj"; "node_modules"; ".git"; ".vs" ]

let private hasExtension (exts: string list) (f: string) =
    let e = Path.GetExtension f
    exts |> List.exists (fun x -> e.Equals(x, StringComparison.OrdinalIgnoreCase))

let isSolution = hasExtension [ ".sln"; ".slnx" ]

let isProject = hasExtension [ ".csproj"; ".fsproj"; ".vbproj" ]

let isSkippedFolder (name: string) =
    skipped.Contains(name.ToLowerInvariant()) || name.StartsWith "."

/// What a scan root holds: its solutions, or when it has none at all, its project files.
type Found =
    | Solutions of string list
    | Projects of root: string * files: string list

/// Every solution and project file below `dir`, skipping build output, tool folders and dot-folders.
let rec private walk (source: FileSource) (warnings: ResizeArray<string>) (dir: string) : string list =
    let here =
        try
            source.FilesIn dir |> List.filter (fun f -> isSolution f || isProject f)
        with ex ->
            warnings.Add $"Could not read {dir}: {ex.Message}"
            []
    let below =
        try
            source.FoldersIn dir
            |> List.filter (fun d -> not (isSkippedFolder (Path.GetFileName d)))
            |> List.collect (walk source warnings)
        with ex ->
            warnings.Add $"Could not read {dir}: {ex.Message}"
            []
    here @ below

let private sorted (files: string list) =
    files |> List.sortWith (fun a b -> String.Compare(a, b, StringComparison.OrdinalIgnoreCase))

/// Solutions win; only a root without any solution is read project by project.
let private classify (root: string) (files: string list) : Found option =
    match files |> List.filter isSolution, files |> List.filter isProject with
    | [], [] -> None
    | [], projects -> Some(Projects(root, sorted projects))
    | solutions, _ -> Some(Solutions(sorted solutions))

/// A solution file is used as is; a directory is searched recursively. Unreadable folders become warnings.
let discover (source: FileSource) (path: string) : Result<Found * string list, string> =
    let full = Path.GetFullPath path
    if source.FileExists full then
        if isSolution full then Ok(Solutions [ full ], []) else Error $"Not a solution file: {path}"
    elif source.DirectoryExists full then
        let warnings = ResizeArray<string>()
        match classify full (walk source warnings full) with
        | Some found -> Ok(found, List.ofSeq warnings)
        | None -> Error $"No .sln, .slnx or project files found under {path}"
    else
        Error $"Path not found: {path}"

/// Solutions only, from the disk.
let findWithWarnings (path: string) : Result<string list * string list, string> =
    match discover disk path with
    | Ok(Solutions s, w) -> Ok(s, w)
    | Ok(Projects _, _) -> Error $"No .sln or .slnx files found under {path}"
    | Error e -> Error e

let private isRepoRoot (d: DirectoryInfo) =
    let git = Path.Combine(d.FullName, ".git")
    Directory.Exists git || File.Exists git

let rec private insideRepo (d: DirectoryInfo) =
    not (isNull d) && (isRepoRoot d || insideRepo d.Parent)

/// Files matching `keep` directly in the nearest parent folder that has any. Only parents within the same repository
/// count: anywhere else someone else may have put the file there, and --transitive would run its build code.
let private inParents (keep: string -> bool) (warnings: ResizeArray<string>) (dir: string) : string list =
    let rec up (child: DirectoryInfo) =
        if isRepoRoot child then
            []
        else
            let here =
                try
                    Directory.GetFiles child.Parent.FullName |> Array.filter keep |> List.ofArray |> sorted
                with ex ->
                    warnings.Add $"Could not read {child.Parent.FullName}: {ex.Message}"
                    []
            if here.IsEmpty then up child.Parent else here
    let start = DirectoryInfo(Path.GetFullPath dir)
    if insideRepo start then up start else []

/// Used when no path is given: the folder is searched like any other, then its parents in the repository, first for
/// solutions, then for project files.
let discoverFrom (dir: string) : Result<Found * string list, string> =
    let warnings = ResizeArray<string>()
    let full = Path.GetFullPath dir
    let below = walk disk warnings full
    let found =
        if below |> List.exists isSolution then
            classify full below
        else
            match inParents isSolution warnings dir with
            | [] when not below.IsEmpty -> classify full below
            | [] ->
                match inParents isProject warnings dir with
                | [] -> None
                | projects -> Some(Projects(Path.GetDirectoryName projects.Head, projects))
            | solutions -> Some(Solutions solutions)
    match found with
    | Some f -> Ok(f, List.ofSeq warnings)
    | None ->
        let unread = String.Join("", [ for w in warnings -> "; " + w ])
        Error $"No .sln, .slnx or project files found in {dir} or its parent folders within a repository{unread}"

/// Solutions only; see discoverFrom.
let findFrom (dir: string) : Result<string list * string list, string> =
    match discoverFrom dir with
    | Ok(Solutions s, w) -> Ok(s, w)
    | Ok(Projects _, _) -> Error $"No .sln or .slnx files found in {dir} or its parent folders within a repository"
    | Error e -> Error e

let find (path: string) : Result<string list, string> =
    findWithWarnings path |> Result.map fst
