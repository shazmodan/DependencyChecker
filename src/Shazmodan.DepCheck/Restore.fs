/// Runs `dotnet restore` for --transitive. This executes the restored solution's MSBuild code.
module Shazmodan.DepCheck.Restore

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text.RegularExpressions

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

/// The message ends up in reports and logs, and restore output can quote feed URLs with credentials in them.
/// Only the error codes are taken from it.
let failure (solution: string) (exitCode: int) (output: string seq) : string =
    let codes =
        output
        |> Seq.collect (fun line -> Regex.Matches(line, @"\b(NU|MSB|NETSDK)\d{4}\b") |> Seq.map (fun m -> m.Value))
        |> Seq.distinct
        |> String.concat ", "
    let found = if codes = "" then "" else $" ({codes})"
    $"dotnet restore of {solution} failed with exit code {exitCode}{found}; run it yourself to see why"

/// Environment variables restore never gets: the scanned code's build logic runs there and could read them.
let withheld = [ "DEPCHECK_ADO_TOKEN"; "SYSTEM_ACCESSTOKEN" ]

/// How `dotnet restore` is started for a solution or project file.
let startInfo (host: string) (solution: string) : ProcessStartInfo =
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
    for name in withheld do
        // the environment is case-insensitive on Windows only, so remove every spelling
        for key in info.Environment.Keys |> Seq.filter (fun k -> k.Equals(name, StringComparison.OrdinalIgnoreCase)) |> List.ofSeq do
            info.Environment.Remove key |> ignore
    info

let dotnet (solution: string) : Result<unit, string> =
    match dotnetPath () with
    | None -> Error "Could not find the dotnet executable"
    | Some host ->
        try
            let info = startInfo host solution
            let output = ConcurrentQueue<string>()
            let keep (e: DataReceivedEventArgs) =
                // only lines that can hold an error code, and a bounded number of them
                if not (isNull e.Data) && output.Count < 1000 && e.Data.Contains("error", StringComparison.OrdinalIgnoreCase) then
                    output.Enqueue e.Data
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
                Error(failure solution p.ExitCode output)
            else
                Ok()
        with ex ->
            Error $"Could not run dotnet restore for {solution}: {ex.Message}"
