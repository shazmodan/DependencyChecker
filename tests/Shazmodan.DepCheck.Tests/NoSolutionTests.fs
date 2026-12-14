/// Scan roots without any .sln/.slnx are read project by project.
module NoSolutionTests

open System.IO
open Xunit
open Fixtures
open Harness

let private ordinal = System.StringComparison.Ordinal

[<Fact>]
let ``a folder with only project files is reported as one projects group`` () =
    let r = runWith defaults [ path [ "NoSolution" ]; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    use doc = json r
    let groups = doc.RootElement.GetProperty "solutions"
    Assert.Equal(1, groups.GetArrayLength())
    Assert.Equal("NoSolution (no solution)", groups[0].GetProperty("name").GetString())
    Assert.Equal("projects", groups[0].GetProperty("kind").GetString())
    let ids = [ for p in groups[0].GetProperty("packages").EnumerateArray() -> p.GetProperty("id").GetString() ]
    Assert.Equal<string list>([ "Polly"; "Serilog" ], ids)

[<Fact>]
let ``a root with a solution keeps reading only the projects it lists`` () =
    let r = runWith defaults [ path [ "Unlisted" ]; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    use doc = json r
    let groups = doc.RootElement.GetProperty "solutions"
    Assert.Equal(1, groups.GetArrayLength())
    Assert.Equal("solution", groups[0].GetProperty("kind").GetString())
    Assert.DoesNotContain("Extra.Only.Package", r.Out, ordinal)

[<Fact>]
let ``the terminal output names the projects group`` () =
    let r = runWith defaults [ path [ "NoSolution" ] ]
    Assert.Equal(0, r.Code)
    Assert.Contains("NoSolution (no solution)", r.Out, ordinal)

[<Fact>]
let ``transitive restores each project that lacks assets`` () =
    let restore, calls = recordingRestore ()
    let r = runWith { defaults with Restore = restore } [ path [ "NoSolution" ]; "--transitive"; "--restore" ]
    Assert.Equal(0, r.Code)
    Assert.Equal<string list>([ "Lib.csproj"; "Tool.fsproj" ], calls ())

[<Fact>]
let ``no-restore skips the project restore`` () =
    let restore, calls = recordingRestore ()
    runWith { defaults with Restore = restore } [ path [ "NoSolution" ]; "--transitive"; "--no-restore" ] |> ignore
    Assert.Empty(calls ())

[<Fact>]
let ``a project found in a parent folder is scanned but not restored`` () =
    withTempDir (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, ".git")) |> ignore
        let sub = Path.Combine(dir, "Lib", "Properties")
        Directory.CreateDirectory sub |> ignore
        File.Copy(path [ "NoSolution"; "Lib"; "Lib.csproj" ], Path.Combine(dir, "Lib", "Lib.csproj"))
        let restore, calls = recordingRestore ()
        let r = runWith { defaults with Restore = restore; CurrentDir = sub } [ "--transitive"; "--restore" ]
        Assert.Equal(0, r.Code)
        Assert.Contains("Serilog", r.Out, ordinal)
        Assert.Empty(calls ())
        Assert.Contains("Not restoring", r.Err, ordinal))

[<Fact>]
let ``html for a single projects group gets a safe default file name`` () =
    withTempDir (fun dir ->
        let r = runWith { defaults with CurrentDir = dir } [ path [ "NoSolution" ]; "--format"; "html" ]
        Assert.Equal(0, r.Code)
        Assert.True(File.Exists(Path.Combine(dir, "NoSolution (no solution)-depcheck.html"))))
