module ProjectReaderTests

open Xunit
open Shazmodan.DepCheck
open Fixtures

let private pkgs (p: ProjectInfo) =
    p.Packages |> List.map (fun x -> x.Id, x.Version) |> List.sort

[<Fact>]
let ``reads package references and target framework`` () =
    let p = ok (ProjectReader.read (path [ "Simple"; "App"; "App.csproj" ]))
    Assert.Equal<string list>([ "net8.0" ], p.TargetFrameworks)
    Assert.Equal<(string * string) list>(
        [ "Microsoft.Extensions.Logging", "8.0.0"; "Polly", "8.4.0"; "Serilog", "3.1.1" ],
        pkgs p
    )

[<Fact>]
let ``reads multi-targeting`` () =
    let p = ok (ProjectReader.read (path [ "Slnx"; "Core"; "Core.fsproj" ]))
    Assert.Equal<string list>([ "net6.0"; "net10.0" ], p.TargetFrameworks)

[<Fact>]
let ``central package management with override and Directory.Build.props`` () =
    let p = ok (ProjectReader.read (path [ "Cpm"; "App"; "App.csproj" ]))
    Assert.Equal<(string * string) list>(
        [ "Newtonsoft.Json", "13.0.1"; "Polly", "8.4.0"; "Serilog", "3.1.1" ],
        pkgs p
    )

[<Fact>]
let ``legacy project reads packages.config and TargetFrameworkVersion`` () =
    let p = ok (ProjectReader.read (path [ "Legacy"; "Old"; "Old.csproj" ]))
    Assert.Equal<string list>([ "net472" ], p.TargetFrameworks)
    Assert.Equal<(string * string) list>([ "NHibernate", "5.2.0"; "Newtonsoft.Json", "12.0.1" ], pkgs p)

[<Fact>]
let ``project references are not packages`` () =
    let p = ok (ProjectReader.read (path [ "Cpm"; "App"; "App.csproj" ]))
    Assert.DoesNotContain(p.Packages, fun x -> x.Id = "Other")

[<Fact>]
let ``malformed project is an error, not an exception`` () =
    Assert.True(Result.isError (ProjectReader.read (path [ "Broken"; "Bad"; "Bad.csproj" ])))

[<Fact>]
let ``missing project is an error`` () =
    Assert.True(Result.isError (ProjectReader.read (path [ "Broken"; "Missing"; "Missing.csproj" ])))

[<Fact>]
let ``direct packages are marked Direct`` () =
    let p = ok (ProjectReader.read (path [ "Simple"; "App"; "App.csproj" ]))
    Assert.All(p.Packages, fun x -> Assert.Equal(Direct, x.Kind))
