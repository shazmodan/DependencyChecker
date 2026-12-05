module DiscoveryTests

open System.IO
open Xunit
open DependencyChecker
open Fixtures

[<Fact>]
let ``a solution file path is used directly`` () =
    let p = path [ "Simple"; "Simple.sln" ]
    Assert.Equal<string list>([ p ], ok (Discovery.find p))

[<Fact>]
let ``a directory is scanned recursively, skipping bin obj node_modules and hidden folders`` () =
    let found = ok (Discovery.find (path [ "Multi" ])) |> List.map Path.GetFileName
    Assert.Equal<string list>([ "AppA.sln"; "AppB.sln"; "AppC.sln" ], found)

[<Fact>]
let ``results are ordered deterministically`` () =
    let a = ok (Discovery.find root)
    let sorted = a |> List.sortWith (fun x y -> System.String.Compare(x, y, System.StringComparison.OrdinalIgnoreCase))
    Assert.Equal<string list>(sorted, a)

[<Fact>]
let ``finds both sln and slnx`` () =
    let found = ok (Discovery.find root) |> List.map Path.GetFileName
    Assert.Contains("App.slnx", found)
    Assert.Contains("Simple.sln", found)

[<Fact>]
let ``dot-git folders are skipped`` () =
    let dir = Path.Combine(Path.GetTempPath(), "depcheck-" + System.Guid.NewGuid().ToString("N"))
    try
        Directory.CreateDirectory(Path.Combine(dir, ".git")) |> ignore
        Directory.CreateDirectory(Path.Combine(dir, "real")) |> ignore
        File.WriteAllText(Path.Combine(dir, ".git", "x.sln"), "")
        File.WriteAllText(Path.Combine(dir, "real", "r.sln"), "")
        let found = ok (Discovery.find dir) |> List.map Path.GetFileName
        Assert.Equal<string list>([ "r.sln" ], found)
    finally
        Directory.Delete(dir, true)

[<Fact>]
let ``missing path is an error`` () =
    Assert.True(Result.isError (Discovery.find (path [ "nope" ])))

[<Fact>]
let ``directory without solutions is an error`` () =
    Assert.True(Result.isError (Discovery.find (path [ "Simple"; "App" ])))
