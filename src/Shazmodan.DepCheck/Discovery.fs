module Shazmodan.DepCheck.Discovery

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

let private sorted (files: string list) =
    files |> List.sortWith (fun a b -> String.Compare(a, b, StringComparison.OrdinalIgnoreCase))

/// A solution file is used as is; a directory is searched recursively. Unreadable folders become warnings.
let findWithWarnings (path: string) : Result<string list * string list, string> =
    if File.Exists path then
        if isSolution path then Ok([ Path.GetFullPath path ], []) else Error $"Not a solution file: {path}"
    elif Directory.Exists path then
        let warnings = ResizeArray<string>()
        let found = walk warnings (Path.GetFullPath path) |> sorted
        if found.IsEmpty then
            Error $"No .sln or .slnx files found under {path}"
        else
            Ok(found, List.ofSeq warnings)
    else
        Error $"Path not found: {path}"

let private isRepoRoot (d: DirectoryInfo) =
    let git = Path.Combine(d.FullName, ".git")
    Directory.Exists git || File.Exists git

let rec private insideRepo (d: DirectoryInfo) =
    not (isNull d) && (isRepoRoot d || insideRepo d.Parent)

/// Solutions directly in the nearest parent folder that has any. Only parents within the same repository count:
/// anywhere else someone else may have put the file there, and --transitive would run its build code.
let private inParents (warnings: ResizeArray<string>) (dir: string) : string list =
    let rec up (child: DirectoryInfo) =
        if isRepoRoot child then
            []
        else
            let here =
                try
                    Directory.GetFiles child.Parent.FullName |> Array.filter isSolution |> List.ofArray |> sorted
                with ex ->
                    warnings.Add $"Could not read {child.Parent.FullName}: {ex.Message}"
                    []
            if here.IsEmpty then up child.Parent else here
    let start = DirectoryInfo(Path.GetFullPath dir)
    if insideRepo start then up start else []

/// Used when no path is given: the folder is searched like any other, then its parents in the repository.
let findFrom (dir: string) : Result<string list * string list, string> =
    let warnings = ResizeArray<string>()
    let below = walk warnings (Path.GetFullPath dir) |> sorted
    let found = if below.IsEmpty then inParents warnings dir else below
    if found.IsEmpty then
        let unread = String.Join("", [ for w in warnings -> "; " + w ])
        Error $"No .sln or .slnx files found in {dir} or its parent folders within a repository{unread}"
    else
        Ok(found, List.ofSeq warnings)

let find (path: string) : Result<string list, string> =
    findWithWarnings path |> Result.map fst
