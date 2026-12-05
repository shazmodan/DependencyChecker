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

let find (path: string) : Result<string list, string> =
    findWithWarnings path |> Result.map fst
