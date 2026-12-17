module CliTests

open System.IO
open Xunit
open Shazmodan.DepCheck
open Fixtures

type Result =
    { Code: int
      Out: string
      Err: string }

let private tempDir () =
    let dir = Path.Combine(Path.GetTempPath(), "depcheck-cwd-" + System.Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    dir

let private runWith (restore: string -> Microsoft.FSharp.Core.Result<unit, string>) (currentDir: string) (configDirs: string list) (argv: string list) : Result =
    let out = new StringWriter()
    let err = new StringWriter()
    let cache = Path.Combine(Path.GetTempPath(), "depcheck-cache-" + System.Guid.NewGuid().ToString("N"))
    let code = Cli.run (fun _ -> Error "offline") (fun _ _ _ -> Error(AzureDevOps.Failed "offline")) (fun _ -> None) [] configDirs cache currentDir restore false out err (Array.ofList argv)
    { Code = code; Out = out.ToString(); Err = err.ToString() }

let private runIn = runWith (fun _ -> Error "no restore in tests")

let private run (configDirs: string list) (argv: string list) : Result = runIn (Path.GetTempPath()) configDirs argv

let private multi = path [ "Multi" ]
let private radar = path [ "radar.csv" ]

[<Fact>]
let ``fail-on-hold exits 1 when a Caution item is present`` () =
    Assert.Equal(1, (run [] [ multi; "--radar"; radar; "--fail-on-hold" ]).Code)

[<Fact>]
let ``without fail-on-hold the exit code is 0`` () =
    Assert.Equal(0, (run [] [ multi; "--radar"; radar ]).Code)

[<Fact>]
let ``fail-on-ring can change which rings fail`` () =
    let r = run [] [ path [ "Simple"; "Simple.sln" ]; "--radar"; radar; "--fail-on-hold"; "--fail-on-ring"; "Trial" ]
    Assert.Equal(0, r.Code)

[<Fact>]
let ``bad path exits 2`` () =
    let r = run [] [ path [ "nope" ] ]
    Assert.Equal(2, r.Code)
    Assert.Contains("not found", r.Err)

[<Fact>]
let ``unknown format exits 2`` () =
    Assert.Equal(2, (run [] [ multi; "--format"; "pdf" ]).Code)

[<Fact>]
let ``missing radar file exits 2`` () =
    Assert.Equal(2, (run [] [ multi; "--radar"; path [ "missing.csv" ] ]).Code)

[<Fact>]
let ``no arguments scans the current folder`` () =
    let r = runIn multi [] []
    Assert.Equal(0, r.Code)
    Assert.Contains("AppA", r.Out)

[<Fact>]
let ``unknown flag exits 2 with usage`` () =
    let r = run [] [ "--nope" ]
    Assert.Equal(2, r.Code)
    Assert.Contains("USAGE", r.Err.ToUpperInvariant())

[<Fact>]
let ``terminal is the default format`` () =
    let r = run [] [ multi; "--radar"; radar ]
    Assert.Contains("AppA", r.Out)
    Assert.Contains("flagged", r.Out)

[<Fact>]
let ``json format prints json`` () =
    let r = run [] [ multi; "--format"; "json" ]
    use doc = System.Text.Json.JsonDocument.Parse r.Out
    Assert.Equal(3, doc.RootElement.GetProperty("solutions").GetArrayLength())

[<Fact>]
let ``out writes the report to a file`` () =
    let file = Path.Combine(Path.GetTempPath(), "depcheck-" + System.Guid.NewGuid().ToString("N") + ".html")
    try
        let r = run [] [ multi; "--format"; "html"; "--out"; file; "--radar"; radar ]
        Assert.Equal(0, r.Code)
        Assert.Equal("", r.Out)
        Assert.Contains("id=\"by-package\"", File.ReadAllText file)
    finally
        File.Delete file

[<Fact>]
let ``transitive warns when assets are missing`` () =
    let r = run [] [ path [ "Simple" ]; "--transitive" ]
    Assert.Equal(0, r.Code)
    Assert.Contains("Could not read the feed https://api.nuget.org/", r.Err)

[<Fact>]
let ``include brings back microsoft packages`` () =
    let without = run [] [ path [ "Simple" ] ]
    let withAll = run [] [ path [ "Simple" ]; "--include"; "all" ]
    Assert.DoesNotContain("Microsoft.Extensions.Logging", without.Out)
    Assert.Contains("Microsoft.Extensions.Logging", withAll.Out)

[<Fact>]
let ``map file is applied`` () =
    let map = Path.Combine(Path.GetTempPath(), "depcheck-" + System.Guid.NewGuid().ToString("N") + ".json")
    File.WriteAllText(map, """{ "Swashbuckle": ["Swashbuckle.*"] }""")
    try
        let r = run [] [ path [ "Slnx" ]; "--radar"; radar; "--radar-map"; map; "--fail-on-hold" ]
        Assert.Equal(1, r.Code)
    finally
        File.Delete map

[<Fact>]
let ``config file supplies the radar`` () =
    let dir = Path.Combine(Path.GetTempPath(), "depcheck-" + System.Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    try
        let json = System.Text.Json.JsonSerializer.Serialize({| radar = radar |})
        File.WriteAllText(Path.Combine(dir, "depcheck.json"), json)
        Assert.Equal(1, (run [ dir ] [ multi; "--fail-on-hold" ]).Code)
    finally
        Directory.Delete(dir, true)

[<Fact>]
let ``cli flag overrides config`` () =
    let dir = Path.Combine(Path.GetTempPath(), "depcheck-" + System.Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    try
        File.WriteAllText(Path.Combine(dir, "depcheck.json"), """{ "radar": "does-not-exist.csv" }""")
        Assert.Equal(0, (run [ dir ] [ multi; "--radar"; radar ]).Code)
    finally
        Directory.Delete(dir, true)

let private withCwd (f: string -> unit) =
    let dir = tempDir ()
    try f dir finally Directory.Delete(dir, true)

[<Fact>]
let ``html without out writes a file named after the solution`` () =
    withCwd (fun dir ->
        let r = runIn dir [] [ path [ "Simple"; "Simple.sln" ]; "--format"; "html" ]
        Assert.Equal(0, r.Code)
        Assert.Equal("", r.Out)
        Assert.Contains("id=\"by-package\"", File.ReadAllText(Path.Combine(dir, "Simple-depcheck.html")))
        Assert.Contains("Simple-depcheck.html", r.Err))

[<Fact>]
let ``html without out for several solutions writes depcheck-report`` () =
    withCwd (fun dir ->
        let r = runIn dir [] [ multi; "--format"; "html" ]
        Assert.Equal(0, r.Code)
        Assert.Equal("", r.Out)
        Assert.True(File.Exists(Path.Combine(dir, "depcheck-report.html"))))

[<Fact>]
let ``the default html file does not write through a link`` () =
    withCwd (fun dir ->
        let victim = Path.Combine(dir, "victim.txt")
        File.WriteAllText(victim, "keep")
        let link = Path.Combine(dir, "Simple-depcheck.html")
        let linked =
            try
                File.CreateSymbolicLink(link, victim) |> ignore
                true
            with _ ->
                false
        if not linked then Assert.Skip "symbolic links need extra rights on this machine"
        let r = runIn dir [] [ path [ "Simple"; "Simple.sln" ]; "--format"; "html" ]
        Assert.Equal(0, r.Code)
        Assert.Equal("keep", File.ReadAllText victim))

[<Fact>]
let ``no path scans the current folder recursively`` () =
    let r = runIn multi [] [ "--format"; "json" ]
    use doc = System.Text.Json.JsonDocument.Parse r.Out
    Assert.Equal(3, doc.RootElement.GetProperty("solutions").GetArrayLength())

[<Fact>]
let ``no path uses the nearest solution in a parent folder`` () =
    let r = runIn (path [ "Simple"; "App" ]) [] [ "--format"; "json" ]
    Assert.Equal(0, r.Code)
    use doc = System.Text.Json.JsonDocument.Parse r.Out
    Assert.Equal("Simple", (doc.RootElement.GetProperty "solutions").[0].GetProperty("name").GetString())

[<Fact>]
let ``no path and no solution exits 2`` () =
    withCwd (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, ".git")) |> ignore
        let r = runIn dir [] []
        Assert.Equal(2, r.Code)
        Assert.Contains("parent folders", r.Err))

/// Runs the CLI with a restore that records what it was asked to restore.
let private recording (outcome: Microsoft.FSharp.Core.Result<unit, string>) (argv: string list) =
    let calls = ResizeArray<string>()
    let restore (solution: string) =
        calls.Add(Path.GetFileName solution)
        outcome
    let r = runWith restore (Path.GetTempPath()) [] argv
    r, List.ofSeq calls

[<Fact>]
let ``transitive restores a solution whose assets are missing`` () =
    let _, calls = recording (Ok()) [ path [ "Simple" ]; "--transitive"; "--restore" ]
    Assert.Equal<string list>([ "Simple.sln" ], calls)

[<Fact>]
let ``no-restore skips the restore`` () =
    let r, calls = recording (Ok()) [ path [ "Simple" ]; "--transitive"; "--no-restore" ]
    Assert.Empty calls
    Assert.Contains("Could not read the feed https://api.nuget.org/", r.Err)

[<Fact>]
let ``restore is not run when assets exist`` () =
    let _, calls = recording (Ok()) [ path [ "Transitive" ]; "--transitive" ]
    Assert.Empty calls

[<Fact>]
let ``restore is not run without transitive`` () =
    let _, calls = recording (Ok()) [ path [ "Simple" ] ]
    Assert.Empty calls

[<Fact>]
let ``a failed restore becomes a warning`` () =
    let r, _ = recording (Error "restore blew up") [ path [ "Simple" ]; "--transitive"; "--restore" ]
    Assert.Equal(0, r.Code)
    Assert.Contains("restore blew up", r.Err)

[<Fact>]
let ``a solution with a refused project is not restored`` () =
    withCwd (fun dir ->
        let inner = Path.Combine(dir, "repo")
        Directory.CreateDirectory inner |> ignore
        File.WriteAllText(Path.Combine(dir, "Out.csproj"), "<Project />")
        File.WriteAllText(Path.Combine(inner, "In.csproj"), "<Project />")
        File.WriteAllText(Path.Combine(inner, "A.slnx"), """<Solution><Project Path="In.csproj" /><Project Path="../Out.csproj" /></Solution>""")
        let r, calls = recording (Ok()) [ inner; "--transitive"; "--restore" ]
        Assert.Empty calls
        Assert.Contains("Not restoring", r.Err))

[<Fact>]
let ``a refused entry of any project type stops the restore`` () =
    withCwd (fun dir ->
        let inner = Path.Combine(dir, "repo")
        Directory.CreateDirectory inner |> ignore
        File.WriteAllText(Path.Combine(inner, "In.csproj"), "<Project />")
        File.WriteAllText(Path.Combine(inner, "A.slnx"), """<Solution><Project Path="In.csproj" /><Project Path="../Out.vcxproj" /></Solution>""")
        let r, calls = recording (Ok()) [ inner; "--transitive"; "--restore" ]
        Assert.Empty calls
        Assert.Contains("Not restoring", r.Err))

[<Fact>]
let ``a restore failure reports error codes but none of the output`` () =
    let message =
        Restore.failure "A.sln" 1 [ "error NU1301: Unable to load https://user:s3cret@feed.example/index.json"; "error NU1301: again" ]
    Assert.Contains("NU1301", message)
    Assert.DoesNotContain("s3cret", message)
    Assert.DoesNotContain("feed.example", message)

[<Fact>]
let ``a solution found in a parent folder is scanned but not restored`` () =
    withCwd (fun dir ->
        let sub = Path.Combine(dir, "sub")
        Directory.CreateDirectory sub |> ignore
        Directory.CreateDirectory(Path.Combine(dir, ".git")) |> ignore
        File.WriteAllText(Path.Combine(dir, "In.csproj"), "<Project />")
        File.WriteAllText(Path.Combine(dir, "A.slnx"), """<Solution><Project Path="In.csproj" /></Solution>""")
        let calls = ResizeArray<string>()
        let restore (solution: string) : Microsoft.FSharp.Core.Result<unit, string> =
            calls.Add solution
            Ok()
        let r = runWith restore sub [] [ "--transitive"; "--restore" ]
        Assert.Equal(0, r.Code)
        Assert.Empty calls
        Assert.Contains("Not restoring", r.Err))

[<Fact>]
let ``the dotnet host is found by absolute path`` () =
    let host = (Restore.dotnetPath ()).Value
    Assert.True(Path.IsPathFullyQualified host)
    Assert.True(File.Exists host)

// --color and the environment: which runs get ANSI colour.

let private envOf (pairs: (string * string) list) = fun name -> pairs |> List.tryFind (fst >> (=) name) |> Option.map snd

[<Theory>]
[<InlineData("", "", true, true)>] // a terminal, nothing set
[<InlineData("", "", false, false)>] // redirected, nothing set
[<InlineData("TF_BUILD", "True", false, true)>] // Azure Pipelines agent
[<InlineData("FORCE_COLOR", "1", false, true)>]
[<InlineData("FORCE_COLOR", "0", false, false)>]
[<InlineData("FORCE_COLOR", "", false, false)>]
[<InlineData("NO_COLOR", "1", true, false)>]
[<InlineData("NO_COLOR", "", true, true)>]
let ``auto colour follows the environment and the terminal`` (name: string, value: string, isTerminal: bool, expected: bool) =
    let env = if name = "" then envOf [] else envOf [ name, value ]
    Assert.Equal(expected, Cli.useColor None env isTerminal)

[<Fact>]
let ``NO_COLOR beats TF_BUILD and FORCE_COLOR`` () =
    Assert.False(Cli.useColor None (envOf [ "NO_COLOR", "1"; "TF_BUILD", "True"; "FORCE_COLOR", "1" ]) true)

[<Fact>]
let ``FORCE_COLOR=0 turns colour off even in Azure Pipelines`` () =
    Assert.False(Cli.useColor None (envOf [ "FORCE_COLOR", "0"; "TF_BUILD", "True" ]) true)

[<Fact>]
let ``an empty TF_BUILD does not turn colour on`` () =
    Assert.False(Cli.useColor None (envOf [ "TF_BUILD", "" ]) false)

[<Fact>]
let ``NO_COLOR beats FORCE_COLOR`` () =
    Assert.False(Cli.useColor None (envOf [ "NO_COLOR", "1"; "FORCE_COLOR", "1" ]) false)

[<Fact>]
let ``color always beats NO_COLOR and a redirected stdout`` () =
    Assert.True(Cli.useColor (Some "always") (envOf [ "NO_COLOR", "1" ]) false)

[<Fact>]
let ``color never beats TF_BUILD and a terminal`` () =
    Assert.False(Cli.useColor (Some "never") (envOf [ "TF_BUILD", "True"; "FORCE_COLOR", "1" ]) true)

[<Fact>]
let ``color auto is the default`` () =
    Assert.True(Cli.useColor (Some "AUTO") (envOf [ "TF_BUILD", "True" ]) false)

let private esc = string (char 27)

[<Fact>]
let ``an Azure Pipelines run is coloured`` () =
    let r = Harness.runWith { Harness.defaults with Env = Map [ "TF_BUILD", "True" ] } [ multi; "--radar"; radar ]
    Assert.Equal(0, r.Code)
    Assert.Contains(esc + "[31;1m", r.Out, System.StringComparison.Ordinal)

[<Fact>]
let ``a run that is not on a terminal is plain`` () =
    let r = Harness.runWith Harness.defaults [ multi; "--radar"; radar ]
    Assert.DoesNotContain(esc, r.Out, System.StringComparison.Ordinal)

[<Fact>]
let ``color always colours a redirected run`` () =
    let r = Harness.runWith Harness.defaults [ multi; "--radar"; radar; "--color"; "always" ]
    Assert.Contains(esc + "[31;1m", r.Out, System.StringComparison.Ordinal)

[<Fact>]
let ``a report written to a file is never coloured`` () =
    let file = Path.Combine(Path.GetTempPath(), "depcheck-" + System.Guid.NewGuid().ToString("N") + ".txt")
    try
        let r = Harness.runWith { Harness.defaults with Env = Map [ "TF_BUILD", "True" ] } [ multi; "--radar"; radar; "--color"; "always"; "--out"; file ]
        Assert.Equal(0, r.Code)
        Assert.DoesNotContain(esc, File.ReadAllText file, System.StringComparison.Ordinal)
    finally
        File.Delete file

[<Fact>]
let ``an unknown color value exits 2`` () =
    let r = Harness.runWith Harness.defaults [ multi; "--radar"; radar; "--color"; "sometimes" ]
    Assert.Equal(2, r.Code)
    Assert.Contains("sometimes", r.Err, System.StringComparison.Ordinal)
