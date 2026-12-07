module CliTests

open System.IO
open Xunit
open DependencyChecker
open Fixtures

type Result =
    { Code: int
      Out: string
      Err: string }

let private tempDir () =
    let dir = Path.Combine(Path.GetTempPath(), "depcheck-cwd-" + System.Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    dir

let private runIn (currentDir: string) (configDirs: string list) (argv: string list) : Result =
    let out = new StringWriter()
    let err = new StringWriter()
    let cache = Path.Combine(Path.GetTempPath(), "depcheck-cache-" + System.Guid.NewGuid().ToString("N"))
    let code = Cli.run (fun _ -> Error "offline") [] configDirs cache currentDir false out err (Array.ofList argv)
    { Code = code; Out = out.ToString(); Err = err.ToString() }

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
    Assert.Contains("project.assets.json", r.Err)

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
