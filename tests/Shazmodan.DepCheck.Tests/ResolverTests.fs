module ResolverTests

open System
open Xunit
open NuGet.Versioning
open Shazmodan.DepCheck

/// A package version on the fake feed: its dependencies per target framework (None = every framework).
type private Pkg = { Id: string; Version: string; Groups: (string option * (string * string) list) list }

let private pkg id version deps =
    { Id = id; Version = version; Groups = [ None, deps ] }

/// A feed over a fixed package list. Records every package id it is asked about.
let private feedOf (packages: Pkg list) =
    let asked = Collections.Generic.List<string>()
    let feed: Resolver.Feed =
        { Versions =
            fun id ->
                asked.Add id
                match packages |> List.filter (fun p -> String.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) with
                | [] -> Error $"{id} is not on the feed"
                | ps -> Ok(ps |> List.map (fun p -> NuGetVersion.Parse p.Version))
          Groups =
            fun id version ->
                packages
                |> List.tryFind (fun p ->
                    String.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase) && NuGetVersion.Parse p.Version = version)
                |> Option.map (fun p ->
                    p.Groups
                    |> List.map (fun (tfm, deps) ->
                        ({ TargetFramework = tfm
                           Dependencies = deps |> List.map (fun (i, r) -> { Id = i; Range = VersionRange.Parse r }) }
                        : Nuspec.Group)))
                |> function
                    | Some g -> Ok g
                    | None -> Error $"{id} {version} is not on the feed" }
    feed, asked

let private direct (id: string) (version: string) : PackageRef = { Id = id; Version = version; Kind = Direct }

let private resolve feed tfms directs =
    Resolver.resolve feed Resolver.defaultLimits tfms directs Map.empty

let private summary (o: Resolver.Outcome) =
    o.Packages |> List.map (fun p -> p.Id, p.Version, p.BroughtInBy)

[<Fact>]
let ``resolves the chain behind a direct package`` () =
    let feed, _ =
        feedOf
            [ pkg "Serilog.Sinks.Console" "5.0.1" [ "Serilog", "3.1.1" ]
              pkg "Serilog" "3.1.1" [ "Microsoft.Extensions.Logging.Abstractions", "8.0.0" ]
              pkg "Microsoft.Extensions.Logging.Abstractions" "8.0.0" [] ]
    let o = resolve feed [ "net8.0" ] [ direct "Serilog.Sinks.Console" "5.0.1" ]
    Assert.Equal<(string * string * string list) list>(
        [ "Microsoft.Extensions.Logging.Abstractions", "8.0.0", [ "Serilog.Sinks.Console" ]
          "Serilog", "3.1.1", [ "Serilog.Sinks.Console" ] ],
        summary o
    )
    Assert.Empty o.Warnings

[<Fact>]
let ``picks the lowest version that satisfies a range`` () =
    let feed, _ =
        feedOf [ pkg "App.Lib" "1.0.0" [ "B", "1.5.0" ]; pkg "B" "1.0.0" []; pkg "B" "1.6.0" []; pkg "B" "2.0.0" [] ]
    let o = resolve feed [ "net8.0" ] [ direct "App.Lib" "1.0.0" ]
    Assert.Equal<(string * string * string list) list>([ "B", "1.6.0", [ "App.Lib" ] ], summary o)

[<Fact>]
let ``a floating direct version takes the highest match and skips pre-releases`` () =
    let feed, _ =
        feedOf
            [ pkg "A" "1.0.0" [ "B", "1.0.0" ]
              pkg "A" "1.4.0" [ "B", "2.0.0" ]
              pkg "A" "1.5.0-beta" [ "B", "3.0.0" ]
              pkg "B" "1.0.0" []
              pkg "B" "2.0.0" []
              pkg "B" "3.0.0" [] ]
    let o = resolve feed [ "net8.0" ] [ direct "A" "1.*" ]
    Assert.Equal<(string * string * string list) list>([ "B", "2.0.0", [ "A" ] ], summary o)

[<Fact>]
let ``a direct reference wins over a transitive one and is not listed as transitive`` () =
    let feed, _ =
        feedOf [ pkg "A" "1.0.0" [ "B", "2.0.0" ]; pkg "B" "1.0.0" []; pkg "B" "2.0.0" [] ]
    let o = resolve feed [ "net8.0" ] [ direct "A" "1.0.0"; direct "B" "1.0.0" ]
    Assert.Empty(summary o)
    Assert.Contains(o.Warnings, fun w -> w.Contains("downgrade", StringComparison.Ordinal) && w.Contains("B 1.0.0", StringComparison.Ordinal))

[<Fact>]
let ``the nearer dependency wins over a deeper one`` () =
    // A -> C 1.0 at depth 1; A -> B -> C 2.0 at depth 2
    let feed, _ =
        feedOf
            [ pkg "A" "1.0.0" [ "B", "1.0.0"; "C", "1.0.0" ]
              pkg "B" "1.0.0" [ "C", "2.0.0" ]
              pkg "C" "1.0.0" []
              pkg "C" "2.0.0" [] ]
    let o = resolve feed [ "net8.0" ] [ direct "A" "1.0.0" ]
    Assert.Equal<(string * string * string list) list>(
        [ "B", "1.0.0", [ "A" ]; "C", "1.0.0", [ "A" ] ],
        summary o
    )

[<Fact>]
let ``cousins at the same depth take the highest of their lowest versions`` () =
    let feed, _ =
        feedOf
            [ pkg "A" "1.0.0" [ "C", "1.0.0" ]
              pkg "B" "1.0.0" [ "C", "1.5.0" ]
              pkg "C" "1.0.0" []
              pkg "C" "1.5.0" []
              pkg "C" "3.0.0" [] ]
    let o = resolve feed [ "net8.0" ] [ direct "A" "1.0.0"; direct "B" "1.0.0" ]
    Assert.Equal<(string * string * string list) list>([ "C", "1.5.0", [ "A"; "B" ] ], summary o)
    Assert.Empty o.Warnings

[<Fact>]
let ``uses the dependency group for each target framework and merges them`` () =
    let feed, _ =
        feedOf
            [ { Id = "A"
                Version = "1.0.0"
                Groups = [ Some "net8.0", [ "Modern", "1.0.0" ]; Some "netstandard2.0", [ "Legacy", "1.0.0" ] ] }
              pkg "Modern" "1.0.0" []
              pkg "Legacy" "1.0.0" [] ]
    Assert.Equal<(string * string * string list) list>(
        [ "Modern", "1.0.0", [ "A" ] ],
        summary (resolve feed [ "net8.0" ] [ direct "A" "1.0.0" ])
    )
    Assert.Equal<(string * string * string list) list>(
        [ "Legacy", "1.0.0", [ "A" ]; "Modern", "1.0.0", [ "A" ] ],
        summary (resolve feed [ "net8.0"; "net472" ] [ direct "A" "1.0.0" ])
    )

[<Fact>]
let ``with several target frameworks the highest version is shown`` () =
    let feed, _ =
        feedOf
            [ { Id = "A"
                Version = "1.0.0"
                Groups = [ Some "net8.0", [ "B", "2.0.0" ]; Some "netstandard2.0", [ "B", "1.0.0" ] ] }
              pkg "B" "1.0.0" []
              pkg "B" "2.0.0" [] ]
    let o = resolve feed [ "net472"; "net8.0" ] [ direct "A" "1.0.0" ]
    Assert.Equal<(string * string * string list) list>([ "B", "2.0.0", [ "A" ] ], summary o)

[<Fact>]
let ``a dependency cycle ends`` () =
    let feed, _ =
        feedOf [ pkg "A" "1.0.0" [ "B", "1.0.0" ]; pkg "B" "1.0.0" [ "C", "1.0.0" ]; pkg "C" "1.0.0" [ "B", "1.0.0" ] ]
    let o = resolve feed [ "net8.0" ] [ direct "A" "1.0.0" ]
    Assert.Equal<(string * string * string list) list>(
        [ "B", "1.0.0", [ "A" ]; "C", "1.0.0", [ "A" ] ],
        summary o
    )

[<Fact>]
let ``a package missing from the feeds is a warning and the rest is still resolved`` () =
    let feed, _ = feedOf [ pkg "A" "1.0.0" [ "Gone", "1.0.0"; "B", "1.0.0" ]; pkg "B" "1.0.0" [] ]
    let o = resolve feed [ "net8.0" ] [ direct "A" "1.0.0" ]
    Assert.Equal<(string * string * string list) list>([ "B", "1.0.0", [ "A" ] ], summary o)
    Assert.Contains(o.Warnings, fun w -> w.Contains("Gone", StringComparison.Ordinal))

[<Fact>]
let ``no version that satisfies the range is a warning`` () =
    let feed, _ = feedOf [ pkg "A" "1.0.0" [ "B", "[5.0.0, 6.0.0)" ]; pkg "B" "1.0.0" [] ]
    let o = resolve feed [ "net8.0" ] [ direct "A" "1.0.0" ]
    Assert.Empty(summary o)
    Assert.Contains(o.Warnings, fun w -> w.StartsWith("No version of B", StringComparison.Ordinal))

[<Fact>]
let ``a direct package without a version is a warning`` () =
    let feed, asked = feedOf [ pkg "A" "1.0.0" [] ]
    let o = resolve feed [ "net8.0" ] [ direct "A" "" ]
    Assert.Empty(summary o)
    Assert.Empty asked
    Assert.Contains(o.Warnings, fun w -> w.StartsWith("A has no usable version", StringComparison.Ordinal))

[<Fact>]
let ``a central pin decides a transitive version`` () =
    let feed, _ =
        feedOf [ pkg "A" "1.0.0" [ "B", "1.0.0" ]; pkg "B" "1.0.0" []; pkg "B" "1.2.0" []; pkg "B" "2.0.0" [] ]
    let o = Resolver.resolve feed Resolver.defaultLimits [ "net8.0" ] [ direct "A" "1.0.0" ] (Map [ "B", "1.2.0"; "Unused", "9.0.0" ])
    Assert.Equal<(string * string * string list) list>([ "B", "1.2.0", [ "A" ] ], summary o)

[<Fact>]
let ``the package limit stops resolution with a warning`` () =
    let chain = [ for i in 0..9 -> pkg $"P{i}" "1.0.0" (if i < 9 then [ $"P{i + 1}", "1.0.0" ] else []) ]
    let feed, _ = feedOf chain
    let o = Resolver.resolve feed { Resolver.defaultLimits with MaxPackages = 4 } [ "net8.0" ] [ direct "P0" "1.0.0" ] Map.empty
    Assert.Equal(3, o.Packages.Length)
    Assert.Contains(o.Warnings, fun w -> w.Contains("incomplete", StringComparison.Ordinal))

[<Fact>]
let ``the depth limit stops resolution with a warning`` () =
    let chain = [ for i in 0..9 -> pkg $"P{i}" "1.0.0" (if i < 9 then [ $"P{i + 1}", "1.0.0" ] else []) ]
    let feed, _ = feedOf chain
    let o = Resolver.resolve feed { Resolver.defaultLimits with MaxDepth = 3 } [ "net8.0" ] [ direct "P0" "1.0.0" ] Map.empty
    Assert.Equal<string list>([ "P1"; "P2"; "P3" ], o.Packages |> List.map (fun p -> p.Id))
    Assert.Contains(o.Warnings, fun w -> w.Contains("incomplete", StringComparison.Ordinal))

[<Fact>]
let ``each package version is fetched once`` () =
    let feed, asked =
        feedOf [ pkg "A" "1.0.0" [ "C", "1.0.0" ]; pkg "B" "1.0.0" [ "C", "1.0.0" ]; pkg "C" "1.0.0" [] ]
    resolve feed [ "net8.0"; "net472" ] [ direct "A" "1.0.0"; direct "B" "1.0.0" ] |> ignore
    Assert.Equal<string list>([ "A"; "B"; "C" ], asked |> List.ofSeq)

[<Fact>]
let ``feed resolution gives what the assets file gives on the Transitive fixture`` () =
    // a fake feed built from the fixture's own restore output
    let dir = Fixtures.path [ "Transitive"; "App" ]
    use doc = Text.Json.JsonDocument.Parse(IO.File.ReadAllText(IO.Path.Combine(dir, "obj", "project.assets.json")))
    let packages =
        [ for target in doc.RootElement.GetProperty("targets").EnumerateObject() do
              for lib in target.Value.EnumerateObject() ->
                  let i = lib.Name.LastIndexOf '/'
                  let deps =
                      match lib.Value.TryGetProperty "dependencies" with
                      | true, d -> [ for x in d.EnumerateObject() -> x.Name, x.Value.GetString() ]
                      | _ -> []
                  pkg (lib.Name.Substring(0, i)) (lib.Name.Substring(i + 1)) deps ]
        |> List.distinctBy (fun p -> p.Id, p.Version)
    let feed, _ = feedOf packages
    let project = Fixtures.ok (ProjectReader.read (IO.Path.Combine(dir, "App.csproj")))
    let fromAssets =
        Fixtures.ok (Assets.transitive dir project.Packages)
        |> List.map (fun p -> p.Id, p.Version, (match p.Kind with Transitive v -> List.sort v | Direct -> []))
    let fromFeeds = resolve feed project.TargetFrameworks project.Packages
    Assert.NotEmpty fromAssets
    Assert.Equal<(string * string * string list) list>(fromAssets, summary fromFeeds)
    Assert.Empty fromFeeds.Warnings

[<Fact>]
let ``a pinned package is walked as a top-level dependency`` () =
    // A -> P 1.0 (pinned) -> Q 1.0; A -> M -> Q 2.0. Pinned P sits at the top, so its Q is nearer and wins.
    let feed, _ =
        feedOf
            [ pkg "A" "1.0.0" [ "P", "1.0.0"; "M", "1.0.0" ]
              pkg "P" "1.0.0" [ "Q", "1.0.0" ]
              pkg "M" "1.0.0" [ "Q", "2.0.0" ]
              pkg "Q" "1.0.0" []
              pkg "Q" "2.0.0" [] ]
    let o = Resolver.resolve feed Resolver.defaultLimits [ "net8.0" ] [ direct "A" "1.0.0" ] (Map [ "P", "1.0.0" ])
    Assert.Equal<(string * string * string list) list>(
        [ "M", "1.0.0", [ "A" ]; "P", "1.0.0", [ "A" ]; "Q", "1.0.0", [ "A" ] ],
        summary o
    )

[<Fact>]
let ``a pin for a package that is not in the graph is not listed`` () =
    let feed, _ = feedOf [ pkg "A" "1.0.0" []; pkg "Unused" "9.0.0" [] ]
    let o = Resolver.resolve feed Resolver.defaultLimits [ "net8.0" ] [ direct "A" "1.0.0" ] (Map [ "Unused", "9.0.0" ])
    Assert.Empty(summary o)

[<Fact>]
let ``a direct package referenced with several versions uses the highest, whatever the order, with a warning`` () =
    let feed, _ =
        feedOf [ pkg "A" "1.0.0" [ "B", "1.0.0" ]; pkg "A" "2.0.0" [ "B", "2.0.0" ]; pkg "B" "1.0.0" []; pkg "B" "2.0.0" [] ]
    for directs in [ [ direct "A" "1.0.0"; direct "A" "2.0.0" ]; [ direct "A" "2.0.0"; direct "A" "1.0.0" ] ] do
        let o = resolve feed [ "net8.0" ] directs
        Assert.Equal<(string * string * string list) list>([ "B", "2.0.0", [ "A" ] ], summary o)
        Assert.Contains(o.Warnings, fun w -> w.Contains("several versions", StringComparison.Ordinal))

// ---------- project references ----------

let private node name packages references : Resolver.ProjectNode =
    { Key = name; Name = name; Packages = packages; References = references }

let private resolveWith feed tfms directs (projects: string -> Resolver.ProjectNode list) =
    Resolver.resolveWith projects feed Resolver.defaultLimits tfms directs Map.empty

[<Fact>]
let ``packages of a referenced project flow in as transitive, brought in by the project`` () =
    let feed, _ =
        feedOf [ pkg "Contoso.App" "1.0.0" [ "Serilog", "3.1.1" ]; pkg "Serilog" "3.1.1" []; pkg "Polly" "8.4.0" [] ]
    let lib = node "Lib.csproj" [ "Contoso.App", "1.0.0"; "Polly", "8.4.0" ] []
    let o = resolveWith feed [ "net8.0" ] [ direct "Polly" "8.4.0" ] (fun _ -> [ lib ])
    Assert.Equal<(string * string * string list) list>(
        [ "Contoso.App", "1.0.0", [ "Lib.csproj" ]; "Serilog", "3.1.1", [ "Lib.csproj" ] ],
        summary o
    )
    Assert.Empty o.Warnings

[<Fact>]
let ``a package of a referenced project is nearer than a dependency of a dependency`` () =
    let feed, _ =
        feedOf
            [ pkg "A" "1.0.0" [ "B", "1.0.0" ]
              pkg "B" "1.0.0" [ "X", "2.0.0" ]
              pkg "X" "1.0.0" []
              pkg "X" "2.0.0" [] ]
    let o = resolveWith feed [ "net8.0" ] [ direct "A" "1.0.0" ] (fun _ -> [ node "Lib.csproj" [ "X", "1.0.0" ] [] ])
    Assert.Equal<(string * string * string list) list>(
        [ "B", "1.0.0", [ "A" ]; "X", "1.0.0", [ "A"; "Lib.csproj" ] ],
        summary o
    )
    Assert.Contains(o.Warnings, fun w -> w.StartsWith("Package downgrade: X 1.0.0", StringComparison.Ordinal))

[<Fact>]
let ``references are followed through nested projects`` () =
    let feed, _ = feedOf [ pkg "C" "1.0.0" [ "D", "1.0.0" ]; pkg "D" "1.0.0" [] ]
    let core = node "Core.csproj" [ "C", "1.0.0" ] []
    let o = resolveWith feed [ "net8.0" ] [] (fun _ -> [ node "Lib.csproj" [] [ core ] ])
    Assert.Equal<(string * string * string list) list>(
        [ "C", "1.0.0", [ "Lib.csproj" ]; "D", "1.0.0", [ "Lib.csproj" ] ],
        summary o
    )

[<Fact>]
let ``each target framework gets the referenced project's packages for that framework`` () =
    let feed, _ = feedOf [ pkg "Old" "1.0.0" []; pkg "New" "1.0.0" [] ]
    let projects tfm =
        [ node "Lib.csproj" [ (if tfm = "net472" then "Old" else "New"), "1.0.0" ] [] ]
    let o = resolveWith feed [ "net472"; "net8.0" ] [] projects
    Assert.Equal<(string * string * string list) list>(
        [ "New", "1.0.0", [ "Lib.csproj" ]; "Old", "1.0.0", [ "Lib.csproj" ] ],
        summary o
    )
