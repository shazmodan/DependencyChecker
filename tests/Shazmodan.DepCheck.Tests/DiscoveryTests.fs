module DiscoveryTests

open System.IO
open Xunit
open Shazmodan.DepCheck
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

let private withTree (f: string -> unit) =
    let dir = Path.Combine(Path.GetTempPath(), "depcheck-" + System.Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory(Path.Combine(dir, "repo", ".git")) |> ignore
    Directory.CreateDirectory(Path.Combine(dir, "repo", "src", "x")) |> ignore
    try f dir finally Directory.Delete(dir, true)

[<Fact>]
let ``findFrom looks in parent folders when the folder has no solution`` () =
    withTree (fun dir ->
        let sln = Path.Combine(dir, "repo", "App.sln")
        File.WriteAllText(sln, "")
        let found, _ = ok (Discovery.findFrom (Path.Combine(dir, "repo", "src", "x")))
        Assert.Equal<string list>([ sln ], found))

[<Fact>]
let ``findFrom does not look above the repository root`` () =
    withTree (fun dir ->
        File.WriteAllText(Path.Combine(dir, "Outside.sln"), "")
        Assert.True(Result.isError (Discovery.findFrom (Path.Combine(dir, "repo", "src", "x")))))

[<Fact>]
let ``findFrom does not look in parent folders outside a repository`` () =
    withTree (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, "loose", "sub")) |> ignore
        File.WriteAllText(Path.Combine(dir, "loose", "Planted.sln"), "")
        Assert.True(Result.isError (Discovery.findFrom (Path.Combine(dir, "loose", "sub")))))

[<Fact>]
let ``findFrom prefers solutions below the folder to ones above`` () =
    withTree (fun dir ->
        File.WriteAllText(Path.Combine(dir, "repo", "App.sln"), "")
        let below = Path.Combine(dir, "repo", "src", "x", "Below.sln")
        File.WriteAllText(below, "")
        let found, _ = ok (Discovery.findFrom (Path.Combine(dir, "repo", "src")))
        Assert.Equal<string list>([ below ], found))
