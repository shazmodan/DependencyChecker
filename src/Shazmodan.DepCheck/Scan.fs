module Shazmodan.DepCheck.Scan

open System
open System.IO
open System.Threading
open Microsoft.VisualStudio.SolutionPersistence
open Microsoft.VisualStudio.SolutionPersistence.Model
open Microsoft.VisualStudio.SolutionPersistence.Serializer
open Shazmodan.DepCheck.Source

let private solutionLimit = 5L * 1024L * 1024L

/// The solution model, read from the source's bytes so that nothing is opened behind its back.
let private openSolution (source: FileSource) (solutionPath: string) : SolutionModel option =
    let open' (s: ISolutionSingleFileSerializer<'T>) =
        use stream = new MemoryStream(source.Read solutionLimit solutionPath)
        Some(s.OpenAsync(stream, CancellationToken.None).GetAwaiter().GetResult())
    match Path.GetExtension(solutionPath).ToLowerInvariant() with
    | ".sln" -> open' SolutionSerializers.SlnFileV12
    | ".slnx" -> open' SolutionSerializers.SlnXml
    | _ -> None

/// A project path as written in a solution or a project, made absolute against `baseDir`. Error with the reason when
/// it is absolute, a network or drive path (on any OS), or outside `root`; such a path is never opened.
let inside (root: string) (baseDir: string) (raw: string) : Result<string, string> =
    let f = raw.Replace(char 92, Path.DirectorySeparatorChar)
    if Path.IsPathRooted f || (raw.Length >= 2 && raw[1] = ':') then
        Error "with an absolute or network path"
    else
        match (try Some(Path.GetFullPath(Path.Combine(baseDir, f))) with _ -> None) with
        | None -> Error "with an invalid path"
        | Some full when Safe.isUnder root full -> Ok full
        | Some _ -> Error $"outside the scan root ({root})"

/// Project files referenced by a .sln or .slnx, as absolute paths, plus warnings for the ones refused.
/// Absolute, UNC and drive paths are never opened, and neither is anything outside `root`.
let projectFilesFrom (source: FileSource) (root: string) (solutionPath: string) : Result<string list * string list, string> =
    try
        match openSolution source solutionPath with
        | None -> Error $"Unsupported solution format: {solutionPath}"
        | Some model ->
            let dir = Path.GetDirectoryName(Path.GetFullPath solutionPath)
            let warnings = ResizeArray<string>()
            let files =
                model.SolutionProjects
                |> Seq.map (fun p -> p.FilePath)
                // every entry is checked, whatever its type: restore opens them all
                |> Seq.choose (fun raw ->
                    match inside root dir raw with
                    | Ok full -> Some full
                    | Error reason ->
                        warnings.Add $"Skipped project {reason}: {raw}"
                        None)
                |> Seq.filter Discovery.isProject
                |> Seq.distinct
                |> List.ofSeq
            Ok(files, List.ofSeq warnings)
    with ex ->
        Error $"Could not read solution {solutionPath}: {ex.Message}"

let projectFilesIn (root: string) (solutionPath: string) = projectFilesFrom disk root solutionPath

/// Reads projects; problems with single projects become warnings. Transitive packages need a local source.
let private readProjects (source: FileSource) (withTransitive: bool) (files: string list) =
    let warnings = ResizeArray<string>()
    let projects =
        files
        |> List.choose (fun f ->
            match ProjectReader.readFrom source f with
            | Error e ->
                warnings.Add e
                None
            | Ok p ->
                warnings.AddRange p.Warnings
                let dir = Path.GetDirectoryName p.Path
                // without an assets file the project is left for the feeds (TransitiveFrom = None)
                if withTransitive && source.IsLocal && File.Exists(Path.Combine(dir, "obj", "project.assets.json")) then
                    match Assets.transitive dir p.Packages with
                    | Ok extra -> Some { p with Packages = p.Packages @ extra; TransitiveFrom = Some FromAssets }
                    | Error w ->
                        warnings.Add w
                        Some p
                else
                    Some p)
    projects, warnings

/// Reads a solution and all its projects. Problems with single projects become warnings.
let solutionFrom (source: FileSource) (root: string) (withTransitive: bool) (solutionPath: string) : Result<SolutionInfo * string list, string> =
    projectFilesFrom source root solutionPath
    |> Result.map (fun (files, refused) ->
        let projects, warnings = readProjects source withTransitive files
        { Path = Path.GetFullPath solutionPath
          Name = Path.GetFileNameWithoutExtension solutionPath
          Projects = projects
          Kind = Solution
          Repository = None },
        refused @ List.ofSeq warnings)

let solutionIn (root: string) (withTransitive: bool) (solutionPath: string) =
    solutionFrom disk root withTransitive solutionPath

/// Like solutionIn, with the solution's own folder as the scan root.
let solution (withTransitive: bool) (solutionPath: string) =
    solutionIn (Path.GetDirectoryName(Path.GetFullPath solutionPath)) withTransitive solutionPath

/// The project files of a root without any solution, as one group named `<name> (no solution)`.
let projectsFrom (source: FileSource) (root: string) (name: string) (withTransitive: bool) (files: string list) : SolutionInfo * string list =
    let inside = files |> List.filter (Safe.isUnder root)
    let projects, warnings = readProjects source withTransitive inside
    { Path = Path.GetFullPath root
      Name = $"{name} (no solution)"
      Projects = projects
      Kind = Projects
      Repository = None },
    List.ofSeq warnings
