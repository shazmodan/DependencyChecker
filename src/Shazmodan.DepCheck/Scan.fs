module Shazmodan.DepCheck.Scan

open System
open System.IO
open System.Threading
open Microsoft.VisualStudio.SolutionPersistence.Serializer

let private projectExtensions = [ ".csproj"; ".fsproj"; ".vbproj" ]

/// Project files referenced by a .sln or .slnx, as absolute paths, plus warnings for the ones refused.
/// Absolute, UNC and drive paths are never opened, and neither is anything outside `root`.
let projectFilesIn (root: string) (solutionPath: string) : Result<string list * string list, string> =
    try
        let serializer = SolutionSerializers.GetSerializerByMoniker solutionPath
        if isNull serializer then
            Error $"Unsupported solution format: {solutionPath}"
        else
            let model = serializer.OpenAsync(solutionPath, CancellationToken.None).GetAwaiter().GetResult()
            let dir = Path.GetDirectoryName(Path.GetFullPath solutionPath)
            let warnings = ResizeArray<string>()
            let files =
                model.SolutionProjects
                |> Seq.map (fun p -> p.FilePath)
                // every entry is checked, whatever its type: restore opens them all
                |> Seq.choose (fun raw ->
                    let f = raw.Replace(char 92, Path.DirectorySeparatorChar)
                    if Path.IsPathRooted f then
                        warnings.Add $"Skipped project with an absolute or network path: {raw}"
                        None
                    else
                        let full = Path.GetFullPath(Path.Combine(dir, f))
                        if Safe.isUnder root full then
                            Some full
                        else
                            warnings.Add $"Skipped project outside the scan root ({root}): {raw}"
                            None)
                |> Seq.filter (fun f -> projectExtensions |> List.exists (fun e -> f.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                |> Seq.distinct
                |> List.ofSeq
            Ok(files, List.ofSeq warnings)
    with ex ->
        Error $"Could not read solution {solutionPath}: {ex.Message}"

/// Reads a solution and all its projects. Problems with single projects become warnings.
let solutionIn (root: string) (withTransitive: bool) (solutionPath: string) : Result<SolutionInfo * string list, string> =
    projectFilesIn root solutionPath
    |> Result.map (fun (files, refused) ->
        let warnings = ResizeArray<string>(refused)
        let projects =
            files
            |> List.choose (fun f ->
                match ProjectReader.read f with
                | Error e ->
                    warnings.Add e
                    None
                | Ok p ->
                    warnings.AddRange p.Warnings
                    if withTransitive then
                        match Assets.transitive (Path.GetDirectoryName p.Path) p.Packages with
                        | Ok extra -> Some { p with Packages = p.Packages @ extra }
                        | Error w ->
                            warnings.Add w
                            Some p
                    else
                        Some p)
        { Path = Path.GetFullPath solutionPath
          Name = Path.GetFileNameWithoutExtension solutionPath
          Projects = projects },
        List.ofSeq warnings)

/// Like solutionIn, with the solution's own folder as the scan root.
let solution (withTransitive: bool) (solutionPath: string) =
    solutionIn (Path.GetDirectoryName(Path.GetFullPath solutionPath)) withTransitive solutionPath
