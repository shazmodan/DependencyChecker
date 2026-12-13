module ScanTests

open Xunit
open Shazmodan.DepCheck
open Fixtures

let private ids (s: SolutionInfo) =
    s.Projects |> List.collect (fun p -> p.Packages) |> List.map (fun p -> p.Id) |> List.distinct |> List.sort

[<Fact>]
let ``scans sln into projects`` () =
    let s, warnings = ok (Scan.solution false (path [ "Simple"; "Simple.sln" ]))
    Assert.Equal("Simple", s.Name)
    Assert.Equal(1, s.Projects.Length)
    Assert.Empty warnings

[<Fact>]
let ``scans slnx`` () =
    let s, _ = ok (Scan.solution false (path [ "Slnx"; "App.slnx" ]))
    Assert.Equal<string list>([ "FsCheck"; "Swashbuckle.AspNetCore" ], ids s)

[<Fact>]
let ``broken solution yields warnings and still returns the good project`` () =
    let s, warnings = ok (Scan.solution false (path [ "Broken"; "Broken.sln" ]))
    Assert.Equal<string list>([ "Serilog" ], ids s)
    Assert.Equal(2, warnings.Length)

[<Fact>]
let ``transitive adds packages with brought-in-by`` () =
    let s, warnings = ok (Scan.solution true (path [ "Transitive"; "Transitive.sln" ]))
    let all = s.Projects |> List.collect (fun p -> p.Packages)
    let serilog = all |> List.find (fun p -> p.Id = "Serilog")
    Assert.Equal(Transitive [ "Serilog.Sinks.Console" ], serilog.Kind)
    Assert.Contains(all, fun p -> p.Id = "Microsoft.Extensions.Logging.Abstractions")
    Assert.Empty warnings

[<Fact>]
let ``transitive without assets file leaves the project for the feeds`` () =
    let s, warnings = ok (Scan.solution true (path [ "Simple"; "Simple.sln" ]))
    Assert.Empty warnings
    Assert.All(s.Projects, fun p -> Assert.Equal(None, p.TransitiveFrom))

[<Fact>]
let ``non-transitive scan ignores assets file`` () =
    let s, _ = ok (Scan.solution false (path [ "Transitive"; "Transitive.sln" ]))
    Assert.Equal<string list>([ "Serilog.Sinks.Console" ], ids s)
