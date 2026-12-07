module Shazmodan.DepCheck.Cli

open System
open System.IO
open System.Text
open System.Text.Json
open Argu

type Args =
    | [<MainCommand; Unique>] Path of path: string
    | Format of terminal_json_or_html: string
    | Out of file: string
    | Transitive
    | No_Restore
    | Radar of csv_path_or_google_sheets_url: string
    | Radar_Map of file: string
    | Include of glob_or_all: string
    | Exclude of glob: string
    | Only_Radar
    | Fail_On_Hold
    | Fail_On_Ring of ring: string

    interface IArgParserTemplate with
        member a.Usage =
            match a with
            | Path _ -> "a .sln/.slnx file, or a folder that is searched recursively for solutions. Default: the current folder, then its parents."
            | Format _ -> "output format: terminal (default), json or html."
            | Out _ -> "write the report to this file. Default: stdout, or for html a file in the current folder."
            | Transitive -> "also list transitive packages (runs 'dotnet restore' when obj/project.assets.json is missing)."
            | No_Restore -> "with --transitive, never run 'dotnet restore'. Use it on code you do not trust."
            | Radar _ -> "tech radar as a local CSV file or a Google Sheets URL."
            | Radar_Map _ -> "JSON file mapping radar names to package id globs."
            | Include _ -> "show packages matching this glob even if excluded by default; 'all' disables the default exclusions. Repeatable."
            | Exclude _ -> "hide packages matching this glob. Repeatable."
            | Only_Radar -> "hide packages that are not on the radar."
            | Fail_On_Hold -> "exit with code 1 if any package or target framework is in a failing ring (default: Caution)."
            | Fail_On_Ring _ -> "a ring that counts as hold; implies --fail-on-hold. Repeatable."

type private Config =
    { Radar: string option
      RadarMap: string option }

let private isUrl (s: string) =
    s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
    || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)

let private isNetworkPath (full: string) =
    let bs = string (char 92)
    full.StartsWith(bs + bs, StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal)

/// A normalised path that is plainly local: drive-rooted on Windows (`C:\`), rooted at a single `/` elsewhere. This is
/// an allow-list, so device and NT prefixes (`\\?\`, `\\.\`, `\??\`) and UNC paths are all refused, whatever their
/// spelling. A mapped network drive letter still counts as local: that cannot be told from the string.
let private isPlainLocalPath (full: string) =
    if OperatingSystem.IsWindows() then
        full.Length >= 3 && Char.IsAsciiLetter full[0] && full[1] = ':' && (full[2] = char 92 || full[2] = '/')
    else
        full.StartsWith("/", StringComparison.Ordinal) && not (full.StartsWith("//", StringComparison.Ordinal))

/// Where the limit for reading project files lies: the folder itself, or for a single solution file the
/// nearest enclosing repository root (a folder holding .git), falling back to the solution's own folder.
let scanRootFor (input: string) : string =
    let full = Path.GetFullPath input
    if File.Exists full then
        let dir = Path.GetDirectoryName full
        let rec up (d: DirectoryInfo) =
            if isNull d then dir
            elif Directory.Exists(Path.Combine(d.FullName, ".git")) || File.Exists(Path.Combine(d.FullName, ".git")) then d.FullName
            else up d.Parent
        up (DirectoryInfo dir)
    else
        full

/// depcheck.json from the given folders; the first folder that sets a value wins. Relative paths are resolved against
/// the folder holding the file. Only plainly local paths are accepted (`isPlainLocalPath`), and on every OS a value
/// written as a network path (starting with `\\` or `//`) is refused, even where POSIX would read it as local.
/// `trusted` folders (the user profile) are always read.
/// An `untrusted` folder (the current directory) is ignored when it is inside the scanned tree or contains it: a
/// repository must not be able to choose its own radar.
let private readConfig (scanRoot: string) (untrusted: string list) (trusted: string list) : Config * string list =
    let warnings = ResizeArray<string>()
    let read (isTrusted: bool) (dir: string) =
        let file = Path.Combine(dir, "depcheck.json")
        if not (File.Exists file) then
            None
        elif not isTrusted && (Safe.isUnder scanRoot dir || Safe.isUnder dir scanRoot) then
            warnings.Add $"Ignoring {file}: it belongs to the scanned repository. Use --radar, or keep depcheck.json in your user profile folder."
            None
        else
            try
                use doc = JsonDocument.Parse(Safe.readText (1024L * 1024L) file)
                let get (n: string) =
                    match doc.RootElement.TryGetProperty n with
                    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                    | _ -> None
                let resolveFile (name: string) (v: string) =
                    if isUrl v then
                        Some v
                    else
                        let full = Path.GetFullPath(Path.Combine(dir, v))
                        // `v` too: on Linux and macOS `\\host\share` is not rooted, so `full` alone would miss it
                        if isNetworkPath v || not (isPlainLocalPath full) then
                            warnings.Add $"Ignoring '{name}' in {file}: network paths are not allowed in a config file."
                            None
                        else
                            Some full
                Some
                    { Radar = get "radar" |> Option.bind (resolveFile "radar")
                      RadarMap = get "radarMap" |> Option.bind (resolveFile "radarMap") }
            with ex ->
                warnings.Add $"Could not read {file}: {ex.Message}"
                None
    let config =
        // a folder that is also trusted (cwd = profile folder) is read once, as trusted
        let sameDir (a: string) (b: string) = Safe.isUnder a b && Safe.isUnder b a
        let untrusted = untrusted |> List.filter (fun d -> not (trusted |> List.exists (sameDir d)))
        [ yield! untrusted |> List.choose (read false)
          yield! trusted |> List.choose (read true) ]
        |> List.fold
            (fun acc c ->
                { Radar = acc.Radar |> Option.orElse c.Radar
                  RadarMap = acc.RadarMap |> Option.orElse c.RadarMap })
            { Radar = None; RadarMap = None }
    config, List.ofSeq warnings

let run
    (fetch: string -> Result<string, string>)
    (trustedConfigDirs: string list)
    (configDirs: string list)
    (cacheDir: string)
    (currentDir: string)
    (restore: string -> Result<unit, string>)
    (color: bool)
    (stdout: TextWriter)
    (stderr: TextWriter)
    (argv: string[])
    : int =
    let parser = ArgumentParser.Create<Args>(programName = "depcheck")
    try
        let a = parser.Parse(argv, raiseOnUsage = true)
        let fail (msg: string) =
            stderr.WriteLine("error: " + Safe.clean msg)
            2

        let format = a.TryGetResult Format |> Option.defaultValue "terminal"
        // Argu hands an unknown flag to the main command, which would otherwise be reported as a missing path
        let unknownFlag = a.TryGetResult Path |> Option.filter (fun p -> p.StartsWith('-'))
        if unknownFlag.IsSome then
            fail $"Unknown option '{unknownFlag.Value}'." |> ignore
            stderr.WriteLine(parser.PrintUsage())
            2
        elif not (List.contains (format.ToLowerInvariant()) [ "terminal"; "json"; "html" ]) then
            fail $"Unknown format '{format}'. Use terminal, json or html."
        else
            let input, discovered =
                match a.TryGetResult Path with
                | Some p -> p, Discovery.findWithWarnings p
                | None ->
                    match Discovery.findFrom currentDir with
                    // a solution from a parent folder gets the same scan root as if it had been named
                    | Ok(first :: _, _) as found when not (Safe.isUnder currentDir first) -> first, found
                    | found -> currentDir, found
            let scanRoot = scanRootFor input
            let config, configWarnings = readConfig scanRoot configDirs trustedConfigDirs
            let radarSource = a.TryGetResult Radar |> Option.orElse config.Radar
            let mapSource =
                a.TryGetResult Radar_Map
                |> Option.orElse config.RadarMap
                |> Option.orElse (
                    let bundled = Path.Combine(AppContext.BaseDirectory, "radar-map.json")
                    if File.Exists bundled then Some bundled else None
                )

            let warnings = ResizeArray<string>(configWarnings)

            let radar =
                match radarSource with
                | None ->
                    warnings.Add "No radar configured (--radar or depcheck.json); rings are not shown."
                    Ok []
                | Some src ->
                    Radar.load fetch cacheDir src
                    |> Result.map (fun (entries, w) ->
                        warnings.AddRange w
                        entries)

            let map =
                match mapSource with
                | None -> Ok Map.empty
                | Some f when File.Exists f ->
                    try
                        Radar.parseMap (Safe.readText (1024L * 1024L) f)
                    with ex ->
                        Error $"Could not read the radar map {f}: {ex.Message}"
                | Some f -> Error $"Radar map not found: {f}"

            match radar, map, discovered with
            | Error e, _, _
            | _, Error e, _
            | _, _, Error e -> fail e
            | Ok entries, Ok map, Ok(solutions, discoveryWarnings) ->
                warnings.AddRange discoveryWarnings
                let withTransitive = a.Contains Transitive
                if withTransitive && not (a.Contains No_Restore) then
                    for solution in solutions do
                        match Scan.projectFilesIn scanRoot solution with
                        | Ok(files, refused) when Restore.needed files ->
                            // restore would open the refused solution entries, so leave the whole solution alone.
                            // ProjectReference paths inside the projects are not checked.
                            // Nobody named a solution found above the current folder, and whoever put it there could
                            // have added a .git too, so its code is not run.
                            let fromParent = not (a.Contains Path) && not (Safe.isUnder currentDir solution)
                            if fromParent then
                                warnings.Add $"Not restoring {solution}: it was found in a parent folder. Pass it as the path to restore it."
                            elif refused.IsEmpty then
                                stderr.WriteLine("Restoring " + Safe.clean solution + " (runs its build code; --no-restore turns this off)")
                                match restore solution with
                                | Ok() -> ()
                                | Error e -> warnings.Add e
                            else
                                warnings.Add $"Not restoring {solution}: it refers to projects that depcheck does not open."
                        | _ -> ()
                let scans = solutions |> List.map (Scan.solutionIn scanRoot withTransitive)
                let loadErrors = ResizeArray<string>()
                for s in scans do
                    match s with
                    | Ok(_, w) -> warnings.AddRange w
                    | Error e -> loadErrors.Add e
                let infos = scans |> List.choose (function Ok(s, _) -> Some s | Error _ -> None)

                if infos.IsEmpty then
                    for w in warnings do
                        stderr.WriteLine("warning: " + Safe.clean w)
                    fail (String.Join("; ", loadErrors))
                else
                    warnings.AddRange loadErrors

                    let failRings =
                        match a.GetResults Fail_On_Ring with
                        | [] -> [ "Caution" ]
                        | rs -> rs

                    let report =
                        Report.build
                            { Filter =
                                { Includes = a.GetResults Include
                                  Excludes = a.GetResults Exclude
                                  OnlyRadar = a.Contains Only_Radar }
                              FailRings = failRings }
                            entries
                            map
                            infos
                            (List.ofSeq warnings)

                    for w in report.Warnings do
                        stderr.WriteLine("warning: " + Safe.clean w)

                    // An HTML page on the terminal is useless, so html always goes to a file.
                    let defaultFile =
                        if a.Contains Out || format.ToLowerInvariant() <> "html" then
                            None
                        else
                            let name =
                                match infos with
                                | [ only ] -> only.Name + "-depcheck.html"
                                | _ -> "depcheck-report.html"
                            Some(Path.Combine(currentDir, name))
                    let toFile = a.TryGetResult Out |> Option.orElse defaultFile
                    let text =
                        match format.ToLowerInvariant() with
                        | "json" -> Output.Json.render report
                        | "html" -> Output.Html.render report
                        | _ -> Output.Terminal.render (color && toFile.IsNone) report

                    let written =
                        match toFile with
                        | Some f ->
                            try
                                // the current folder may be the scanned repository: replace what is there, so that a
                                // planted symbolic or hard link is never written through
                                if defaultFile.IsSome then File.Delete f
                                File.WriteAllText(f, text, UTF8Encoding(false))
                                stderr.WriteLine("Wrote " + Safe.clean f)
                                Ok()
                            with ex ->
                                Error $"Could not write {f}: {ex.Message}"
                        | None ->
                            stdout.Write text
                            Ok()

                    match written with
                    | Error e -> fail e
                    | Ok() ->
                        let failOnHold = a.Contains Fail_On_Hold || a.Contains Fail_On_Ring
                        if failOnHold && report.Flagged > 0 then 1 else 0
    with :? ArguParseException as ex ->
        if ex.ErrorCode = ErrorCode.HelpText then
            stdout.WriteLine ex.Message
            0
        else
            stderr.WriteLine ex.Message
            2
