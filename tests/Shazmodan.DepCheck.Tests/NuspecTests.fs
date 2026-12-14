module NuspecTests

open Xunit
open Shazmodan.DepCheck

let private nuspec (dependencies: string) =
    $"""<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>Example</id>
    <version>1.0.0</version>
    <dependencies>{dependencies}</dependencies>
  </metadata>
</package>"""

let private depsFor (tfm: string) (xml: string) =
    Fixtures.ok (Nuspec.parse xml)
    |> Nuspec.dependenciesFor tfm
    |> List.map (fun d -> d.Id, string d.Range)

[<Fact>]
let ``picks the dependency group nearest to the target framework`` () =
    let xml =
        nuspec
            """
      <group targetFramework="net8.0"><dependency id="A" version="2.0.0" /></group>
      <group targetFramework=".NETStandard2.0"><dependency id="B" version="1.0.0" /></group>"""
    Assert.Equal<(string * string) list>([ "A", "[2.0.0, )" ], depsFor "net10.0" xml)
    Assert.Equal<(string * string) list>([ "B", "[1.0.0, )" ], depsFor "net472" xml)

[<Fact>]
let ``uses the group without a target framework when none is compatible`` () =
    let xml =
        nuspec
            """
      <group targetFramework="net8.0"><dependency id="A" version="2.0.0" /></group>
      <group><dependency id="Any" version="[1.0.0, 2.0.0)" /></group>"""
    Assert.Equal<(string * string) list>([ "Any", "[1.0.0, 2.0.0)" ], depsFor "net472" xml)

[<Fact>]
let ``a compatible group without dependencies means none, not the fallback`` () =
    let xml =
        nuspec
            """
      <group targetFramework="net8.0" />
      <group><dependency id="Any" version="1.0.0" /></group>"""
    Assert.Empty(depsFor "net10.0" xml)

[<Fact>]
let ``dependencies without groups apply to every framework`` () =
    let xml = nuspec """<dependency id="Flat" version="3.1.0" />"""
    Assert.Equal<(string * string) list>([ "Flat", "[3.1.0, )" ], depsFor "netstandard2.0" xml)

[<Fact>]
let ``a dependency without a version accepts any version`` () =
    let xml = nuspec """<group><dependency id="Loose" /></group>"""
    let deps = Fixtures.ok (Nuspec.parse xml) |> Nuspec.dependenciesFor "net10.0"
    Assert.Equal("Loose", deps.Head.Id)
    Assert.Equal(NuGet.Versioning.VersionRange.All, deps.Head.Range)

[<Fact>]
let ``no dependencies element means no dependencies`` () =
    let xml = """<package><metadata><id>X</id><version>1.0.0</version></metadata></package>"""
    Assert.Empty(depsFor "net10.0" xml)

[<Fact>]
let ``a DTD is refused`` () =
    let xml = """<?xml version="1.0"?><!DOCTYPE package [<!ENTITY x "y">]><package><metadata /></package>"""
    Assert.True(Result.isError (Nuspec.parse xml))

[<Fact>]
let ``an oversized nuspec is refused`` () =
    let xml = nuspec (String.replicate (Nuspec.maxBytes + 1) " ")
    Assert.True(Result.isError (Nuspec.parse xml))

[<Fact>]
let ``an invalid version range is an error`` () =
    Assert.True(Result.isError (Nuspec.parse (nuspec """<dependency id="Bad" version="not-a-version" />""")))
