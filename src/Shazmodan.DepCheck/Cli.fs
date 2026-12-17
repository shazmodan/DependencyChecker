module Shazmodan.DepCheck.Cli

open System
open System.IO
open System.Text
open System.Text.Json
open Argu

type Args =
    | [<MainCommand>] Path of path: string
    | Format of terminal_json_or_html: string
    | Out of file: string
    | Transitive
    | [<CustomCommandLine("--restore")>] Run_Restore
    | No_Restore
    | Feed of url: string
    | No_Trust_Server_Feeds
    | Radar of csv_path_or_google_sheets_url: string
    | Radar_Map of file: string
    | Include of glob_or_all: string
    | Exclude of glob: string
    | Only_Radar
    | Fail_On_Hold
    | Fail_On_Ring of ring: string
    | Vulnerable
    | Fail_On_Vulnerable of severity: string option
    | Color of auto_always_or_never: string

    interface IArgParserTemplate with
        member a.Usage =
            match a with
            | Path _ -> "a .sln/.slnx file, a folder that is searched recursively for solutions (or, if it has none, project files), or an https Azure DevOps server, collection, team project or repository URL. Repeatable. Default: the current folder, then its parents."
            | Format _ -> "output format: terminal (default), json or html."
            | Out _ -> "write the report to this file. Default: stdout, or for html a file in the current folder."
            | Transitive -> "also list transitive packages: from obj/project.assets.json where a restore wrote one, otherwise resolved from NuGet feeds. Nothing from the scanned code is run."
            | Run_Restore -> "with --transitive, run 'dotnet restore' first where obj/project.assets.json is missing, for exact results. It runs the scanned code's build logic: use it only on code you trust."
            | No_Restore -> "accepted for compatibility; restore only runs with --restore."
            | Feed _ -> "an https NuGet V3 feed (its index.json) to use and trust for this run, after the feeds the repository's nuget.config names. Repeatable."
            | No_Trust_Server_Feeds -> "do not trust package feeds on the scanned Azure DevOps servers automatically; list them in trustedFeeds instead."
            | Radar _ -> "tech radar as a local CSV file or a Google Sheets URL."
            | Radar_Map _ -> "JSON file mapping radar names to package id globs."
            | Include _ -> "show packages matching this glob even if excluded by default; 'all' disables the default exclusions. Repeatable."
            | Exclude _ -> "hide packages matching this glob. Repeatable."
            | Only_Radar -> "hide packages that are not on the radar."
            | Fail_On_Hold -> "exit with code 1 if any package or target framework is in a failing ring (default: Caution)."
            | Fail_On_Ring _ -> "a ring that counts as hold; implies --fail-on-hold. Repeatable."
            | Vulnerable -> "show the known vulnerabilities of each package version, from the vulnerability data of the feeds you trust (nuget.org unless trustNuGetOrg is false)."
            | Fail_On_Vulnerable _ -> "exit with code 1 if a package has a known vulnerability of at least this severity: low (default), moderate, high or critical. Implies --vulnerable."
            | Color _ -> "colour the terminal report: auto (default; on in a terminal or an Azure Pipelines run, off with NO_COLOR or FORCE_COLOR=0, on with any other FORCE_COLOR), always or never. A report written with --out is never coloured."

type private Config =
    { Radar: string option
      RadarMap: string option
      TrustedFeeds: FeedTrust.Entry list option
      TrustNuGetOrg: bool option }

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
let private readConfig (scanRoots: string list) (anyRemote: bool) (untrusted: string list) (trusted: string list) : Config * string list =
    let warnings = ResizeArray<string>()
    let read (isTrusted: bool) (dir: string) =
        let file = Path.Combine(dir, "depcheck.json")
        if not (File.Exists file) then
            None
        elif not isTrusted && anyRemote then
            // a pipeline scanning Azure DevOps may have checked out one of the scanned repositories here
            warnings.Add $"Ignoring {file}: Azure DevOps repositories are being scanned. Use --radar, or keep depcheck.json in your user profile folder."
            None
        elif not isTrusted && (scanRoots |> List.exists (fun root -> Safe.isUnder root dir || Safe.isUnder dir root)) then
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
                let trustedFeeds =
                    match doc.RootElement.TryGetProperty "trustedFeeds" with
                    | true, v when v.ValueKind = JsonValueKind.Array ->
                        Some
                            [ for e in v.EnumerateArray() do
                                  match (if e.ValueKind = JsonValueKind.Object then e.TryGetProperty "url" else (false, e)) with
                                  | true, u when u.ValueKind = JsonValueKind.String ->
                                      let sendToken =
                                          match e.TryGetProperty "sendToken" with
                                          | true, t -> t.ValueKind = JsonValueKind.True
                                          | _ -> false
                                      yield ({ Url = u.GetString(); SendToken = sendToken }: FeedTrust.Entry)
                                  | _ -> warnings.Add $"Ignoring an entry of 'trustedFeeds' in {file}: it needs a \"url\"." ]
                    | true, _ ->
                        warnings.Add $"Ignoring 'trustedFeeds' in {file}: it must be a list."
                        None
                    | _ -> None
                let trustNuGetOrg =
                    match doc.RootElement.TryGetProperty "trustNuGetOrg" with
                    | true, v when v.ValueKind = JsonValueKind.True -> Some true
                    | true, v when v.ValueKind = JsonValueKind.False -> Some false
                    | _ -> None
                // which feeds may be contacted, and which may get the token, only the user profile decides
                if not isTrusted && (trustedFeeds.IsSome || trustNuGetOrg.IsSome) then
                    warnings.Add
                        $"Ignoring 'trustedFeeds' and 'trustNuGetOrg' in {file}: package feeds can only be trusted in depcheck.json in your user profile folder."
                Some
                    { Radar = get "radar" |> Option.bind (resolveFile "radar")
                      RadarMap = get "radarMap" |> Option.bind (resolveFile "radarMap")
                      TrustedFeeds = if isTrusted then trustedFeeds else None
                      TrustNuGetOrg = if isTrusted then trustNuGetOrg else None }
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
                  RadarMap = acc.RadarMap |> Option.orElse c.RadarMap
                  TrustedFeeds = acc.TrustedFeeds |> Option.orElse c.TrustedFeeds
                  TrustNuGetOrg = acc.TrustNuGetOrg |> Option.orElse c.TrustNuGetOrg })
            { Radar = None
              RadarMap = None
              TrustedFeeds = None
              TrustNuGetOrg = None }
    config, List.ofSeq warnings

/// A local scan root: what was found there, and whether it was found above the current folder (then nothing in it
/// is restored, since nobody named it and whoever put it there could have added a .git too).
type private Local =
    { Found: Discovery.Found
      ScanRoot: string
      FromParent: bool }

let private isRemote (s: string) = s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)

/// Characters that cannot be in a file name (and path separators) become `_`.
let private safeFileName (name: string) =
    let bad = Path.GetInvalidFileNameChars()
    String.map (fun c -> if Array.contains c bad || c = '/' || c = char 92 then '_' else c) name

/// Whether the terminal report is coloured: --color always/never decides; otherwise NO_COLOR or FORCE_COLOR=0 turn it
/// off, any other FORCE_COLOR or TF_BUILD (set on Azure Pipelines agents, whose log shows ANSI colour) turns it on,
/// and failing those it is on only when stdout is a terminal.
let useColor (choice: string option) (env: string -> string option) (isTerminal: bool) : bool =
    let set name = env name |> Option.exists (fun v -> not (String.IsNullOrEmpty v))
    match choice |> Option.map (fun c -> c.ToLowerInvariant()) with
    | Some "always" -> true
    | Some "never" -> false
    | _ ->
        if set "NO_COLOR" || env "FORCE_COLOR" = Some "0" then false
        elif set "FORCE_COLOR" || set "TF_BUILD" then true
        else isTerminal

let run
    (fetch: string -> Result<string, string>)
    (adoHttp: AzureDevOps.Http)
    (env: string -> string option)
    (trustedConfigDirs: string list)
    (configDirs: string list)
    (cacheDir: string)
    (currentDir: string)
    (restore: string -> Result<unit, string>)
    (isTerminal: bool)
    (stdout: TextWriter)
    (stderr: TextWriter)
    (argv: string[])
    : int =
    let parser = ArgumentParser.Create<Args>(programName = "depcheck")
    // --fail-on-vulnerable's severity is optional, and Argu would take a path that follows it for the severity:
    // then the default is meant
    let isPath (s: string) =
        isUrl s || Directory.Exists s || File.Exists s || s.IndexOfAny([| '/'; char 92; '.' |]) >= 0
    let argv =
        argv
        |> Array.mapi (fun i x ->
            match Array.tryItem (i + 1) argv with
            | Some next when x = "--fail-on-vulnerable" && (Vulnerabilities.parseSeverity next).IsNone && isPath next -> [| x; "low" |]
            | _ -> [| x |])
        |> Array.concat
    try
        let a = parser.Parse(argv, raiseOnUsage = true)
        let fail (msg: string) =
            stderr.WriteLine("error: " + Safe.clean msg)
            2

        let format = a.TryGetResult Format |> Option.defaultValue "terminal"
        let paths = a.GetResults Path
        // Argu hands an unknown flag to the main command, which would otherwise be reported as a missing path
        let unknownFlag = paths |> List.tryFind (fun p -> p.StartsWith('-'))
        let plainHttp = paths |> List.tryFind (fun p -> p.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        let remoteTargets = paths |> List.filter isRemote |> List.map AzureDevOps.parse
        let token =
            [ "DEPCHECK_ADO_TOKEN"; "SYSTEM_ACCESSTOKEN" ]
            |> List.tryPick (fun name -> env name |> Option.filter (fun v -> not (String.IsNullOrWhiteSpace v)))
        if unknownFlag.IsSome then
            fail $"Unknown option '{unknownFlag.Value}'." |> ignore
            stderr.WriteLine(parser.PrintUsage())
            2
        elif not (List.contains (format.ToLowerInvariant()) [ "terminal"; "json"; "html" ]) then
            fail $"Unknown format '{format}'. Use terminal, json or html."
        elif a.TryGetResult Color |> Option.exists (fun c -> not (List.contains (c.ToLowerInvariant()) [ "auto"; "always"; "never" ])) then
            fail $"Unknown color '{a.GetResult Color}'. Use auto, always or never."
        elif a.TryGetResult Fail_On_Vulnerable |> Option.flatten |> Option.exists (Vulnerabilities.parseSeverity >> Option.isNone) then
            fail $"Unknown severity '{a.GetResult Fail_On_Vulnerable |> Option.get}'. Use low, moderate, high or critical."
        elif plainHttp.IsSome then
            fail $"Refusing {plainHttp.Value}: Azure DevOps URLs must use https, so that the token is never sent unencrypted."
        elif remoteTargets |> List.exists Result.isError then
            fail (remoteTargets |> List.pick (function Error e -> Some e | Ok _ -> None))
        elif not remoteTargets.IsEmpty && token.IsNone then
            fail "Scanning Azure DevOps needs a token in DEPCHECK_ADO_TOKEN (or SYSTEM_ACCESSTOKEN in a pipeline)."
        elif a.GetResults Feed |> List.exists (FeedTrust.parse >> Result.isError) then
            let f = a.GetResults Feed |> List.find (FeedTrust.parse >> Result.isError)
            let reason = match FeedTrust.parse f with Error r -> r | Ok _ -> ""
            fail $"Refusing --feed {FeedTrust.display f}: {reason}."
        else
            let remoteTargets = remoteTargets |> List.choose Result.toOption
            let localPaths = paths |> List.filter (isRemote >> not)
            let discoveries: Result<Local * string list, string> list =
                if paths.IsEmpty then
                    [ Discovery.discoverFrom currentDir
                      |> Result.map (fun (found, w) ->
                          let local =
                              match found with
                              // a solution from a parent folder gets the same scan root as if it had been named
                              | Discovery.Solutions(first :: _) when not (Safe.isUnder currentDir first) ->
                                  { Found = found; ScanRoot = scanRootFor first; FromParent = true }
                              | Discovery.Projects(root, _) when not (Safe.isUnder currentDir root) ->
                                  { Found = found; ScanRoot = root; FromParent = true }
                              | _ -> { Found = found; ScanRoot = currentDir; FromParent = false }
                          local, w) ]
                else
                    localPaths
                    |> List.map (fun p ->
                        Discovery.discover Source.disk p
                        |> Result.map (fun (found, w) -> { Found = found; ScanRoot = scanRootFor p; FromParent = false }, w))
            let discovered = discoveries |> List.map (Result.map fst)
            let discoveryWarnings = discoveries |> List.collect (function Ok(_, w) -> w | Error _ -> [])
            let localError = discovered |> List.tryPick (function Error e -> Some e | Ok _ -> None)
            let scanRoots = discovered |> List.choose (function Ok l -> Some l.ScanRoot | Error _ -> None)
            let config, configWarnings = readConfig scanRoots (not remoteTargets.IsEmpty) configDirs trustedConfigDirs
            let withTransitive = a.Contains Transitive
            // Transitive packages without a restore come from the feeds the user trusts (FeedTrust).
            let feedArgs = a.GetResults Feed
            let feedClient =
                Feeds.create
                    { Http = adoHttp
                      Token = token
                      Policy =
                        { Trusted =
                            [ if config.TrustNuGetOrg <> Some false then
                                  yield ({ Url = FeedTrust.nugetOrg; SendToken = false }: FeedTrust.Entry)
                              yield! defaultArg config.TrustedFeeds []
                              for f in feedArgs -> { Url = f; SendToken = false } ]
                          Servers =
                            if a.Contains No_Trust_Server_Feeds then [] else remoteTargets |> List.map (fun t -> t.Base) }
                      CacheDir = cacheDir
                      Now = fun () -> DateTimeOffset.UtcNow
                      MaxRequests = Feeds.defaultMaxRequests }
            let extraFeeds =
                feedArgs |> List.mapi (fun i f -> ({ Name = $"--feed {i + 1}"; Url = f; NamedIn = [] }: NuGetConfig.Feed))
            let fromFeeds: AzureDevOps.Transitive =
                if withTransitive then Feeds.resolveGroup feedClient extraFeeds else AzureDevOps.directOnly
            // a wrong URL or token must show straight away, before any radar work
            let remote =
                match localError with
                | Some e -> Error e
                | None when remoteTargets.IsEmpty -> Ok({ Groups = []; NotScanned = []; Warnings = [] }: AzureDevOps.Outcome)
                | None -> AzureDevOps.scan adoHttp token.Value fromFeeds remoteTargets
            match remote with
            | Error e -> fail e
            | Ok remote ->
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

            match radar, map with
            | Error e, _
            | _, Error e -> fail e
            | Ok entries, Ok map ->
            let locals = discovered |> List.choose Result.toOption
            warnings.AddRange discoveryWarnings
            let restoreOne (path: string) =
                stderr.WriteLine("Restoring " + Safe.clean path + " (runs its build code; asked for with --restore)")
                match restore path with
                | Ok() -> ()
                | Error e -> warnings.Add e
            if withTransitive && a.Contains Run_Restore then
                for local in locals do
                    match local.Found with
                    | Discovery.Solutions solutions ->
                        for solution in solutions do
                            match Scan.projectFilesIn local.ScanRoot solution with
                            | Ok(files, refused) when Restore.needed files ->
                                // restore would open the refused solution entries, so leave the whole solution alone.
                                // ProjectReference paths inside the projects are not checked.
                                if local.FromParent then
                                    warnings.Add $"Not restoring {solution}: it was found in a parent folder. Pass it as the path to restore it."
                                elif refused.IsEmpty then
                                    restoreOne solution
                                else
                                    warnings.Add $"Not restoring {solution}: it refers to projects that depcheck does not open."
                            | _ -> ()
                    | Discovery.Projects(_, files) ->
                        for file in files do
                            if Safe.isUnder local.ScanRoot file && Restore.needed [ file ] then
                                if not (isNull (FileInfo file).LinkTarget) then
                                    warnings.Add $"Not restoring {file}: it is a symbolic link."
                                elif local.FromParent then
                                    warnings.Add $"Not restoring {file}: it was found in a parent folder. Pass its folder as the path to restore it."
                                else
                                    restoreOne file
            let scans =
                locals
                |> List.collect (fun local ->
                    let groups =
                        match local.Found with
                        | Discovery.Solutions solutions -> solutions |> List.map (Scan.solutionIn local.ScanRoot withTransitive)
                        | Discovery.Projects(root, files) ->
                            let name =
                                match Path.GetFileName(Path.TrimEndingDirectorySeparator root) with
                                | "" -> root
                                | n -> n
                            [ Ok(Scan.projectsFrom Source.disk local.ScanRoot name withTransitive files) ]
                    // projects without an assets file get their transitive packages from the feeds
                    groups
                    |> List.map (
                        Result.map (fun (g, w) ->
                            let g, extra = fromFeeds Source.disk local.ScanRoot id g
                            g, w @ extra)
                    ))
            let loadErrors = ResizeArray<string>()
            for s in scans do
                match s with
                | Ok(_, w) -> warnings.AddRange w
                | Error e -> loadErrors.Add e
            warnings.AddRange remote.Warnings
            let failSeverity =
                a.TryGetResult Fail_On_Vulnerable
                |> Option.map (Option.bind Vulnerabilities.parseSeverity >> Option.defaultValue Vulnerabilities.Low)
            // vulnerability data comes from the feeds the user trusts, and those the resolver already used
            let vulnerabilities =
                if a.Contains Vulnerable || failSeverity.IsSome then
                    let named =
                        FeedTrust.nugetOrg
                        :: feedArgs
                        @ (defaultArg config.TrustedFeeds []
                           |> List.map (fun e -> e.Url)
                           |> List.filter (fun u -> not (u.EndsWith("/*", StringComparison.Ordinal))))
                    Some(Feeds.vulnerabilities feedClient named)
                else
                    None
            warnings.AddRange(Feeds.warnings feedClient)
            let infos = (scans |> List.choose (function Ok(s, _) -> Some s | Error _ -> None)) @ remote.Groups

            if infos.IsEmpty then
                for w in warnings do
                    stderr.WriteLine("warning: " + Safe.clean w)
                for n in remote.NotScanned do
                    stderr.WriteLine("not scanned: " + Safe.clean n.Repository + ": " + Safe.clean n.Reason)
                if loadErrors.Count = 0 then
                    fail "No solution or project could be read."
                else
                    fail (String.Join("; ", loadErrors))
            else
                warnings.AddRange loadErrors

                let failRings =
                    match a.GetResults Fail_On_Ring with
                    | [] -> [ "Caution" ]
                    | rs -> rs

                let report =
                    { Report.build
                        { Filter =
                            { Includes = a.GetResults Include
                              Excludes = a.GetResults Exclude
                              OnlyRadar = a.Contains Only_Radar }
                          FailRings = failRings }
                        entries
                        map
                        infos
                        (List.ofSeq warnings) with
                        NotScanned = remote.NotScanned
                        UntrustedFeeds =
                            let userConfig =
                                match trustedConfigDirs with
                                | dir :: _ -> Path.Combine(dir, "depcheck.json")
                                | [] -> "depcheck.json in your user profile folder"
                            Feeds.untrusted feedClient
                            |> List.map (fun u ->
                                { Url = u.Url
                                  NamedIn = u.NamedIn
                                  Unresolved = u.Unresolved
                                  Reason = u.Reason
                                  HowToTrust =
                                    match u.Reason with
                                    | None -> Some(FeedTrust.howToTrust userConfig config.TrustedFeeds.IsSome u.Url)
                                    | Some _ -> None }) }

                let report =
                    match vulnerabilities |> Option.bind (fun v -> v.Db) with
                    | Some db -> Report.withVulnerabilities db report
                    | None -> report

                for w in report.Warnings do
                    stderr.WriteLine("warning: " + Safe.clean w)

                // An HTML page on the terminal is useless, so html always goes to a file.
                let defaultFile =
                    if a.Contains Out || format.ToLowerInvariant() <> "html" then
                        None
                    else
                        let name =
                            match infos with
                            | [ only ] -> safeFileName only.Name + "-depcheck.html"
                            | _ -> "depcheck-report.html"
                        Some(Path.Combine(currentDir, name))
                let toFile = a.TryGetResult Out |> Option.orElse defaultFile
                let text =
                    match format.ToLowerInvariant() with
                    | "json" -> Output.Json.render report
                    | "html" -> Output.Html.render report
                    | _ -> Output.Terminal.render (toFile.IsNone && useColor (a.TryGetResult Color) env isTerminal) report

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
                    let vulnerable = failSeverity |> Option.exists (fun s -> Report.vulnerableAtLeast s report)
                    let complete = vulnerabilities |> Option.exists (fun v -> v.Complete)
                    if failSeverity.IsSome && not vulnerable && not complete then
                        // a gate must not pass on data it could not read
                        fail "--fail-on-vulnerable: vulnerabilities could not be checked completely; see the warnings above."
                    elif (failOnHold && report.Flagged > 0) || vulnerable then 1
                    else 0
    with :? ArguParseException as ex ->
        if ex.ErrorCode = ErrorCode.HelpText then
            stdout.WriteLine ex.Message
            0
        else
            stderr.WriteLine ex.Message
            2
