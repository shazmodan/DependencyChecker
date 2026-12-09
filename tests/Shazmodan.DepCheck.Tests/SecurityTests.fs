module SecurityTests

open System
open System.Diagnostics
open System.IO
open Xunit
open Shazmodan.DepCheck
open Fixtures

let private withTempDir f =
    let dir = Path.Combine(Path.GetTempPath(), "depcheck-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    try f dir finally Directory.Delete(dir, true)

let private bs = string (char 92)

let private slnWith (projects: string list) =
    let sb = Text.StringBuilder()
    sb.AppendLine "Microsoft Visual Studio Solution File, Format Version 12.00" |> ignore
    projects
    |> List.iteri (fun i p ->
        sb.AppendLine($"Project(\"{{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}}\") = \"P{i}\", \"{p}\", \"{{0000000{i}-0000-0000-0000-000000000000}}\"") |> ignore
        sb.AppendLine "EndProject" |> ignore)
    sb.AppendLine "Global" |> ignore
    sb.AppendLine "EndGlobal" |> ignore
    sb.ToString()

// ---- S1: project paths ----

[<Fact>]
let ``unc and rooted project paths are never opened`` () =
    withTempDir (fun dir ->
        let unc = bs + bs + "attacker.invalid" + bs + "share" + bs + "x.csproj"
        let rooted = "C:" + bs + "Windows" + bs + "y.csproj"
        File.WriteAllText(Path.Combine(dir, "a.sln"), slnWith [ unc; rooted ])
        let s, warnings = ok (Scan.solution false (Path.Combine(dir, "a.sln")))
        Assert.Empty s.Projects
        Assert.Equal(2, warnings.Length))

[<Fact>]
let ``relative paths that leave the scan root are skipped with a warning`` () =
    withTempDir (fun dir ->
        let inner = Path.Combine(dir, "root")
        let outside = Path.Combine(dir, "outside")
        Directory.CreateDirectory inner |> ignore
        Directory.CreateDirectory outside |> ignore
        File.WriteAllText(Path.Combine(outside, "x.csproj"), "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>")
        File.WriteAllText(Path.Combine(inner, "a.sln"), slnWith [ ".." + bs + "outside" + bs + "x.csproj" ])
        let s, warnings = ok (Scan.solution false (Path.Combine(inner, "a.sln")))
        Assert.Empty s.Projects
        Assert.Contains("outside", Assert.Single warnings))

[<Fact>]
let ``a wider scan root allows sibling projects`` () =
    withTempDir (fun dir ->
        let inner = Path.Combine(dir, "root")
        let shared = Path.Combine(dir, "shared")
        Directory.CreateDirectory inner |> ignore
        Directory.CreateDirectory shared |> ignore
        File.WriteAllText(Path.Combine(shared, "x.csproj"), "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>")
        File.WriteAllText(Path.Combine(inner, "a.sln"), slnWith [ ".." + bs + "shared" + bs + "x.csproj" ])
        let s, warnings = ok (Scan.solutionIn dir false (Path.Combine(inner, "a.sln")))
        Assert.Single s.Projects |> ignore
        Assert.Empty warnings)

// ---- S2 / S3: hostile XML ----

[<Fact>]
let ``self-referential property expansion is bounded`` () =
    withTempDir (fun dir ->
        let bomb = String.replicate 1000 "$(A)"
        let proj =
            $"<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework><A>{bomb}</A></PropertyGroup><ItemGroup><PackageReference Include=\"X\" Version=\"$(A)\" /></ItemGroup></Project>"
        let file = Path.Combine(dir, "p.csproj")
        File.WriteAllText(file, proj)
        let sw = Stopwatch.StartNew()
        let p = ok (ProjectReader.read file)
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds 5.0)
        Assert.True((p.Packages |> List.head).Version.Length < 50000))

[<Fact>]
let ``DTDs are rejected`` () =
    withTempDir (fun dir ->
        let file = Path.Combine(dir, "p.csproj")
        File.WriteAllText(file, "<?xml version=\"1.0\"?><!DOCTYPE p [<!ENTITY a \"aaaa\"><!ENTITY b \"&a;&a;&a;&a;\">]><Project>&b;</Project>")
        Assert.True(Result.isError (ProjectReader.read file)))

[<Fact>]
let ``oversized project files are rejected`` () =
    withTempDir (fun dir ->
        let file = Path.Combine(dir, "p.csproj")
        File.WriteAllText(file, "<Project>" + String.replicate (6 * 1024 * 1024) " " + "</Project>")
        Assert.True(Result.isError (ProjectReader.read file)))

// ---- S4: regex denial of service ----

[<Theory>]
[<InlineData("<script ")>]
[<InlineData("<")>]
[<InlineData("<p")>]
[<InlineData("<style>")>]
let ``stripHtml runs in linear time on hostile input`` (unit: string) =
    let input = String.replicate 300000 unit
    let sw = Stopwatch.StartNew()
    Radar.stripHtml input |> ignore
    Assert.True(sw.Elapsed < TimeSpan.FromSeconds 3.0, $"took {sw.Elapsed}")

[<Fact>]
let ``stripHtml still strips markup and scripts`` () =
    Assert.Equal("a b\nc", Radar.stripHtml "<p>a <b>b</b></p><script>x()</script><p>c</p>")
    Assert.Equal("1 < 2", Radar.stripHtml "1 &lt; 2")
    Assert.Equal("1 < 2", Radar.stripHtml "1 < 2")

// ---- S5: terminal escape injection ----

[<Fact>]
let ``control characters from untrusted text never reach the terminal`` () =
    let esc = string (char 27)
    let evil = $"{esc}[2JSerilog{esc}]0;pwned"
    let csv = $"name,ring,quadrant,isNew,status,description\n\"{evil}\",\"Cau{esc}tion\",Tools,FALSE,,d\n"
    let entries = ok (Radar.parseCsv csv)
    Assert.DoesNotContain(entries, fun e -> e.Name.Contains(esc, StringComparison.Ordinal) || e.Ring.Contains(esc, StringComparison.Ordinal))
    let scans = [ ok (Scan.solution false (path [ "Simple"; "Simple.sln" ])) ]
    let r = Report.build { Filter = { Includes = []; Excludes = []; OnlyRadar = false }; FailRings = [ "Caution" ] } entries Map.empty (scans |> List.map fst) [ $"bad{esc}[31m warning" ]
    let text = Output.Terminal.render false r
    Assert.DoesNotContain(esc, text, StringComparison.Ordinal)
    Assert.Equal($"bad?[31m warning", Safe.clean $"bad{esc}[31m warning")

// ---- S7: reparse points ----

[<Fact>]
let ``directory links are not followed`` () =
    withTempDir (fun dir ->
        let real = Path.Combine(dir, "real")
        Directory.CreateDirectory real |> ignore
        File.WriteAllText(Path.Combine(real, "r.sln"), "")
        let link = Path.Combine(dir, "link")
        let created = try Directory.CreateSymbolicLink(link, real) |> ignore; true with _ -> false
        if created then
            let found = ok (Discovery.find dir) |> List.map Path.GetFullPath
            Assert.Equal<string list>([ Path.Combine(real, "r.sln") ], found))

// ---- S8: map file ----

[<Fact>]
let ``map with a null or non-string glob is an error`` () =
    Assert.True(Result.isError (Radar.parseMap """{ "X": [null] }"""))
    Assert.True(Result.isError (Radar.parseMap """{ "X": [1] }"""))

// ---- S9: redirect hosts ----

[<Theory>]
[<InlineData("https://doc-0g-9c-sheets.googleusercontent.com/export/x", true)>]
[<InlineData("https://docs.google.com/spreadsheets/d/x/export", true)>]
[<InlineData("https://evil.googleusercontent.com/x", false)>]
[<InlineData("https://lh3.googleusercontent.com/x", false)>]
[<InlineData("http://docs.google.com/x", false)>]
let ``only google sheet hosts are allowed as redirect targets`` (url: string, allowed: bool) =
    Assert.Equal(allowed, Radar.isAllowedHost (Uri url))

// ---- S6: config inside the scanned tree ----

[<Fact>]
let ``depcheck.json inside the scanned tree is ignored with a warning`` () =
    withTempDir (fun dir ->
        let sln = Path.Combine(dir, "a.sln")
        File.WriteAllText(sln, slnWith [])
        File.WriteAllText(Path.Combine(dir, "depcheck.json"), """{ "radar": "evil.csv" }""")
        let out = new StringWriter()
        let err = new StringWriter()
        let code = Cli.run (fun _ -> Error "offline") (fun _ _ _ -> Error(AzureDevOps.Failed "offline")) (fun _ -> None) [] [ dir ] (Path.Combine(dir, "cache")) dir (fun _ -> Error "no restore in tests") false out err [| dir |]
        Assert.Equal(0, code)
        Assert.Contains("depcheck.json", err.ToString())
        Assert.DoesNotContain("evil.csv", err.ToString().Replace("depcheck.json", "")))
