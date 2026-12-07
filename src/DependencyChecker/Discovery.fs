module DependencyChecker.Discovery

open System
open System.IO

let private skipped =
    set [ "bin"; "obj"; "node_modules"; ".git"; ".vs" ]

let private isSolution (f: string) =
    let e = Path.GetExtension f
    e.Equals(".sln", StringComparison.OrdinalIgnoreCase)
    || e.Equals(".slnx", StringComparison.OrdinalIgnoreCase)

let private skipDir (name: string) =
    skipped.Contains(name.ToLowerInvariant()) || name.StartsWith "."

/// Symlinks and junctions are never followed: they can loop or leave the tree.
let private isLink (dir: string) =
    try
        (DirectoryInfo dir).Attributes.HasFlag FileAttributes.ReparsePoint
    with _ ->
        true

let rec private walk (warnings: ResizeArray<string>) (dir: string) : string list =
    let here =
        try
            Directory.GetFiles dir |> Array.filter isSolution |> List.ofArray
        with ex ->
            warnings.Add $"Could not read {dir}: {ex.Message}"
            []
    let below =
        try
            Directory.GetDirectories dir
            |> Array.filter (fun d -> not (skipDir (Path.GetFileName d)) && not (isLink d))
            |> List.ofArray
            |> List.collect (walk warnings)
        with ex ->
            warnings.Add $"Could not read {dir}: {ex.Message}"
            []
    here @ below

/// A solution file is used as is; a directory is searched recursively. Unreadable folders become warnings.
let findWithWarnings (path: string) : Result<string list * string list, string> =
    if File.Exists path then
        if isSolution path then Ok([ Path.GetFullPath path ], []) else Error $"Not a solution file: {path}"
    elif Directory.Exists path then
        let warnings = ResizeArray<string>()
        let found =
            walk warnings (Path.GetFullPath path)
            |> List.sortWith (fun a b -> String.Compare(a, b, StringComparison.OrdinalIgnoreCase))
        if found.IsEmpty then
            Error $"No .sln or .slnx files found under {path}"
        else
            Ok(found, List.ofSeq warnings)
    else
        Error $"Path not found: {path}"

/// Solutions directly in the nearest parent folder that has any, not looking above a repository root.
let private inParents (dir: string) : string list =
    let isRepoRoot (d: DirectoryInfo) =
        let git = Path.Combine(d.FullName, ".git")
        Directory.Exists git || File.Exists git
    let rec up (child: DirectoryInfo) =
        if isRepoRoot child || isNull child.Parent then
            []
        else
            let here =
                try
                    Directory.GetFiles child.Parent.FullName
                    |> Array.filter isSolution
                    |> Array.sortWith (fun a b -> String.Compare(a, b, StringComparison.OrdinalIgnoreCase))
                    |> List.ofArray
                with _ ->
                    []
            if here.IsEmpty then up child.Parent else here
    up (DirectoryInfo(Path.GetFullPath dir))

/// Used when no path is given: the folder is searched like any other, then its parents.
let findFrom (dir: string) : Result<string list * string list, string> =
    match findWithWarnings dir with
    | Ok found -> Ok found
    | Error _ ->
        match inParents dir with
        | [] -> Error $"No .sln or .slnx files found in {dir} or its parent folders"
        | found -> Ok(found, [])

let find (path: string) : Result<string list, string> =
    findWithWarnings path |> Result.map fst
