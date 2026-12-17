module OutputTests

open System.IO
open Xunit
open Shazmodan.DepCheck
open Fixtures

let private report () =
    let entries = ok (Radar.parseCsv (File.ReadAllText(path [ "radar.csv" ])))
    let scans = [ for a in [ "A"; "B"; "C" ] -> ok (Scan.solution false (path [ "Multi"; $"App{a}"; $"App{a}.sln" ])) ]
    Report.build
        { Filter = { Includes = []; Excludes = []; OnlyRadar = false }; FailRings = [ "Caution" ] }
        entries
        Map.empty
        (scans |> List.map fst)
        []

let private hostile () : Report.Report =
    let r = report ()
    let evil = "<img src=x onerror=alert(1)>"
    { r with
        Solutions =
            r.Solutions
            |> List.map (fun s -> { s with Name = evil; Packages = s.Packages |> List.map (fun p -> { p with Id = evil }) }) }

// ---- terminal ----

[<Fact>]
let ``terminal shows solutions, packages, versions, rings and frameworks`` () =
    let t = Output.Terminal.render false (report ())
    for expected in [ "AppA"; "AppB"; "Serilog"; "3.1.1"; "2.12.0"; "Caution"; ".NET8"; "net8.0" ] do
        Assert.Contains(expected, t)

[<Fact>]
let ``terminal has no escape codes when color is off`` () =
    Assert.DoesNotContain(string (char 27), Output.Terminal.render false (report ()), System.StringComparison.Ordinal)

[<Fact>]
let ``terminal colors caution when color is on`` () =
    Assert.Contains(string (char 27) + "[31;1mCaution", Output.Terminal.render true (report ()), System.StringComparison.Ordinal)

[<Fact>]
let ``terminal summary says how many are flagged`` () =
    Assert.Contains("7 flagged", Output.Terminal.render false (report ()))

// ---- json ----

[<Fact>]
let ``json has the stable shape`` () =
    use doc = System.Text.Json.JsonDocument.Parse(Output.Json.render (report ()))
    let root = doc.RootElement
    Assert.Equal(3, root.GetProperty("solutions").GetArrayLength())
    let first = (root.GetProperty "solutions")[0]
    Assert.Equal("AppA", first.GetProperty("name").GetString())
    Assert.Equal("net8.0", ((first.GetProperty "targetFrameworks")[0]).GetProperty("moniker").GetString())
    let serilog = (first.GetProperty "packages")[0]
    Assert.Equal("Serilog", serilog.GetProperty("id").GetString())
    Assert.Equal("Caution", serilog.GetProperty("ring").GetString())
    Assert.Equal("direct", serilog.GetProperty("kind").GetString())
    let byPackage = root.GetProperty("packages").EnumerateArray() |> Seq.find (fun p -> p.GetProperty("name").GetString() = "Serilog")
    Assert.True(byPackage.GetProperty("versionMismatch").GetBoolean())
    Assert.Equal(7, root.GetProperty("flagged").GetInt32())

// ---- html ----

[<Fact>]
let ``html has both views, with frameworks per solution`` () =
    let h = Output.Html.render (report ())
    Assert.Contains("id=\"by-solution\"", h)
    Assert.Contains("id=\"by-package\"", h)
    Assert.Contains("net8.0", h)
    Assert.Contains("AppB", h)
    Assert.Contains("mismatch", h)

[<Fact>]
let ``html encodes hostile values`` () =
    let h = Output.Html.render (hostile ())
    Assert.DoesNotContain("<img src=x", h)
    Assert.Contains("&lt;img src=x", h)

[<Fact>]
let ``html is self-contained`` () =
    let h = Output.Html.render (report ())
    Assert.DoesNotContain("http://", h)
    Assert.DoesNotContain("https://", h)
    Assert.DoesNotContain("src=\"", h)
    Assert.DoesNotContain("<link", h)

[<Fact>]
let ``html adapts to narrow screens`` () =
    let h = Output.Html.render (report ())
    Assert.Contains("name=\"viewport\"", h)
    Assert.Contains("@media(max-width:700px)", h)

[<Fact>]
let ``html labels every table cell for the stacked layout`` () =
    let h = Output.Html.render (report ())
    let cells = System.Text.RegularExpressions.Regex.Matches(h, "<td[^>]*>")
    Assert.NotEmpty cells
    for cell in cells do
        Assert.Contains("data-label=\"", cell.Value)

// ---- transitive packages from feeds, and untrusted feeds ----

let private untrusted (url: string) : Report.UntrustedFeed =
    { Url = url
      NamedIn = [ "Shop/api:/src/nuget.config" ]
      Unresolved = [ "Example.Logging" ]
      Reason = None
      HowToTrust = Some(FeedTrust.howToTrust @"C:\Users\you\depcheck.json" false url) }

let private withFeeds () : Report.Report =
    let direct = { Id = "A"; Version = "1.0.0"; Kind = Direct }
    let viaA = { Id = "B"; Version = "2.0.0"; Kind = Transitive [ "A" ] }
    let project: ProjectInfo =
        { Path = "App.csproj"; TargetFrameworks = [ "net8.0" ]; Packages = [ direct; viaA ]; Warnings = []
          ProjectReferences = []; PrivatePackages = Set.empty; CentralPins = Map.empty; TransitiveFrom = Some FromFeeds }
    let r =
        Report.build
            { Filter = { Includes = []; Excludes = []; OnlyRadar = false }; FailRings = [ "Caution" ] }
            [] Map.empty
            [ { Path = "App.sln"; Name = "App"; Projects = [ project ]; Kind = Solution; Repository = None } ]
            []
    { r with
        UntrustedFeeds =
            [ untrusted "https://pkgs.example.net/nuget/v3/index.json"
              { Url = "http://plain.example/index.json"; NamedIn = [ "/repo/nuget.config" ]; Unresolved = []
                Reason = Some "it uses http; depcheck only reads feeds over https"; HowToTrust = None } ] }

[<Fact>]
let ``terminal lists untrusted feeds with how to trust them, and the accuracy note`` () =
    let t = Output.Terminal.render false (withFeeds ())
    for expected in
        [ "Untrusted package feeds (not queried)"
          "https://pkgs.example.net/nuget/v3/index.json"
          "named in: Shop/api:/src/nuget.config"
          "not resolved: Example.Logging"
          "\"trustedFeeds\""
          @"C:\Users\you\depcheck.json"
          "http://plain.example/index.json"
          "can't be trusted: it uses http"
          "resolved from NuGet feeds without a restore" ] do
        Assert.Contains(expected, t, System.StringComparison.Ordinal)

[<Fact>]
let ``terminal cleans control characters in an untrusted feed`` () =
    let r = { withFeeds () with UntrustedFeeds = [ untrusted ("https://evil.example/" + string (char 27) + "[2J") ] }
    Assert.DoesNotContain(string (char 27), Output.Terminal.render false r, System.StringComparison.Ordinal)

[<Fact>]
let ``json has resolvedFrom and untrustedFeeds`` () =
    use doc = System.Text.Json.JsonDocument.Parse(Output.Json.render (withFeeds ()))
    let solutions = doc.RootElement.GetProperty "solutions"
    let solution = solutions[0]
    let pkgs = solution.GetProperty "packages"
    let byId id = pkgs.EnumerateArray() |> Seq.find (fun p -> p.GetProperty("id").GetString() = id)
    Assert.Equal("feeds", (byId "B").GetProperty("resolvedFrom").GetString())
    Assert.Equal(System.Text.Json.JsonValueKind.Null, (byId "A").GetProperty("resolvedFrom").ValueKind)
    Assert.True(solution.GetProperty("transitiveFromFeeds").GetBoolean())
    let feeds = doc.RootElement.GetProperty("untrustedFeeds")
    Assert.Equal(2, feeds.GetArrayLength())
    let first = feeds[0]
    Assert.Equal("https://pkgs.example.net/nuget/v3/index.json", (first.GetProperty("url").GetString()))
    let unresolved = first.GetProperty "unresolved"
    Assert.Equal("Example.Logging", unresolved[0].GetString())
    Assert.True(first.GetProperty("trustable").GetBoolean())
    Assert.Contains("trustedFeeds", first.GetProperty("howToTrust").GetString(), System.StringComparison.Ordinal)
    let second = feeds[1]
    Assert.False(second.GetProperty("trustable").GetBoolean())
    Assert.Contains("http", second.GetProperty("reason").GetString(), System.StringComparison.Ordinal)

[<Fact>]
let ``html shows untrusted feeds encoded and the accuracy note`` () =
    let evil = "https://evil.example/<script>alert(1)</script>"
    let r = { withFeeds () with UntrustedFeeds = [ untrusted evil ] }
    let h = Output.Html.render r
    Assert.Contains("Untrusted package feeds", h, System.StringComparison.Ordinal)
    Assert.DoesNotContain("<script>alert", h, System.StringComparison.Ordinal)
    Assert.Contains("&lt;script&gt;", h, System.StringComparison.Ordinal)
    Assert.Contains("resolved from NuGet feeds without a restore", h, System.StringComparison.Ordinal)

// ---- vulnerabilities ----

let private advisoryUrl = "https://github.com/advisories/GHSA-s"

let private vulnerable () =
    let db =
        ok (
            Vulnerabilities.parsePage
                $$"""{ "serilog": [ { "url": "{{advisoryUrl}}", "severity": 3, "versions": "[2.0.0, 3.0.0)" } ],
                       "polly": [ { "url": "javascript:alert(1)", "severity": 0, "versions": "[0.0.1, )" } ] }"""
        )
    Report.withVulnerabilities db (report ())

[<Fact>]
let ``terminal shows nothing about vulnerabilities unless they were looked up`` () =
    let t = Output.Terminal.render false (report ())
    Assert.DoesNotContain("ulnerab", t)

[<Fact>]
let ``terminal marks vulnerable packages, counts them and lists the advisories`` () =
    let t = Output.Terminal.render false (vulnerable ())
    Assert.Contains("Vulnerabilities", t)
    Assert.Contains("Critical", t)
    Assert.Contains("vulnerable", t)
    Assert.Contains(advisoryUrl, t)
    Assert.Matches(@"Serilog\s+2\.12\.0\s+Critical", t)

[<Fact>]
let ``terminal colours critical and high advisories red`` () =
    Assert.Contains(string (char 27) + "[31;1mCritical", Output.Terminal.render true (vulnerable ()), System.StringComparison.Ordinal)

[<Fact>]
let ``json has the advisories of each package and how many are vulnerable`` () =
    use plain = System.Text.Json.JsonDocument.Parse(Output.Json.render (report ()))
    Assert.Equal(System.Text.Json.JsonValueKind.Null, plain.RootElement.GetProperty("vulnerable").ValueKind)
    use doc = System.Text.Json.JsonDocument.Parse(Output.Json.render (vulnerable ()))
    let root = doc.RootElement
    let appB = root.GetProperty("solutions").EnumerateArray() |> Seq.find (fun s -> s.GetProperty("name").GetString() = "AppB")
    let serilog = appB.GetProperty("packages").EnumerateArray() |> Seq.find (fun p -> p.GetProperty("id").GetString() = "Serilog")
    let advisory = (serilog.GetProperty "vulnerabilities")[0]
    Assert.Equal("2.12.0", advisory.GetProperty("version").GetString())
    Assert.Equal("Critical", advisory.GetProperty("severity").GetString())
    Assert.Equal(advisoryUrl, advisory.GetProperty("url").GetString())
    let summary = root.GetProperty("packages").EnumerateArray() |> Seq.find (fun p -> p.GetProperty("name").GetString() = "Serilog")
    Assert.Equal(1, summary.GetProperty("vulnerabilities").GetArrayLength())
    Assert.True(root.GetProperty("vulnerable").GetInt32() >= 1)

[<Fact>]
let ``html shows nothing about vulnerabilities unless they were looked up`` () =
    let h = Output.Html.render (report ())
    for absent in [ "<th>Vulnerabilities"; "Vulnerable only"; " vulnerable</div>"; "class=\"row vulnerable"; " vulnerable\" data-search" ] do
        Assert.DoesNotContain(absent, h)

[<Fact>]
let ``html links each advisory over https only, and has a vulnerable-only filter`` () =
    let h = Output.Html.render (vulnerable ())
    Assert.Contains($"""<a class="badge Critical" href="{advisoryUrl}" target="_blank" rel="noopener noreferrer" """, h)
    Assert.Contains($"""title="Critical: version 2.12.0, {advisoryUrl}">""", h)
    Assert.Contains("id=\"vulnerable\"", h)
    Assert.Contains(" vulnerable\"", h)
    Assert.DoesNotContain("javascript:", h)
    // every external URL is an advisory link, never a loaded resource
    let urls = System.Text.RegularExpressions.Regex.Matches(h, "https?://[^\"<\s]*")
    Assert.All(urls, fun m -> Assert.Equal(advisoryUrl, m.Value))
    Assert.Contains($"href=\"{advisoryUrl}\"", h)
    Assert.DoesNotContain("src=\"", h)
