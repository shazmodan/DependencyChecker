module RadarTests

open System.IO
open Xunit
open Shazmodan.DepCheck
open Fixtures

let private radar () =
    ok (Radar.parseCsv (File.ReadAllText(path [ "radar.csv" ])))

let private ring (r: RadarEntry option) = r |> Option.map (fun e -> e.Ring)

[<Fact>]
let ``parses the real column layout including multiline quoted descriptions`` () =
    let entries = radar ()
    Assert.Equal(11, entries.Length)
    let polly = entries |> List.find (fun e -> e.Name = "Polly")
    Assert.Equal("languages-and-frameworks", polly.Quadrant)
    Assert.Contains("Second paragraph.", polly.Description)

[<Fact>]
let ``csv without the required columns is an error`` () =
    Assert.True(Result.isError (Radar.parseCsv "foo,bar\n1,2\n"))

[<Fact>]
let ``descriptions become plain text without scripts`` () =
    let serilog = radar () |> List.find (fun e -> e.Name = "Serilog")
    Assert.Equal("Logging library & sinks.", serilog.Description)

[<Theory>]
[<InlineData("Serilog", "Caution")>]
[<InlineData("serilog", "Caution")>]
[<InlineData("Serilog.Sinks.Console", "Caution")>]
[<InlineData("Polly.Core", "Caution")>]
[<InlineData("FsCheck.Xunit.v3", "Assess")>]
let ``default rule: id equals name or starts with name dot`` (id: string, expected: string) =
    Assert.Equal(Some expected, ring (Radar.matchPackage (radar ()) Map.empty id))

[<Theory>]
[<InlineData("Pollyfill")>]
[<InlineData("SerilogX")>]
[<InlineData("Newtonsoft.Json")>]
let ``default rule does not match look-alikes`` (id: string) =
    Assert.Equal(None, Radar.matchPackage (radar ()) Map.empty id)

[<Fact>]
let ``map globs match names that are not package ids`` () =
    let map = Map.ofList [ "Swashbuckle", [ "Swashbuckle.*" ]; "NServiceBus (NSB)", [ "NServiceBus*" ] ]
    Assert.Equal(Some "Caution", ring (Radar.matchPackage (radar ()) map "Swashbuckle.AspNetCore"))
    Assert.Equal(Some "Caution", ring (Radar.matchPackage (radar ()) map "NServiceBus.Transport.Msmq"))
    Assert.Equal(Some "Adopt", ring (Radar.matchPackage (radar ()) (Map.ofList [ "XUnit", [ "xunit*" ] ]) "xunit.v3"))

[<Theory>]
[<InlineData("net6.0", "Caution")>]
[<InlineData("net10.0", "Adopt")>]
[<InlineData("net472", "Caution")>]
let ``target frameworks match radar runtime entries`` (tfm: string, expected: string) =
    Assert.Equal(Some expected, ring (Radar.matchFramework (radar ()) tfm))

[<Fact>]
let ``unknown framework has no match`` () =
    Assert.Equal(None, Radar.matchFramework (radar ()) "net5.0")

[<Fact>]
let ``parses map file`` () =
    let m = ok (Radar.parseMap """{ "Swashbuckle": ["Swashbuckle.*"], "C# Dapper": ["Dapper*"] }""")
    Assert.Equal<string list>([ "Dapper*" ], m["C# Dapper"])

[<Fact>]
let ``malformed map file is an error`` () =
    Assert.True(Result.isError (Radar.parseMap "[1,2"))

[<Theory>]
[<InlineData("https://docs.google.com/spreadsheets/d/ABC123/edit?gid=0#gid=0", "https://docs.google.com/spreadsheets/d/ABC123/export?format=csv&gid=0")>]
[<InlineData("https://docs.google.com/spreadsheets/d/ABC123/edit?gid=42#gid=42", "https://docs.google.com/spreadsheets/d/ABC123/export?format=csv&gid=42")>]
[<InlineData("https://docs.google.com/spreadsheets/d/ABC123/edit", "https://docs.google.com/spreadsheets/d/ABC123/export?format=csv&gid=0")>]
let ``google sheets url is rewritten to the csv export`` (input: string, expected: string) =
    Assert.Equal(expected, ok (Radar.toExportUrl input))

[<Theory>]
[<InlineData("http://docs.google.com/spreadsheets/d/ABC/edit")>]
[<InlineData("https://evil.example.com/spreadsheets/d/ABC/edit")>]
[<InlineData("https://docs.google.com.evil.com/spreadsheets/d/ABC/edit")>]
[<InlineData("https://docs.google.com/document/d/ABC/edit")>]
let ``other urls are rejected`` (input: string) =
    Assert.True(Result.isError (Radar.toExportUrl input))

let private withTempDir f =
    let dir = Path.Combine(Path.GetTempPath(), "depcheck-" + System.Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    try f dir finally Directory.Delete(dir, true)

let private csv = "name,ring,quadrant,isNew,status,description\nSerilog,Caution,Tools,FALSE,,x\n"
let private sheet = "https://docs.google.com/spreadsheets/d/ABC123/edit?gid=0"

[<Fact>]
let ``local csv path is read directly`` () =
    let entries, warnings = ok (Radar.load (fun _ -> Error "no network") "unused" (path [ "radar.csv" ]))
    Assert.Equal(11, entries.Length)
    Assert.Empty warnings

[<Fact>]
let ``url is fetched and cached`` () =
    withTempDir (fun dir ->
        let entries, _ = ok (Radar.load (fun _ -> Ok csv) dir sheet)
        Assert.Single entries |> ignore
        Assert.Single(Directory.GetFiles dir) |> ignore)

[<Fact>]
let ``failed fetch falls back to the cache with a warning`` () =
    withTempDir (fun dir ->
        ok (Radar.load (fun _ -> Ok csv) dir sheet) |> ignore
        let entries, warnings = ok (Radar.load (fun _ -> Error "offline") dir sheet)
        Assert.Single entries |> ignore
        Assert.Single warnings |> ignore)

[<Fact>]
let ``failed fetch without cache is an error`` () =
    withTempDir (fun dir -> Assert.True(Result.isError (Radar.load (fun _ -> Error "offline") dir sheet)))
