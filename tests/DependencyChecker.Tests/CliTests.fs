module CliTests

open System.IO
open Xunit
open DependencyChecker
open Fixtures

type Result =
    { Code: int
      Out: string
      Err: string }

let private run (configDirs: string list) (argv: string list) : Result =
    let out = new StringWriter()
    let err = new StringWriter()
    let cache = Path.Combine(Path.GetTempPath(), "depcheck-cache-" + System.Guid.NewGuid().ToString("N"))
    let code = Cli.run (fun _ -> Error "offline") [] configDirs cache false out err (Array.ofList argv)
    { Code = code; Out = out.ToString(); Err = err.ToString() }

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
let ``no arguments exits 2 with usage`` () =
    let r = run [] []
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
