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

[<Fact>]
let ``central versions are not pins unless transitive pinning is on`` () =
    let p = ok (ProjectReader.read (path [ "Cpm"; "App"; "App.csproj" ]))
    Assert.True(p.CentralPins.IsEmpty)
    Assert.Equal(None, p.TransitiveFrom)

[<Fact>]
let ``with transitive pinning every central version is a pin`` () =
    Harness.withTempDir (fun dir ->
        System.IO.File.WriteAllText(
            System.IO.Path.Combine(dir, "Directory.Packages.props"),
            """<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
    <LogVersion>8.0.0</LogVersion>
  </PropertyGroup>
  <ItemGroup>
    <PackageVersion Include="Serilog" Version="3.1.1" />
    <PackageVersion Include="Microsoft.Extensions.Logging.Abstractions" Version="$(LogVersion)" />
  </ItemGroup>
</Project>"""
        )
        let csproj = System.IO.Path.Combine(dir, "App.csproj")
        System.IO.File.WriteAllText(
            csproj,
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
<ItemGroup><PackageReference Include="Serilog" /></ItemGroup></Project>"""
        )
        let p = ok (ProjectReader.read csproj)
        Assert.Equal<Map<string, string>>(
            Map [ "Microsoft.Extensions.Logging.Abstractions", "8.0.0"; "Serilog", "3.1.1" ],
            p.CentralPins
        ))

[<Fact>]
let ``reads project references and private assets`` () =
    Harness.withTempDir (fun dir ->
        let file = System.IO.Path.Combine(dir, "App.csproj")
        System.IO.File.WriteAllText(
            file,
            """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net8.0</TargetFramework><LibDir>..\Lib</LibDir></PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Serilog" Version="3.1.1" PrivateAssets="All" />
    <PackageReference Include="Polly" Version="8.4.0"><PrivateAssets>compile; all</PrivateAssets></PackageReference>
    <PackageReference Include="Newtonsoft.Json" Version="13.0.1" PrivateAssets="compile" />
    <ProjectReference Include="$(LibDir)\Lib.csproj" />
    <ProjectReference Include="..\Tools\Tools.csproj"><PrivateAssets>runtime;All</PrivateAssets></ProjectReference>
  </ItemGroup>
</Project>"""
        )
        let p = ok (ProjectReader.read file)
        let sep = string System.IO.Path.DirectorySeparatorChar
        Assert.Equal<ProjectReference list>(
            [ { Include = ".." + sep + "Lib" + sep + "Lib.csproj"; PrivateAssets = false }
              { Include = ".." + sep + "Tools" + sep + "Tools.csproj"; PrivateAssets = true } ],
            p.ProjectReferences
        )
        Assert.Equal<Set<string>>(set [ "polly"; "serilog" ], p.PrivatePackages)
        Assert.DoesNotContain(p.Packages, fun x -> x.Id.EndsWith(".csproj", System.StringComparison.Ordinal)))
