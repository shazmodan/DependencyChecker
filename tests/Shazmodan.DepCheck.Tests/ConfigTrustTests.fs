module ConfigTrustTests

open System
open System.IO
open Xunit
open Shazmodan.DepCheck
open Fixtures

let private withTempDir f =
    let dir = Path.Combine(Path.GetTempPath(), "depcheck-" + Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory dir |> ignore
    try f dir finally Directory.Delete(dir, true)

let private emptySln = "Microsoft Visual Studio Solution File, Format Version 12.00\nGlobal\nEndGlobal\n"
let private bs = string (char 92)

let private run (trusted: string list) (untrusted: string list) (argv: string list) =
    let out = new StringWriter()
    let err = new StringWriter()
    let code = Cli.run (fun _ -> Error "offline") (fun _ _ _ -> Error(AzureDevOps.Failed "offline")) (fun _ -> None) trusted untrusted (Path.Combine(Path.GetTempPath(), "dc-cache")) (Path.GetTempPath()) (fun _ -> Error "no restore in tests") false out err (Array.ofList argv)
    code, out.ToString(), err.ToString()

let private radarConfig = $"""{{ "radar": {Text.Json.JsonSerializer.Serialize(path [ "radar.csv" ])} }}"""

[<Fact>]
let ``a config in a folder that contains the scanned tree is ignored`` () =
    withTempDir (fun repo ->
        let sub = Path.Combine(repo, "src")
        Directory.CreateDirectory sub |> ignore
        File.WriteAllText(Path.Combine(sub, "a.sln"), emptySln)
        File.WriteAllText(Path.Combine(repo, "depcheck.json"), radarConfig)
        let code, _, err = run [] [ repo ] [ sub ]
        Assert.Equal(0, code)
        Assert.Contains("Ignoring", err)
        Assert.Contains("No radar configured", err))

[<Fact>]
let ``a config in the scanned folder itself is ignored`` () =
    withTempDir (fun repo ->
        File.WriteAllText(Path.Combine(repo, "a.sln"), emptySln)
        File.WriteAllText(Path.Combine(repo, "depcheck.json"), radarConfig)
        let _, _, err = run [] [ repo ] [ repo ]
        Assert.Contains("Ignoring", err))

[<Fact>]
let ``a trusted (profile) config is honoured even when it contains the scanned tree`` () =
    withTempDir (fun home ->
        let work = Path.Combine(home, "work")
        Directory.CreateDirectory work |> ignore
        File.WriteAllText(Path.Combine(work, "a.sln"), emptySln)
        File.WriteAllText(Path.Combine(home, "depcheck.json"), radarConfig)
        let _, _, err = run [ home ] [] [ work ]
        Assert.DoesNotContain("No radar configured", err)
        Assert.DoesNotContain("Ignoring", err))

[<Fact>]
let ``cwd that is also the trusted profile folder gives no misleading warning`` () =
    withTempDir (fun home ->
        let work = Path.Combine(home, "work")
        Directory.CreateDirectory work |> ignore
        File.WriteAllText(Path.Combine(work, "a.sln"), emptySln)
        File.WriteAllText(Path.Combine(home, "depcheck.json"), radarConfig)
        let _, _, err = run [ home ] [ home ] [ work ]
        Assert.DoesNotContain("Ignoring", err)
        Assert.DoesNotContain("No radar configured", err))

[<Fact>]
let ``a config in an unrelated folder is honoured`` () =
    withTempDir (fun cfg ->
        File.WriteAllText(Path.Combine(cfg, "depcheck.json"), radarConfig)
        let code, _, err = run [] [ cfg ] [ path [ "Multi" ]; "--fail-on-hold" ]
        Assert.Equal(1, code)
        Assert.DoesNotContain("Ignoring", err))

[<Fact>]
let ``a UNC radar path in config is refused`` () =
    withTempDir (fun cfg ->
        let unc = bs + bs + "attacker.invalid" + bs + "share" + bs + "radar.csv"
        File.WriteAllText(Path.Combine(cfg, "depcheck.json"), $"""{{ "radar": {Text.Json.JsonSerializer.Serialize unc} }}""")
        let code, _, err = run [] [ cfg ] [ path [ "Simple" ] ]
        Assert.Equal(0, code)
        Assert.Contains("network path", err)
        Assert.Contains("No radar configured", err))

[<Fact>]
let ``a radar path in config that is not a plain local path is refused on Windows`` () =
    if not (OperatingSystem.IsWindows()) then Assert.Skip "NT and device path prefixes exist only on Windows"
    withTempDir (fun cfg ->
        let nt = bs + "??" + bs + "UNC" + bs + "attacker.invalid" + bs + "share" + bs + "radar.csv"
        File.WriteAllText(Path.Combine(cfg, "depcheck.json"), $"""{{ "radar": {Text.Json.JsonSerializer.Serialize nt} }}""")
        let code, _, err = run [] [ cfg ] [ path [ "Simple" ] ]
        Assert.Equal(0, code)
        Assert.Contains("network path", err)
        Assert.Contains("No radar configured", err))

// ---- scan root for a single solution ----

let private proj = "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"Shared.Pkg\" Version=\"1.0.0\" /></ItemGroup></Project>"

let private slnRef (rel: string) =
    "Microsoft Visual Studio Solution File, Format Version 12.00\n"
    + $"Project(\"{{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}}\") = \"Shared\", \"{rel}\", \"{{00000001-0000-0000-0000-000000000000}}\"\nEndProject\nGlobal\nEndGlobal\n"

[<Fact>]
let ``a single solution may reference sibling projects inside its repo`` () =
    withTempDir (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, ".git")) |> ignore
        Directory.CreateDirectory(Path.Combine(dir, "app")) |> ignore
        Directory.CreateDirectory(Path.Combine(dir, "shared")) |> ignore
        File.WriteAllText(Path.Combine(dir, "shared", "Shared.csproj"), proj)
        File.WriteAllText(Path.Combine(dir, "app", "app.sln"), slnRef (".." + bs + "shared" + bs + "Shared.csproj"))
        let code, out, err = run [] [] [ Path.Combine(dir, "app", "app.sln"); "--format"; "json" ]
        Assert.Equal(0, code)
        Assert.Contains("Shared.Pkg", out)
        Assert.DoesNotContain("outside", err))

[<Fact>]
let ``references that leave the repo are still skipped`` () =
    withTempDir (fun dir ->
        let repo = Path.Combine(dir, "repo")
        Directory.CreateDirectory(Path.Combine(repo, ".git")) |> ignore
        Directory.CreateDirectory(Path.Combine(repo, "app")) |> ignore
        Directory.CreateDirectory(Path.Combine(dir, "elsewhere")) |> ignore
        File.WriteAllText(Path.Combine(dir, "elsewhere", "Shared.csproj"), proj)
        File.WriteAllText(Path.Combine(repo, "app", "app.sln"), slnRef (".." + bs + ".." + bs + "elsewhere" + bs + "Shared.csproj"))
        let _, out, err = run [] [] [ Path.Combine(repo, "app", "app.sln"); "--format"; "json" ]
        Assert.DoesNotContain("Shared.Pkg", out)
        Assert.Contains("outside the scan root", err))

[<Fact>]
let ``without a repo the solution folder is the limit`` () =
    withTempDir (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, "app")) |> ignore
        Directory.CreateDirectory(Path.Combine(dir, "shared")) |> ignore
        File.WriteAllText(Path.Combine(dir, "shared", "Shared.csproj"), proj)
        File.WriteAllText(Path.Combine(dir, "app", "app.sln"), slnRef (".." + bs + "shared" + bs + "Shared.csproj"))
        let _, out, err = run [] [] [ Path.Combine(dir, "app", "app.sln"); "--format"; "json" ]
        Assert.DoesNotContain("Shared.Pkg", out)
        Assert.Contains("outside the scan root", err))

// ---- bidi / line separators ----

[<Fact>]
let ``bidi overrides and line separators are neutralised`` () =
    let text = "a" + string (char 0x202E) + "b" + string (char 0x2028) + "c" + string (char 0x2066) + "d"
    Assert.Equal("a?b?c?d", Safe.clean text)
