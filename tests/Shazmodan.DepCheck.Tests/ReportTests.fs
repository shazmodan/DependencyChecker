module ReportTests

open System.IO
open Xunit
open Shazmodan.DepCheck
open Fixtures

let private entries () = ok (Radar.parseCsv (File.ReadAllText(path [ "radar.csv" ])))

let private opts: Report.BuildOptions =
    { Filter = { Includes = []; Excludes = []; OnlyRadar = false }
      FailRings = [ "Caution" ] }

let build (o: Report.BuildOptions) (sln: string list) =
    let scans = sln |> List.map (fun s -> ok (Scan.solution false s))
    Report.build o (entries ()) Map.empty (scans |> List.map fst) (scans |> List.collect snd)

let multi () =
    build opts [ for a in [ "A"; "B"; "C" ] -> path [ "Multi"; $"App{a}"; $"App{a}.sln" ] ]

[<Fact>]
let ``by-solution lists each solution with its packages and frameworks`` () =
    let r = multi ()
    Assert.Equal<string list>([ "AppA"; "AppB"; "AppC" ], r.Solutions |> List.map (fun s -> s.Name))
    let b = r.Solutions[1]
    Assert.Equal<string list>([ "Polly"; "Serilog" ], b.Packages |> List.map (fun p -> p.Id))
    Assert.Equal<string list>([ "net6.0" ], b.Frameworks |> List.map (fun f -> f.Moniker))
    Assert.Equal(Some "Caution", b.Frameworks[0].Entry |> Option.map (fun e -> e.Ring))

[<Fact>]
let ``by-package inverts to solutions per version`` () =
    let serilog = (multi ()).Packages |> List.find (fun p -> p.Name = "Serilog")
    Assert.Equal<(string * string list) list>(
        [ "2.12.0", [ "AppB" ]; "3.1.1", [ "AppA"; "AppC" ] ],
        serilog.Versions
    )
    Assert.True serilog.VersionMismatch
    Assert.Equal(Some "Caution", serilog.Entry |> Option.map (fun e -> e.Ring))

[<Fact>]
let ``a package with one version has no mismatch`` () =
    let polly = (multi ()).Packages |> List.find (fun p -> p.Name = "Polly")
    Assert.False polly.VersionMismatch

[<Fact>]
let ``frameworks are listed with the packages view too`` () =
    let r = multi ()
    let f = r.Frameworks |> List.find (fun f -> f.Name = ".NET8")
    Assert.Equal<string list>([ "AppA"; "AppC" ], f.Solutions)

[<Fact>]
let ``flagged counts caution items per solution`` () =
    Assert.Equal(7, (multi ()).Flagged)

[<Fact>]
let ``fail rings are configurable`` () =
    let r = build { opts with FailRings = [ "Assess" ] } [ path [ "Slnx"; "App.slnx" ] ]
    Assert.Equal(1, r.Flagged)

[<Fact>]
let ``default exclusions apply to the report`` () =
    let r = build opts [ path [ "Simple"; "Simple.sln" ] ]
    Assert.DoesNotContain(r.Packages, fun p -> p.Name.StartsWith "Microsoft.")
    let all = build { opts with Filter = { opts.Filter with Includes = [ "all" ] } } [ path [ "Simple"; "Simple.sln" ] ]
    Assert.Contains(all.Packages, fun p -> p.Name = "Microsoft.Extensions.Logging")

[<Fact>]
let ``warnings are carried into the report`` () =
    let r = build opts [ path [ "Broken"; "Broken.sln" ] ]
    Assert.Equal(2, r.Warnings.Length)

[<Fact>]
let ``no radar means no rings and nothing flagged`` () =
    let scans = [ ok (Scan.solution false (path [ "Simple"; "Simple.sln" ])) ]
    let r = Report.build opts [] Map.empty (scans |> List.map fst) []
    Assert.Equal(0, r.Flagged)
    Assert.All(r.Packages, fun p -> Assert.True(p.Entry.IsNone))

let private project (from: TransitiveSource option) (packages: PackageRef list) : ProjectInfo =
    { Path = "App.csproj"
      TargetFrameworks = [ "net8.0" ]
      Packages = packages
      Warnings = []
      ProjectReferences = []
      PrivatePackages = Set.empty
      CentralPins = Map.empty
      TransitiveFrom = from }

let private group (projects: ProjectInfo list) : SolutionInfo =
    { Path = "App.sln"; Name = "App"; Projects = projects; Kind = Solution; Repository = None }

[<Fact>]
let ``a transitive package says whether it came from assets or feeds`` () =
    let direct = { Id = "A"; Version = "1.0.0"; Kind = Direct }
    let viaA = { Id = "B"; Version = "2.0.0"; Kind = Transitive [ "A" ] }
    let fromFeeds = Report.build opts [] Map.empty [ group [ project (Some FromFeeds) [ direct; viaA ] ] ] []
    let fromAssets = Report.build opts [] Map.empty [ group [ project (Some FromAssets) [ direct; viaA ] ] ] []
    let byId (r: Report.Report) id = r.Solutions.Head.Packages |> List.find (fun p -> p.Id = id)
    Assert.Equal(Some FromFeeds, (byId fromFeeds "B").ResolvedFrom)
    Assert.Equal(None, (byId fromFeeds "A").ResolvedFrom)
    Assert.True fromFeeds.Solutions.Head.UsedFeeds
    Assert.Equal(Some FromAssets, (byId fromAssets "B").ResolvedFrom)
    Assert.False fromAssets.Solutions.Head.UsedFeeds
    Assert.Empty fromFeeds.UntrustedFeeds

[<Fact>]
let ``a package found both ways counts as from feeds`` () =
    let direct = { Id = "A"; Version = "1.0.0"; Kind = Direct }
    let viaA = { Id = "B"; Version = "2.0.0"; Kind = Transitive [ "A" ] }
    let r =
        Report.build opts [] Map.empty
            [ group [ project (Some FromAssets) [ direct; viaA ]; { project (Some FromFeeds) [ direct; viaA ] with Path = "Other.csproj" } ] ]
            []
    Assert.Equal(Some FromFeeds, (r.Solutions.Head.Packages |> List.find (fun p -> p.Id = "B")).ResolvedFrom)

// ---- vulnerabilities ----

let private serilogAdvisory =
    ok (
        Vulnerabilities.parsePage
            """{ "serilog": [ { "url": "https://github.com/advisories/GHSA-s", "severity": 2, "versions": "[2.0.0, 3.0.0)" } ] }"""
    )

let private high: Vulnerabilities.Advisory list =
    [ { Version = "2.12.0"; Severity = Vulnerabilities.High; Url = "https://github.com/advisories/GHSA-s" } ]

[<Fact>]
let ``vulnerabilities are not checked unless asked for`` () =
    let r = multi ()
    Assert.Equal(None, r.Vulnerable)
    Assert.All(r.Solutions |> List.collect (fun s -> s.Packages), fun p -> Assert.Empty p.Advisories)

[<Fact>]
let ``withVulnerabilities marks the vulnerable version in each solution and in the package summary`` () =
    let r = multi () |> Report.withVulnerabilities serilogAdvisory
    let serilogIn name =
        (r.Solutions |> List.find (fun s -> s.Name = name)).Packages |> List.find (fun p -> p.Id = "Serilog")
    Assert.Equal<Vulnerabilities.Advisory list>(high, (serilogIn "AppB").Advisories)
    Assert.Empty (serilogIn "AppA").Advisories
    Assert.Equal<Vulnerabilities.Advisory list>(high, (r.Packages |> List.find (fun p -> p.Name = "Serilog")).Advisories)
    Assert.Equal(Some 1, r.Vulnerable)

[<Fact>]
let ``vulnerableAtLeast compares the worst advisory with a severity`` () =
    let r = multi () |> Report.withVulnerabilities serilogAdvisory
    Assert.True(Report.vulnerableAtLeast Vulnerabilities.Low r)
    Assert.True(Report.vulnerableAtLeast Vulnerabilities.High r)
    Assert.False(Report.vulnerableAtLeast Vulnerabilities.Critical r)
    Assert.False(Report.vulnerableAtLeast Vulnerabilities.Low (multi ()))

[<Fact>]
let ``a version that cannot be checked against a package's advisories is a warning`` () =
    let r = multi ()
    let floating =
        { r with
            Solutions =
                r.Solutions
                |> List.map (fun s ->
                    { s with Packages = s.Packages |> List.map (fun p -> if p.Id = "Serilog" then { p with Versions = [ "2.*" ] } else p) }) }
    let checkedReport = Report.withVulnerabilities serilogAdvisory floating
    Assert.Contains(checkedReport.Warnings, fun w -> w.Contains("Serilog 2.*", System.StringComparison.Ordinal))
    Assert.DoesNotContain(checkedReport.Warnings, fun w -> w.Contains("Polly", System.StringComparison.Ordinal))
