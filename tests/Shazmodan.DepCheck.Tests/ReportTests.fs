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
