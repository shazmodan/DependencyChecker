/// Which packages flow in through project references, for one target framework (References.build).
module ReferencesTests

open System
open System.IO
open Xunit
open Shazmodan.DepCheck
open Fixtures

let private ordinal = StringComparison.Ordinal
let private root = Path.Combine(Path.GetTempPath(), "depcheck-refs", "repo")
let private at (relative: string) = Path.GetFullPath(Path.Combine(root, relative))

let private project (relative: string) (tfms: string list) (packages: (string * string) list) (refs: ProjectReference list) =
    { Path = at relative
      TargetFrameworks = tfms
      Packages = packages |> List.map (fun (id, v) -> { Id = id; Version = v; Kind = Direct })
      ProjectReferences = refs
      PrivatePackages = Set.empty
      Warnings = []
      CentralPins = Map.empty
      TransitiveFrom = None }

let private ref' (include': string) = { Include = include'; PrivateAssets = false }

/// A reader over fixed projects that records every path it is asked to open.
let private readerOf (projects: ProjectInfo list) =
    let asked = Collections.Generic.List<string>()
    let read (path: string) =
        asked.Add path
        match projects |> List.tryFind (fun p -> p.Path = path) with
        | Some p -> Ok p
        | None -> Error $"Project file not found: {path}"
    read, asked

/// Name and packages of each node, children after their parent.
let rec private flatten (nodes: Resolver.ProjectNode list) =
    nodes |> List.collect (fun n -> (n.Name, n.Packages) :: flatten n.References)

let private app (refs: ProjectReference list) = project "App/App.csproj" [ "net8.0" ] [] refs

[<Fact>]
let ``a referenced project gives its direct packages for its nearest framework`` () =
    let lib =
        { project "Lib/Lib.csproj" [ "netstandard2.0"; "net6.0" ] [ "Serilog", "3.1.1" ] [] with
            Packages =
                [ { Id = "Serilog"; Version = "3.1.1"; Kind = Direct }
                  { Id = "Already.Resolved"; Version = "1.0.0"; Kind = Transitive [ "Serilog" ] } ] }
    let read, _ = readerOf [ lib ]
    let nodes, warnings = References.build read root (app [ ref' "../Lib/Lib.csproj" ]) "net8.0"
    Assert.Equal<(string * (string * string) list) list>([ "Lib.csproj", [ "Serilog", "3.1.1" ] ], flatten nodes)
    Assert.Equal(at "Lib/Lib.csproj" + "|net6.0", nodes.Head.Key)
    Assert.Empty warnings

[<Fact>]
let ``a referenced project with no compatible framework is left out with a warning`` () =
    let read, _ = readerOf [ project "Lib/Lib.csproj" [ "net9.0" ] [ "Serilog", "3.1.1" ] [] ]
    let nodes, warnings = References.build read root (app [ ref' "../Lib/Lib.csproj" ]) "net8.0"
    Assert.Empty nodes
    Assert.Contains(warnings, fun w -> w.Contains("Lib.csproj", ordinal) && w.Contains("net8.0", ordinal))

[<Fact>]
let ``private packages and private references of a referenced project do not flow`` () =
    let lib =
        { project "Lib/Lib.csproj" [ "net8.0" ] [ "Serilog", "3.1.1"; "Analyzers", "1.0.0" ]
              [ { Include = "../Tools/Tools.csproj"; PrivateAssets = true }; ref' "../Core/Core.csproj" ] with
            PrivatePackages = set [ "analyzers" ] }
    let tools = project "Tools/Tools.csproj" [ "net8.0" ] [ "Tool", "1.0.0" ] []
    let core = project "Core/Core.csproj" [ "net8.0" ] [ "Polly", "8.4.0" ] []
    let read, _ = readerOf [ lib; tools; core ]
    let nodes, _ = References.build read root (app [ ref' "../Lib/Lib.csproj" ]) "net8.0"
    Assert.Equal<(string * (string * string) list) list>(
        [ "Lib.csproj", [ "Serilog", "3.1.1" ]; "Core.csproj", [ "Polly", "8.4.0" ] ],
        flatten nodes
    )

[<Fact>]
let ``a private reference of the project itself still flows into it`` () =
    let read, _ = readerOf [ project "Lib/Lib.csproj" [ "net8.0" ] [ "Serilog", "3.1.1" ] [] ]
    let nodes, _ =
        References.build read root (app [ { Include = "../Lib/Lib.csproj"; PrivateAssets = true } ]) "net8.0"
    Assert.Equal<(string * (string * string) list) list>([ "Lib.csproj", [ "Serilog", "3.1.1" ] ], flatten nodes)

[<Theory>]
[<InlineData(@"C:\elsewhere\Lib.csproj")>]
[<InlineData(@"\\server\share\Lib.csproj")>]
[<InlineData("/etc/Lib.csproj")>]
[<InlineData("../../outside/Lib.csproj")>]
[<InlineData("$(Unknown)/Lib.csproj")>]
[<InlineData("Lib\u0000.csproj")>]
let ``a reference that leaves the scan root is never opened`` (include': string) =
    let read, asked = readerOf []
    let nodes, warnings = References.build read root (app [ ref' include' ]) "net8.0"
    Assert.Empty nodes
    Assert.Empty asked
    Assert.Single warnings |> ignore

[<Fact>]
let ``a missing referenced project is a warning`` () =
    let read, _ = readerOf []
    let nodes, warnings = References.build read root (app [ ref' "../Lib/Lib.csproj" ]) "net8.0"
    Assert.Empty nodes
    Assert.Contains(warnings, fun w -> w.StartsWith(at "App/App.csproj" + ":", ordinal) && w.Contains("not found", ordinal))

[<Fact>]
let ``a cycle of references ends with a warning`` () =
    let a = project "A/A.csproj" [ "net8.0" ] [ "X", "1.0.0" ] [ ref' "../B/B.csproj" ]
    let b = project "B/B.csproj" [ "net8.0" ] [ "Y", "1.0.0" ] [ ref' "../A/A.csproj" ]
    let read, _ = readerOf [ a; b ]
    let nodes, warnings = References.build read root (app [ ref' "../A/A.csproj" ]) "net8.0"
    Assert.Equal<(string * (string * string) list) list>([ "A.csproj", [ "X", "1.0.0" ]; "B.csproj", [ "Y", "1.0.0" ] ], flatten nodes)
    Assert.Contains(warnings, fun w -> w.Contains("cycle", ordinal))

[<Fact>]
let ``a reference back to the project itself is a cycle`` () =
    let lib = project "Lib/Lib.csproj" [ "net8.0" ] [ "Serilog", "3.1.1" ] [ ref' "../App/App.csproj" ]
    let consumer = { app [ ref' "../Lib/Lib.csproj" ] with Packages = [ { Id = "Polly"; Version = "8.4.0"; Kind = Direct } ] }
    let read, asked = readerOf [ lib; consumer ]
    let nodes, warnings = References.build read root consumer "net8.0"
    Assert.Equal<(string * (string * string) list) list>([ "Lib.csproj", [ "Serilog", "3.1.1" ] ], flatten nodes)
    Assert.DoesNotContain(at "App/App.csproj", asked)
    Assert.Contains(warnings, fun w -> w.Contains("cycle", ordinal))

[<Fact>]
let ``references nested deeper than the cap are not followed`` () =
    let chain =
        [ for i in 1 .. References.maxDepth + 5 ->
              project $"P{i}/P{i}.csproj" [ "net8.0" ] [ $"Pkg{i}", "1.0.0" ] [ ref' $"../P{i + 1}/P{i + 1}.csproj" ] ]
    let read, _ = readerOf chain
    let nodes, warnings = References.build read root (app [ ref' "../P1/P1.csproj" ]) "net8.0"
    Assert.Equal(References.maxDepth, flatten nodes |> List.length)
    Assert.Contains(warnings, fun w -> w.Contains("nested deeper", ordinal))

[<Fact>]
let ``no more than the cap of referenced projects is followed`` () =
    let libs = [ for i in 0 .. References.maxProjects -> project $"L{i}/L{i}.csproj" [ "net8.0" ] [] [] ]
    let read, asked = readerOf libs
    let consumer = app [ for i in 0 .. References.maxProjects -> ref' $"../L{i}/L{i}.csproj" ]
    let nodes, warnings = References.build read root consumer "net8.0"
    Assert.Equal(References.maxProjects, nodes.Length)
    Assert.Equal(References.maxProjects, asked.Count)
    Assert.Contains(warnings, fun w -> w.StartsWith("Stopped following project references", ordinal))

[<Fact>]
let ``a project reached twice is read once`` () =
    let lib = project "Lib/Lib.csproj" [ "net8.0" ] [] [ ref' "../Core/Core.csproj" ]
    let other = project "Other/Other.csproj" [ "net8.0" ] [] [ ref' "../Core/Core.csproj" ]
    let core = project "Core/Core.csproj" [ "net8.0" ] [ "Polly", "8.4.0" ] []
    let read, asked = readerOf [ lib; other; core ]
    let nodes, _ =
        References.build read root (app [ ref' "../Lib/Lib.csproj"; ref' "../Other/Other.csproj" ]) "net8.0"
    Assert.Equal(2, flatten nodes |> List.filter (fun (n, _) -> n = "Core.csproj") |> List.length)
    Assert.Equal(1, asked |> Seq.filter (fun p -> p = at "Core/Core.csproj") |> Seq.length)

// ---------- with an assets file ----------

[<Fact>]
let ``an assets file gives the packages of a referenced project, brought in by the project`` () =
    Harness.withTempDir (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, "obj")) |> ignore
        File.WriteAllText(
            Path.Combine(dir, "obj", "project.assets.json"),
            """{
  "version": 3,
  "targets": {
    "net8.0": {
      "Contoso.App/1.0.0": { "type": "package", "dependencies": { "Serilog": "3.1.1" } },
      "Serilog/3.1.1": { "type": "package" },
      "Polly/8.4.0": { "type": "package" },
      "Core/1.0.0": { "type": "project", "dependencies": { "Contoso.App": "1.0.0" } },
      "Lib/1.0.0": { "type": "project", "dependencies": { "Core": "1.0.0" } }
    }
  },
  "libraries": {
    "Contoso.App/1.0.0": { "type": "package", "path": "contoso.app/1.0.0" },
    "Serilog/3.1.1": { "type": "package", "path": "serilog/3.1.1" },
    "Polly/8.4.0": { "type": "package", "path": "polly/8.4.0" },
    "Core/1.0.0": { "type": "project", "path": "../Core/Core.csproj", "msbuildProject": "../Core/Core.csproj" },
    "Lib/1.0.0": { "type": "project", "path": "../Lib/Lib.csproj", "msbuildProject": "../Lib/Lib.csproj" }
  },
  "projectFileDependencyGroups": { "net8.0": [ "Polly >= 8.4.0", "Lib >= 1.0.0" ] }
}"""
        )
        let packages =
            ok (Assets.transitive dir [ { Id = "Polly"; Version = "8.4.0"; Kind = Direct } ])
            |> List.map (fun p -> p.Id, p.Version, p.Kind)
        Assert.Equal<(string * string * PackageKind) list>(
            [ "Contoso.App", "1.0.0", Transitive [ "Lib.csproj" ]; "Serilog", "3.1.1", Transitive [ "Lib.csproj" ] ],
            packages
        ))
