module ReviewFixTests

open System
open System.IO
open Xunit
open Shazmodan.DepCheck
open Fixtures

let private withTempDir f =
    let dir = Path.Combine(Path.GetTempPath(), "depcheck-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    try f dir finally Directory.Delete(dir, true)

let private emptySln = "Microsoft Visual Studio Solution File, Format Version 12.00\nGlobal\nEndGlobal\n"
let private proj (body: string) = $"<Project><PropertyGroup>{body}</PropertyGroup></Project>"
let private runCli (configDirs: string list) (argv: string list) =
    let out = new StringWriter()
    let err = new StringWriter()
    let code = Cli.run (fun _ -> Error "offline") (fun _ _ _ -> Error(AzureDevOps.Failed "offline")) (fun _ -> None) [] configDirs (Path.Combine(Path.GetTempPath(), "dc-cache")) (Path.GetTempPath()) (fun _ -> Error "no restore in tests") false out err (Array.ofList argv)
    code, out.ToString(), err.ToString()

// ---- R1: version ordering ----

[<Theory>]
[<InlineData("9.0", "10.0", -1)>]
[<InlineData("9.0.1", "10.0", -1)>]
[<InlineData("10.0", "9.0.1", 1)>]
[<InlineData("1.0.0-beta", "1.0.0", -1)>]
[<InlineData("1.0.0", "1.0.0-rc.1", 1)>]
[<InlineData("1.0", "1.0.0", 0)>]
[<InlineData("1.0.0-beta.2", "1.0.0-beta.10", -1)>]
[<InlineData("1.0.0-beta", "1.0.0-beta.0", -1)>]
[<InlineData("1.0.0-beta.0", "1.0.0-beta", 1)>]
[<InlineData("2.12.0", "3.1.1", -1)>]
let ``versions order like NuGet`` (a: string, b: string, expected: int) =
    Assert.Equal(expected, sign (Versions.order a b))

[<Fact>]
let ``report lists versions in version order`` () =
    withTempDir (fun dir ->
        for (name, v) in [ "a", "10.0"; "b", "9.0.1"; "c", "1.0.0-beta"; "d", "1.0.0" ] do
            let d = Path.Combine(dir, name)
            Directory.CreateDirectory d |> ignore
            File.WriteAllText(Path.Combine(d, name + ".sln"), emptySln)
            ignore v
        let mk name v : SolutionInfo =
            { Path = Path.Combine(dir, name, name + ".sln"); Name = name
              Projects = [ { Path = "p.csproj"; TargetFrameworks = []; Warnings = []; CentralPins = Map.empty; TransitiveFrom = None
                             ProjectReferences = []; PrivatePackages = Set.empty
                             Packages = [ { Id = "X"; Version = v; Kind = Direct } ] } ]
              Kind = Solution; Repository = None }
        let r =
            Report.build { Filter = { Includes = []; Excludes = []; OnlyRadar = false }; FailRings = [] } [] Map.empty
                [ mk "a" "10.0"; mk "b" "9.0.1"; mk "c" "1.0.0-beta"; mk "d" "1.0.0" ] []
        let versions = (r.Packages |> List.find (fun p -> p.Name = "X")).Versions |> List.map fst
        Assert.Equal<string list>([ "1.0.0-beta"; "1.0.0"; "9.0.1"; "10.0" ], versions))

// ---- R2: isNew / status / quadrant ----

[<Fact>]
let ``radar parses isNew status and quadrant`` () =
    let e = ok (Radar.parseCsv "name,ring,quadrant,isNew,status,description\nPolly,Caution,Tools,TRUE,moved in,d\nSerilog,Adopt,Tools,FALSE,,d\n")
    Assert.True e[0].IsNew
    Assert.Equal("moved in", e[0].Status)
    Assert.False e[1].IsNew

[<Fact>]
let ``json and html surface quadrant isNew and status`` () =
    let entries = ok (Radar.parseCsv "name,ring,quadrant,isNew,status,description\nPolly,Caution,Tools,TRUE,moved in,d\n")
    let scans = [ ok (Scan.solution false (path [ "Simple"; "Simple.sln" ])) ]
    let r = Report.build { Filter = { Includes = []; Excludes = []; OnlyRadar = false }; FailRings = [ "Caution" ] } entries Map.empty (scans |> List.map fst) []
    use doc = Text.Json.JsonDocument.Parse(Output.Json.render r)
    let polly = doc.RootElement.GetProperty("packages").EnumerateArray() |> Seq.find (fun p -> p.GetProperty("name").GetString() = "Polly")
    Assert.True(polly.GetProperty("isNew").GetBoolean())
    Assert.Equal("Tools", polly.GetProperty("quadrant").GetString())
    Assert.Equal("moved in", polly.GetProperty("status").GetString())
    let html = Output.Html.render r
    Assert.Contains("Quadrant: Tools", html)
    Assert.Contains(">new<", html)

// ---- R3: unloadable solutions ----

[<Fact>]
let ``an explicitly given solution that cannot be read exits 2`` () =
    withTempDir (fun dir ->
        let sln = Path.Combine(dir, "bad.sln")
        File.WriteAllText(sln, "this is not a solution file")
        let code, _, err = runCli [] [ sln ]
        Assert.Equal(2, code)
        Assert.Contains("bad.sln", err))

[<Fact>]
let ``when some discovered solutions fail the others are still reported`` () =
    withTempDir (fun dir ->
        for n in [ "good"; "bad" ] do Directory.CreateDirectory(Path.Combine(dir, n)) |> ignore
        File.WriteAllText(Path.Combine(dir, "good", "good.sln"), emptySln)
        File.WriteAllText(Path.Combine(dir, "bad", "bad.sln"), "nonsense")
        let code, out, err = runCli [] [ dir ]
        Assert.Equal(0, code)
        Assert.Contains("good", out)
        Assert.Contains("bad.sln", err))

// ---- R4: unique labels ----

[<Fact>]
let ``same-named solutions in different folders stay separate`` () =
    withTempDir (fun dir ->
        for f in [ "a"; "b" ] do
            Directory.CreateDirectory(Path.Combine(dir, f, "src")) |> ignore
            File.WriteAllText(Path.Combine(dir, f, "src", "App.sln"), emptySln)
        let scans = [ for f in [ "a"; "b" ] -> ok (Scan.solution false (Path.Combine(dir, f, "src", "App.sln"))) ]
        let r = Report.build { Filter = { Includes = []; Excludes = []; OnlyRadar = false }; FailRings = [] } [] Map.empty (scans |> List.map fst) []
        let names = r.Solutions |> List.map (fun s -> s.Name)
        Assert.Equal(2, names |> List.distinct |> List.length))

[<Fact>]
let ``same-named sln and slnx in one folder stay separate`` () =
    withTempDir (fun dir ->
        File.WriteAllText(Path.Combine(dir, "App.sln"), emptySln)
        File.WriteAllText(Path.Combine(dir, "App.slnx"), "<Solution />")
        let scans = [ for f in [ "App.sln"; "App.slnx" ] -> ok (Scan.solution false (Path.Combine(dir, f))) ]
        let r = Report.build { Filter = { Includes = []; Excludes = []; OnlyRadar = false }; FailRings = [] } [] Map.empty (scans |> List.map fst) []
        Assert.Equal(2, r.Solutions |> List.map (fun s -> s.Name) |> List.distinct |> List.length))

// ---- R5: assets across target frameworks ----

[<Fact>]
let ``transitive packages are merged across all target frameworks`` () =
    withTempDir (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, "obj")) |> ignore
        File.WriteAllText(Path.Combine(dir, "obj", "project.assets.json"), """{
          "targets": {
            "net6.0": { "A/1.0.0": { "type": "package", "dependencies": { "B": "1.0.0" } }, "B/1.0.0": { "type": "package" } },
            "net8.0": { "A/2.0.0": { "type": "package", "dependencies": { "B": "2.0.0", "C": "1.0.0" } }, "B/2.0.0": { "type": "package" }, "C/1.0.0": { "type": "package" } }
          } }""")
        let direct = [ { Id = "A"; Version = "2.0.0"; Kind = Direct } ]
        let found = ok (Assets.transitive dir direct)
        Assert.Equal<string list>([ "B"; "C" ], found |> List.map (fun p -> p.Id))
        Assert.Equal("2.0.0", (found |> List.find (fun p -> p.Id = "B")).Version))

// ---- R6: conditions, unresolved TFMs, props chain ----

[<Fact>]
let ``same package with different versions is kept`` () =
    withTempDir (fun dir ->
        let file = Path.Combine(dir, "p.csproj")
        File.WriteAllText(file, """<Project><PropertyGroup><TargetFrameworks>net6.0;net8.0</TargetFrameworks></PropertyGroup>
          <ItemGroup Condition="'$(TargetFramework)'=='net6.0'"><PackageReference Include="X" Version="1.0.0" /></ItemGroup>
          <ItemGroup Condition="'$(TargetFramework)'=='net8.0'"><PackageReference Include="X" Version="2.0.0" /></ItemGroup></Project>""")
        let p = ok (ProjectReader.read file)
        Assert.Equal<string list>([ "1.0.0"; "2.0.0" ], p.Packages |> List.map (fun x -> x.Version)))

[<Fact>]
let ``unresolved target framework gives a warning`` () =
    withTempDir (fun dir ->
        let file = Path.Combine(dir, "p.csproj")
        File.WriteAllText(file, proj "<TargetFramework>$(Unknown)</TargetFramework>")
        let p = ok (ProjectReader.read file)
        Assert.Empty p.TargetFrameworks
        Assert.Contains("Unknown", Assert.Single p.Warnings))

[<Fact>]
let ``Directory.Build.props that imports its parent is followed`` () =
    withTempDir (fun dir ->
        let sub = Path.Combine(dir, "src")
        Directory.CreateDirectory sub |> ignore
        File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), """<Project><ItemGroup><PackageReference Include="FromParent" Version="1.0.0" /></ItemGroup></Project>""")
        File.WriteAllText(Path.Combine(sub, "Directory.Build.props"), """<Project><Import Project="$([MSBuild]::GetPathOfFileAbove(Directory.Build.props, $(MSBuildThisFileDirectory)..))" /></Project>""")
        let file = Path.Combine(sub, "p.csproj")
        File.WriteAllText(file, proj "<TargetFramework>net8.0</TargetFramework>")
        let p = ok (ProjectReader.read file)
        Assert.Contains(p.Packages, fun x -> x.Id = "FromParent"))

// ---- R7: config and --out ----

[<Fact>]
let ``invalid depcheck.json gives a warning`` () =
    withTempDir (fun cfg ->
        File.WriteAllText(Path.Combine(cfg, "depcheck.json"), "{ not json")
        let code, _, err = runCli [ cfg ] [ path [ "Simple" ] ]
        Assert.Equal(0, code)
        Assert.Contains("depcheck.json", err))

[<Fact>]
let ``relative radar path in config is resolved against the config folder`` () =
    withTempDir (fun cfg ->
        File.Copy(path [ "radar.csv" ], Path.Combine(cfg, "my-radar.csv"))
        File.WriteAllText(Path.Combine(cfg, "depcheck.json"), """{ "radar": "my-radar.csv" }""")
        let code, _, _ = runCli [ cfg ] [ path [ "Multi" ]; "--fail-on-hold" ]
        Assert.Equal(1, code))

[<Fact>]
let ``unwritable out path exits 2`` () =
    withTempDir (fun dir ->
        let code, _, err = runCli [] [ path [ "Simple" ]; "--out"; Path.Combine(dir, "missing", "r.txt") ]
        Assert.Equal(2, code)
        Assert.Contains("Could not write", err))

// ---- R8: fail-on-ring alone ----

[<Fact>]
let ``fail-on-ring alone implies fail-on-hold`` () =
    let code, _, _ = runCli [] [ path [ "Multi" ]; "--radar"; path [ "radar.csv" ]; "--fail-on-ring"; "Caution" ]
    Assert.Equal(1, code)

// ---- R9: map matching ----

let private entry name ring : RadarEntry =
    { Name = name; Ring = ring; Quadrant = ""; IsNew = false; Status = ""; Description = "" }

[<Fact>]
let ``the most specific map glob wins regardless of radar order`` () =
    let map = Map.ofList [ "Redis", [ "Microsoft.Extensions.Caching.*" ]; "Caching", [ "Microsoft.Extensions.Caching.StackExchangeRedis" ] ]
    let a = [ entry "Redis" "Caution"; entry "Caching" "Adopt" ]
    let pkg = "Microsoft.Extensions.Caching.StackExchangeRedis"
    Assert.Equal(Some "Caching", Radar.matchPackage a map pkg |> Option.map (fun e -> e.Name))
    Assert.Equal(Some "Caching", Radar.matchPackage (List.rev a) map pkg |> Option.map (fun e -> e.Name))

[<Fact>]
let ``map keys are case-insensitive`` () =
    let m = Map.ofList [ "polly", [ "Resilience.*" ] ]
    Assert.True((Radar.matchPackage [ entry "Polly" "Caution" ] m "Resilience.Core").IsSome)
