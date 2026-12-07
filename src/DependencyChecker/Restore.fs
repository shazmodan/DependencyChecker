/// Runs `dotnet restore` for --transitive. This executes the restored solution's MSBuild code.
module DependencyChecker.Restore

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices

/// True when a project that restore can help with has no obj/project.assets.json.
/// packages.config projects never get one, so they do not count.
let needed (projectFiles: string list) : bool =
    projectFiles
    |> List.exists (fun f ->
        let dir = Path.GetDirectoryName f
        File.Exists f
        && not (File.Exists(Path.Combine(dir, "obj", "project.assets.json")))
        && not (File.Exists(Path.Combine(dir, "packages.config"))))

/// The dotnet host as an absolute path. It is never looked up relative to the current folder, where a scanned
/// repository could have planted its own.
let dotnetPath () : string option =
    let exe = if OperatingSystem.IsWindows() then "dotnet.exe" else "dotnet"
    let ownRoot = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."))
    let onPath =
        match Environment.GetEnvironmentVariable "PATH" with
        | null -> []
        | p -> p.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) |> List.ofArray
    [ yield ownRoot
      yield! Option.toList (Option.ofObj (Environment.GetEnvironmentVariable "DOTNET_ROOT"))
      yield! onPath ]
    |> List.filter Path.IsPathFullyQualified
    |> List.map (fun dir -> Path.Combine(dir, exe))
    |> List.tryFind File.Exists

let private timeout = TimeSpan.FromMinutes 10.0
let private keptLines = 5

let dotnet (solution: string) : Result<unit, string> =
    match dotnetPath () with
    | None -> Error "Could not find the dotnet executable"
    | Some host ->
        try
            let info =
                ProcessStartInfo(
                    host,
                    WorkingDirectory = Path.GetDirectoryName solution,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                )
            for arg in [ "restore"; solution; "--nologo"; "--verbosity"; "quiet"; "-nodeReuse:false" ] do
                info.ArgumentList.Add arg
            let tail = Queue<string>()
            let keep (e: DataReceivedEventArgs) =
                if not (String.IsNullOrWhiteSpace e.Data) then
                    lock tail (fun () ->
                        tail.Enqueue(e.Data.Trim())
                        if tail.Count > keptLines then tail.Dequeue() |> ignore)
            use p = new Process(StartInfo = info)
            p.OutputDataReceived.Add keep
            p.ErrorDataReceived.Add keep
            p.Start() |> ignore
            p.StandardInput.Close()
            p.BeginOutputReadLine()
            p.BeginErrorReadLine()
            if not (p.WaitForExit timeout) then
                p.Kill true
                Error $"dotnet restore of {solution} timed out after {timeout.TotalMinutes} minutes"
            elif p.ExitCode <> 0 then
                let said = lock tail (fun () -> String.Join(" | ", tail))
                Error $"dotnet restore of {solution} failed with exit code {p.ExitCode}: {said}"
            else
                Ok()
        with ex ->
            Error $"Could not run dotnet restore for {solution}: {ex.Message}"
