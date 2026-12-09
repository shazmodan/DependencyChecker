/// Drives Cli.run with fakes for the network, environment and restore.
module Harness

open System
open System.IO
open Shazmodan.DepCheck

type Run = { Code: int; Out: string; Err: string }

type Options =
    { Http: AzureDevOps.Http
      Env: Map<string, string>
      Restore: string -> Result<unit, string>
      CurrentDir: string
      ConfigDirs: string list
      TrustedDirs: string list }

let defaults =
    { Http = fun _ _ _ -> Error(AzureDevOps.Failed "offline")
      Env = Map.empty
      Restore = fun _ -> Error "no restore in tests"
      CurrentDir = Path.GetTempPath()
      ConfigDirs = []
      TrustedDirs = [] }

let runWith (o: Options) (argv: string list) : Run =
    let out = new StringWriter()
    let err = new StringWriter()
    let cache = Path.Combine(Path.GetTempPath(), "depcheck-cache-" + Guid.NewGuid().ToString("N"))
    let env name = Map.tryFind name o.Env
    let code =
        Cli.run (fun _ -> Error "offline") o.Http env o.TrustedDirs o.ConfigDirs cache o.CurrentDir o.Restore false out err (Array.ofList argv)
    { Code = code; Out = out.ToString(); Err = err.ToString() }

let withTempDir (f: string -> unit) =
    let dir = Path.Combine(Path.GetTempPath(), "depcheck-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    try f dir finally Directory.Delete(dir, true)

/// A restore that records the file names it was asked to restore.
let recordingRestore () =
    let calls = Collections.Concurrent.ConcurrentQueue<string>()
    let restore (path: string) : Result<unit, string> =
        calls.Enqueue(Path.GetFileName path)
        Ok()
    restore, (fun () -> calls |> List.ofSeq |> List.sort)

let json (r: Run) = Text.Json.JsonDocument.Parse r.Out
