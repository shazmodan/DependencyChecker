/// --transitive without a restore: transitive packages resolved from trusted NuGet feeds, through Cli.run.
module FeedResolutionTests

open System
open System.IO
open System.Text.Json
open Xunit
open Shazmodan.DepCheck
open Harness
open AzureDevOpsTests

let private ordinal = StringComparison.Ordinal
let private orgBase = "https://api.nuget.org/v3-flatcontainer/"
let private internalFeed = "https://pkgs.example.net/nuget/v3/index.json"
let private internalBase = "https://pkgs.example.net/nuget/v3/flat/"
let private serverFeed = "https://ado.example/Coll/_packaging/Main/nuget/v3/index.json"
let private serverBase = "https://ado.example/Coll/_packaging/Main/nuget/v3/flat/"

let private serviceIndex (b: string) =
    $"""{{ "version": "3.0.0", "resources": [ {{ "@id": "{b}", "@type": "PackageBaseAddress/3.0.0" }} ] }}"""

let private nuspec (deps: (string * string) list) =
    let d = deps |> List.map (fun (id, v) -> $"""<dependency id="{id}" version="{v}" />""") |> String.concat ""
    $"""<package><metadata><id>x</id><version>1.0.0</version><dependencies><group targetFramework="net8.0">{d}</group></dependencies></metadata></package>"""

/// Puts a package version on a fake feed.
let private publish (s: FakeServer) (baseUrl: string) (id: string) (version: string) (deps: (string * string) list) =
    let lower = id.ToLowerInvariant()
    s.Set($"{baseUrl}{lower}/index.json", $"""{{ "versions": [ "{version}" ] }}""")
    s.Set($"{baseUrl}{lower}/{version}/{lower}.nuspec", nuspec deps)

/// nuget.org with Contoso.App 1.0.0 -> Serilog 3.1.1 and Example.Logging 2.0.0.
let private nugetOrg () =
    let s = FakeServer()
    s.Set(FeedTrust.nugetOrg, serviceIndex orgBase)
    publish s orgBase "Contoso.App" "1.0.0" [ "Serilog", "3.1.1"; "Example.Logging", "2.0.0" ]
    publish s orgBase "Serilog" "3.1.1" []
    s

let private csproj =
    """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
<ItemGroup><PackageReference Include="Contoso.App" Version="1.0.0" /></ItemGroup></Project>"""

/// Example.* comes only from the internal feed.
let private nugetConfig =
    $"""<configuration><packageSources><add key="Internal" value="{internalFeed}" /></packageSources>
<packageSourceMapping>
  <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  <packageSource key="Internal"><package pattern="Example.*" /></packageSource>
</packageSourceMapping></configuration>"""

let private project (dir: string) (withConfig: bool) =
    Directory.CreateDirectory(Path.Combine(dir, "App")) |> ignore
    File.WriteAllText(Path.Combine(dir, "App", "App.csproj"), csproj)
    if withConfig then
        File.WriteAllText(Path.Combine(dir, "nuget.config"), nugetConfig)

let private packages (doc: JsonDocument) =
    let solutions = doc.RootElement.GetProperty "solutions"
    [ for s in solutions.EnumerateArray() do
          for p in s.GetProperty("packages").EnumerateArray() ->
              let from = p.GetProperty "resolvedFrom"
              p.GetProperty("id").GetString(),
              (if from.ValueKind = JsonValueKind.String then from.GetString() else "") ]

let private untrustedFeeds (doc: JsonDocument) =
    [ for f in doc.RootElement.GetProperty("untrustedFeeds").EnumerateArray() -> f ]

/// The first string of an array property.
let private first (e: JsonElement) (name: string) =
    let a = e.GetProperty name
    a[0].GetString()

let private asked (s: FakeServer) (prefix: string) =
    s.Calls |> List.filter (fun (u, _) -> u.StartsWith(prefix, ordinal))

[<Fact>]
let ``transitive packages of a project without assets come from nuget.org and nothing is restored`` () =
    withTempDir (fun dir ->
        project dir false
        let s = nugetOrg ()
        publish s orgBase "Example.Logging" "2.0.0" []
        let restore, calls = recordingRestore ()
        let r = runWith { defaults with Http = s.Http; Restore = restore } [ dir; "--transitive"; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        Assert.Empty(calls ())
        use doc = json r
        Assert.Equal<(string * string) list>(
            [ "Contoso.App", ""; "Example.Logging", "feeds"; "Serilog", "feeds" ],
            packages doc
        )
        Assert.All(s.Calls, fun (_, token) -> Assert.Equal("", token)))

[<Fact>]
let ``a feed named in nuget.config that is not trusted is reported, never contacted, and does not fail the run`` () =
    withTempDir (fun dir ->
        project dir true
        let s = nugetOrg ()
        s.Set(internalFeed, serviceIndex internalBase)
        // a radar is configured, and nothing in this scan is on it in a failing ring
        let radar = Path.Combine(dir, "radar.csv")
        File.WriteAllText(radar, "name,ring,quadrant,isNew,status,description\nPolly,Caution,Tools,FALSE,,x\n")
        let r =
            runWith
                { defaults with Http = s.Http; Env = Map [ "DEPCHECK_ADO_TOKEN", "tok" ] }
                [ dir; "--transitive"; "--format"; "json"; "--fail-on-hold"; "--radar"; radar ]
        Assert.Equal(0, r.Code)
        Assert.DoesNotContain("No radar configured", r.Err, ordinal)
        Assert.Empty(asked s "https://pkgs.example.net")
        use doc = json r
        let feed = Assert.Single(untrustedFeeds doc)
        Assert.Equal(internalFeed, feed.GetProperty("url").GetString())
        Assert.Equal(Path.Combine(dir, "nuget.config"), first feed "namedIn")
        Assert.Equal("Example.Logging", first feed "unresolved")
        Assert.Contains("trustedFeeds", feed.GetProperty("howToTrust").GetString(), ordinal)
        Assert.DoesNotContain(("Example.Logging", "feeds"), packages doc))

[<Fact>]
let ``the terminal report shows the untrusted feed and how to trust it`` () =
    withTempDir (fun dir ->
        let profile = Path.Combine(dir, "profile")
        Directory.CreateDirectory profile |> ignore
        let repo = Path.Combine(dir, "repo")
        project repo true
        let r = runWith { defaults with Http = (nugetOrg ()).Http; TrustedDirs = [ profile ] } [ repo; "--transitive" ]
        Assert.Equal(0, r.Code)
        Assert.Contains("Untrusted package feeds (not queried)", r.Out, ordinal)
        Assert.Contains(Path.Combine(profile, "depcheck.json"), r.Out, ordinal)
        Assert.Contains($"{{ \"url\": \"{internalFeed}\" }}", r.Out, ordinal))

[<Fact>]
let ``a feed trusted in the profile depcheck.json is used and not reported`` () =
    withTempDir (fun dir ->
        let profile = Path.Combine(dir, "profile")
        Directory.CreateDirectory profile |> ignore
        File.WriteAllText(
            Path.Combine(profile, "depcheck.json"),
            $"""{{ "trustedFeeds": [ {{ "url": "{internalFeed}", "sendToken": true }} ] }}"""
        )
        let repo = Path.Combine(dir, "repo")
        project repo true
        let s = nugetOrg ()
        s.Set(internalFeed, serviceIndex internalBase)
        publish s internalBase "Example.Logging" "2.0.0" []
        let r =
            runWith
                { defaults with Http = s.Http; TrustedDirs = [ profile ]; Env = Map [ "DEPCHECK_ADO_TOKEN", "tok" ] }
                [ repo; "--transitive"; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        use doc = json r
        Assert.Empty(untrustedFeeds doc)
        Assert.Contains(("Example.Logging", "feeds"), packages doc)
        Assert.All(asked s "https://pkgs.example.net", fun (_, token) -> Assert.Equal("tok", token))
        Assert.All(asked s "https://api.nuget.org", fun (_, token) -> Assert.Equal("", token)))

[<Fact>]
let ``trustedFeeds in a depcheck.json inside the scanned repository is ignored`` () =
    withTempDir (fun dir ->
        project dir true
        File.WriteAllText(Path.Combine(dir, "depcheck.json"), $"""{{ "trustedFeeds": [ {{ "url": "{internalFeed}", "sendToken": true }} ] }}""")
        let s = nugetOrg ()
        s.Set(internalFeed, serviceIndex internalBase)
        let r =
            runWith
                { defaults with Http = s.Http; ConfigDirs = [ dir ]; CurrentDir = dir; Env = Map [ "DEPCHECK_ADO_TOKEN", "tok" ] }
                [ "--transitive"; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        Assert.Empty(asked s "https://pkgs.example.net")
        use doc = json r
        Assert.Single(untrustedFeeds doc) |> ignore)

[<Fact>]
let ``trustNuGetOrg false makes nuget.org untrusted too`` () =
    withTempDir (fun dir ->
        let profile = Path.Combine(dir, "profile")
        Directory.CreateDirectory profile |> ignore
        File.WriteAllText(Path.Combine(profile, "depcheck.json"), """{ "trustNuGetOrg": false }""")
        let repo = Path.Combine(dir, "repo")
        project repo false
        let s = nugetOrg ()
        let r = runWith { defaults with Http = s.Http; TrustedDirs = [ profile ] } [ repo; "--transitive"; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        Assert.Empty s.Calls
        use doc = json r
        Assert.Equal(FeedTrust.nugetOrg, (Assert.Single(untrustedFeeds doc)).GetProperty("url").GetString()))

[<Fact>]
let ``a --feed is used and trusted for the run`` () =
    withTempDir (fun dir ->
        project dir false
        let s = FakeServer()
        s.Set(FeedTrust.nugetOrg, serviceIndex orgBase)
        s.Set(internalFeed, serviceIndex internalBase)
        publish s internalBase "Contoso.App" "1.0.0" [ "Serilog", "3.1.1" ]
        publish s internalBase "Serilog" "3.1.1" []
        let r = runWith { defaults with Http = s.Http } [ dir; "--transitive"; "--feed"; internalFeed; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        use doc = json r
        Assert.Contains(("Serilog", "feeds"), packages doc)
        Assert.Empty(untrustedFeeds doc))

[<Fact>]
let ``an http --feed is refused`` () =
    let r = runWith defaults [ "--transitive"; "--feed"; "http://pkgs.example.net/index.json" ]
    Assert.Equal(2, r.Code)
    Assert.Contains("https", r.Err, ordinal)

[<Fact>]
let ``--restore restores and --no-restore is still accepted`` () =
    withTempDir (fun dir ->
        project dir false
        let restore, calls = recordingRestore ()
        let s = nugetOrg ()
        Assert.Equal(0, (runWith { defaults with Http = s.Http; Restore = restore } [ dir; "--transitive"; "--no-restore" ]).Code)
        Assert.Empty(calls ())
        Assert.Equal(0, (runWith { defaults with Http = s.Http; Restore = restore } [ dir; "--transitive"; "--restore" ]).Code)
        Assert.Equal<string list>([ "App.csproj" ], calls ()))

// ---------- project references ----------

let private appWithReference (reference: string) =
    $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
<ItemGroup><PackageReference Include="Polly" Version="8.4.0" /><ProjectReference Include="{reference}" /></ItemGroup></Project>"""

let private libCsproj =
    """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks></PropertyGroup>
<ItemGroup><PackageReference Include="Contoso.App" Version="1.0.0" /></ItemGroup></Project>"""

/// Id, kind and via of every package in the JSON report.
let private vias (doc: JsonDocument) =
    [ for s in doc.RootElement.GetProperty("solutions").EnumerateArray() do
          for p in s.GetProperty("packages").EnumerateArray() ->
              p.GetProperty("id").GetString(),
              p.GetProperty("kind").GetString(),
              [ for v in p.GetProperty("via").EnumerateArray() -> v.GetString() ] ]

[<Fact>]
let ``packages of a referenced project that is not in the solution flow in through the reference`` () =
    withTempDir (fun dir ->
        Directory.CreateDirectory(Path.Combine(dir, "App")) |> ignore
        Directory.CreateDirectory(Path.Combine(dir, "Lib")) |> ignore
        File.WriteAllText(Path.Combine(dir, "App", "App.csproj"), appWithReference @"..\Lib\Lib.csproj")
        File.WriteAllText(Path.Combine(dir, "Lib", "Lib.csproj"), libCsproj)
        File.WriteAllText(Path.Combine(dir, "App.slnx"), """<Solution><Project Path="App/App.csproj" /></Solution>""")
        let s = nugetOrg ()
        publish s orgBase "Example.Logging" "2.0.0" []
        publish s orgBase "Polly" "8.4.0" []
        let r = runWith { defaults with Http = s.Http } [ dir; "--transitive"; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        use doc = json r
        Assert.Equal<(string * string * string list) list>(
            [ "Contoso.App", "transitive", [ "Lib.csproj" ]
              "Example.Logging", "transitive", [ "Lib.csproj" ]
              "Polly", "direct", []
              "Serilog", "transitive", [ "Lib.csproj" ] ],
            vias doc
        )
        let terminal = runWith { defaults with Http = s.Http } [ dir; "--transitive" ]
        Assert.Contains("Note: Transitive packages were resolved from NuGet feeds", terminal.Out, ordinal)
        Assert.DoesNotContain("project references", terminal.Out, ordinal))

[<Fact>]
let ``a project reference outside the scan root is never read`` () =
    withTempDir (fun dir ->
        let repo = Path.Combine(dir, "repo")
        Directory.CreateDirectory(Path.Combine(repo, "App")) |> ignore
        Directory.CreateDirectory(Path.Combine(dir, "Lib")) |> ignore
        File.WriteAllText(Path.Combine(repo, "App", "App.csproj"), appWithReference @"..\..\Lib\Lib.csproj")
        File.WriteAllText(Path.Combine(dir, "Lib", "Lib.csproj"), libCsproj)
        let s = nugetOrg ()
        publish s orgBase "Polly" "8.4.0" []
        let r = runWith { defaults with Http = s.Http } [ repo; "--transitive"; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        use doc = json r
        Assert.Equal<(string * string * string list) list>([ "Polly", "direct", [] ], vias doc)
        Assert.Empty(asked s (orgBase + "contoso.app"))
        Assert.Contains("outside the scan root", r.Out, ordinal))

[<Fact>]
let ``a project reference through a symbolic link is never read`` () =
    withTempDir (fun dir ->
        let repo = Path.Combine(dir, "repo")
        Directory.CreateDirectory(Path.Combine(repo, "App")) |> ignore
        Directory.CreateDirectory(Path.Combine(dir, "outside", "Lib")) |> ignore
        File.WriteAllText(Path.Combine(dir, "outside", "Lib", "Lib.csproj"), libCsproj)
        let linked =
            try
                Directory.CreateSymbolicLink(Path.Combine(repo, "linked"), Path.Combine(dir, "outside")) |> ignore
                true
            with _ ->
                false
        if not linked then Assert.Skip "symbolic links need extra rights on this machine"
        File.WriteAllText(Path.Combine(repo, "App", "App.csproj"), appWithReference "../linked/Lib/Lib.csproj")
        let s = nugetOrg ()
        publish s orgBase "Polly" "8.4.0" []
        let r = runWith { defaults with Http = s.Http } [ repo; "--transitive"; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        use doc = json r
        Assert.Equal<(string * string * string list) list>([ "Polly", "direct", [] ], vias doc)
        Assert.Contains("symbolic link or junction", r.Out, ordinal))

// ---------- Azure DevOps ----------

let private remoteFiles =
    [ "/App/App.csproj", csproj
      "/Web/Web.csproj", appWithReference "../Lib/Lib.csproj"
      // Lib is not in the solution: it is read only because Web references it
      "/R1.slnx", """<Solution><Project Path="App/App.csproj" /><Project Path="Web/Web.csproj" /></Solution>"""
      "/Lib/Lib.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
<ItemGroup><PackageReference Include="Contoso.Remote" Version="1.0.0" /></ItemGroup></Project>"""
      "/nuget.config",
      $"""<configuration><packageSources><clear /><add key="Main" value="{serverFeed}" /></packageSources></configuration>""" ]

let private remoteServer () =
    let s = projectServer [ repo "Coll" "Proj" "R1" remoteFiles ]
    s.Set(serverFeed, serviceIndex serverBase)
    publish s serverBase "Contoso.App" "1.0.0" [ "Serilog", "3.1.1" ]
    publish s serverBase "Serilog" "3.1.1" []
    publish s serverBase "Polly" "8.4.0" []
    publish s serverBase "Contoso.Remote" "1.0.0" []
    s

[<Fact>]
let ``an Azure DevOps repository gets transitive packages from a feed on its own server, with the token`` () =
    let s = remoteServer ()
    let r = runWith { defaults with Http = s.Http; Env = Map [ "DEPCHECK_ADO_TOKEN", "s3cret-token" ] } [ "https://ado.example/Coll/Proj"; "--transitive"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    Assert.DoesNotContain("not supported", r.Err, ordinal)
    use doc = json r
    Assert.Contains(("Serilog", "feeds"), packages doc)
    Assert.Contains(("Contoso.Remote", "transitive", [ "Lib.csproj" ]), vias doc)
    Assert.All(asked s serverBase, fun (_, token) -> Assert.Equal("s3cret-token", token))

[<Fact>]
let ``with --no-trust-server-feeds the server's feed is reported as untrusted and not contacted`` () =
    let s = remoteServer ()
    let r =
        runWith
            { defaults with Http = s.Http; Env = Map [ "DEPCHECK_ADO_TOKEN", "s3cret-token" ] }
            [ "https://ado.example/Coll/Proj"; "--transitive"; "--no-trust-server-feeds"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    Assert.Empty(asked s "https://ado.example/Coll/_packaging")
    use doc = json r
    let feed = Assert.Single(untrustedFeeds doc)
    Assert.Equal(serverFeed, feed.GetProperty("url").GetString())
    Assert.Equal("Proj/R1:/nuget.config", first feed "namedIn")
    Assert.Equal("Contoso.App", first feed "unresolved")

[<Fact>]
let ``trustedFeeds in a current-folder depcheck.json is ignored even outside the scanned tree`` () =
    withTempDir (fun dir ->
        let cwd = Path.Combine(dir, "elsewhere")
        Directory.CreateDirectory cwd |> ignore
        File.WriteAllText(
            Path.Combine(cwd, "depcheck.json"),
            $"""{{ "trustedFeeds": [ {{ "url": "{internalFeed}", "sendToken": true }} ], "trustNuGetOrg": false }}"""
        )
        let repo = Path.Combine(dir, "repo")
        project repo true
        let s = nugetOrg ()
        s.Set(internalFeed, serviceIndex internalBase)
        let r =
            runWith
                { defaults with Http = s.Http; ConfigDirs = [ cwd ]; CurrentDir = cwd; Env = Map [ "DEPCHECK_ADO_TOKEN", "tok" ] }
                [ repo; "--transitive"; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        Assert.Empty(asked s "https://pkgs.example.net")
        Assert.NotEmpty(asked s "https://api.nuget.org")
        Assert.Contains("trustedFeeds", r.Err, ordinal)
        use doc = json r
        Assert.Equal(internalFeed, (Assert.Single(untrustedFeeds doc)).GetProperty("url").GetString()))

[<Fact>]
let ``a --feed is tried for every package even when nuget.config has a mapping`` () =
    withTempDir (fun dir ->
        project dir true
        let s = nugetOrg ()
        let extra = "https://extra.example.net/v3/index.json"
        let extraBase = "https://extra.example.net/v3/flat/"
        s.Set(extra, serviceIndex extraBase)
        publish s extraBase "Example.Logging" "2.0.0" []
        let r = runWith { defaults with Http = s.Http } [ dir; "--transitive"; "--feed"; extra; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        use doc = json r
        Assert.Contains(("Example.Logging", "feeds"), packages doc))

// ---- --vulnerable ----

let private vulnIndex = "https://api.nuget.org/v3/vulnerabilities/index.json"
let private vulnPage = "https://api.nuget.org/v3/vulnerabilities/base.json"

/// nuget.org where Contoso.App 1.0.0 has a High advisory.
let private withAdvisory () =
    let s = nugetOrg ()
    s.Set(
        FeedTrust.nugetOrg,
        $"""{{ "version": "3.0.0", "resources": [ {{ "@id": "{orgBase}", "@type": "PackageBaseAddress/3.0.0" }}, {{ "@id": "{vulnIndex}", "@type": "VulnerabilityInfo/6.7.0" }} ] }}"""
    )
    s.Set(vulnIndex, $"""[ {{ "@name": "base", "@id": "{vulnPage}", "@updated": "2026-12-01T00:00:00Z" }} ]""")
    s.Set(vulnPage, """{ "contoso.app": [ { "url": "https://github.com/advisories/GHSA-c", "severity": 2, "versions": "[1.0.0]" } ] }""")
    s

let private vulnerableCount (doc: JsonDocument) =
    let v = doc.RootElement.GetProperty "vulnerable"
    if v.ValueKind = JsonValueKind.Number then Some(v.GetInt32()) else None

[<Fact>]
let ``without --vulnerable no vulnerability data is fetched`` () =
    withTempDir (fun dir ->
        project dir false
        let s = withAdvisory ()
        let r = runWith { defaults with Http = s.Http } [ dir; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        Assert.Empty s.Calls
        use doc = json r
        Assert.Equal(None, vulnerableCount doc))

[<Fact>]
let ``--vulnerable marks direct packages with known vulnerabilities and does not fail the run`` () =
    withTempDir (fun dir ->
        project dir false
        let s = withAdvisory ()
        let r = runWith { defaults with Http = s.Http } [ dir; "--vulnerable"; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        use doc = json r
        Assert.Equal(Some 1, vulnerableCount doc)
        Assert.All(s.Calls, fun (_, token) -> Assert.Equal("", token)))

[<Fact>]
let ``--vulnerable with nuget.org untrusted fetches nothing and warns`` () =
    withTempDir (fun dir ->
        let profile = Path.Combine(dir, "profile")
        Directory.CreateDirectory profile |> ignore
        File.WriteAllText(Path.Combine(profile, "depcheck.json"), """{ "trustNuGetOrg": false }""")
        let repo = Path.Combine(dir, "repo")
        project repo false
        let s = withAdvisory ()
        let r = runWith { defaults with Http = s.Http; TrustedDirs = [ profile ] } [ repo; "--vulnerable"; "--format"; "json" ]
        Assert.Equal(0, r.Code)
        Assert.Empty s.Calls
        Assert.Contains("vulnerability data", r.Err))

[<Theory>]
[<InlineData("", 1)>]
[<InlineData("high", 1)>]
[<InlineData("Critical", 0)>]
let ``--fail-on-vulnerable fails at or above the severity, and implies --vulnerable`` (severity: string, code: int) =
    withTempDir (fun dir ->
        project dir false
        let s = withAdvisory ()
        let args = [ dir; "--fail-on-vulnerable" ] @ (if severity = "" then [] else [ severity ]) @ [ "--format"; "json" ]
        let r = runWith { defaults with Http = s.Http } args
        Assert.Equal(code, r.Code)
        use doc = json r
        Assert.Equal(Some 1, vulnerableCount doc))

[<Fact>]
let ``--fail-on-vulnerable before the path takes the default severity`` () =
    withTempDir (fun dir ->
        project dir false
        let s = withAdvisory ()
        let r = runWith { defaults with Http = s.Http } [ "--fail-on-vulnerable"; dir; "--format"; "json" ]
        Assert.Equal(1, r.Code)
        use doc = json r
        Assert.Equal(Some 1, vulnerableCount doc))

[<Fact>]
let ``--fail-on-vulnerable fails with code 2 when vulnerabilities could not be checked, after writing the report`` () =
    withTempDir (fun dir ->
        let profile = Path.Combine(dir, "profile")
        Directory.CreateDirectory profile |> ignore
        File.WriteAllText(Path.Combine(profile, "depcheck.json"), """{ "trustNuGetOrg": false }""")
        let repo = Path.Combine(dir, "repo")
        project repo false
        let r = runWith { defaults with Http = (withAdvisory ()).Http; TrustedDirs = [ profile ] } [ repo; "--fail-on-vulnerable"; "--format"; "json" ]
        Assert.Equal(2, r.Code)
        Assert.Contains("could not be checked", r.Err)
        use doc = json r
        Assert.Equal(None, vulnerableCount doc))

[<Fact>]
let ``--vulnerable alone still exits 0 when vulnerabilities could not be checked`` () =
    withTempDir (fun dir ->
        project dir false
        let r = runWith defaults [ dir; "--vulnerable"; "--format"; "json" ]
        Assert.Equal(0, r.Code))

[<Fact>]
let ``--fail-on-vulnerable with an unknown severity is a usage error`` () =
    withTempDir (fun dir ->
        project dir false
        let r = runWith defaults [ dir; "--fail-on-vulnerable"; "severe" ]
        Assert.Equal(2, r.Code)
        Assert.Contains("severe", r.Err))
