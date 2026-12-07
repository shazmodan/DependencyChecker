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
