/// Scanning on-prem Azure DevOps repositories over REST, through Cli.run with a fake server.
module AzureDevOpsTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Text.Json
open Xunit
open Shazmodan.DepCheck
open Fixtures
open Harness

let private ordinal = StringComparison.Ordinal
let private host = "https://ado.example"
let private token = "s3cret-token"
let private esc (s: string) = Uri.EscapeDataString s
let private js (s: string) = JsonSerializer.Serialize s

/// Answers canned JSON shaped like Azure DevOps Server responses, keyed by URL, and records every call.
type FakeServer() =
    let routes = Dictionary<string, Result<string, AzureDevOps.HttpError>>()
    let calls = ConcurrentQueue<string * string>()
    member _.Set(url: string, body: string) = routes[url] <- Ok body
    member _.Fail(url: string, error: AzureDevOps.HttpError) = routes[url] <- Error error
    member _.Calls = List.ofSeq calls
    member _.Http: AzureDevOps.Http =
        fun url tok _ ->
            calls.Enqueue(url, tok)
            match routes.TryGetValue url with
            | true, r -> r
            | _ -> Error(AzureDevOps.Status 404)

let private values (items: string list) = $"""{{"count":{items.Length},"value":[{String.Join(",", items)}]}}"""

let collectionsUrl = $"{host}/_apis/projectCollections?api-version=5.0&$top=100&$skip=0"
let projectsUrl c = $"{host}/{esc c}/_apis/projects?api-version=5.0&$top=100&$skip=0"
let reposUrl c p = $"{host}/{esc c}/{esc p}/_apis/git/repositories?api-version=5.0"
let repoUrl c p r = $"{host}/{esc c}/{esc p}/_apis/git/repositories/{esc r}?api-version=5.0"
let private repoBase c p (id: string) = $"{host}/{esc c}/{esc p}/_apis/git/repositories/{esc id}/items"
let private version = "versionDescriptor.version=main&versionDescriptor.versionType=branch"
let itemsUrl c p id = $"{repoBase c p id}?recursionLevel=Full&{version}&api-version=5.0"
let fileUrl c p id (path: string) = $"{repoBase c p id}?path={esc path}&{version}&includeContent=true&api-version=5.0"

type RepoSpec =
    { Collection: string
      Project: string
      Name: string
      Files: (string * string) list
      Branch: string option
      Disabled: bool }

let repo c p name files =
    { Collection = c; Project = p; Name = name; Files = files; Branch = Some "refs/heads/main"; Disabled = false }

let private repoJson (r: RepoSpec) =
    let id = "id-" + r.Name
    let branch = r.Branch |> Option.map (fun b -> $""","defaultBranch":{js b}""") |> Option.defaultValue ""
    // the url fields point elsewhere on purpose: the client must build its own URLs from the target
    $"""{{"id":{js id},"name":{js r.Name},"url":"https://evil.example/{id}","project":{{"name":{js r.Project},"url":"https://evil.example/p"}}{branch},"isDisabled":{(if r.Disabled then "true" else "false")}}}"""

/// Registers the repository's listing, items and file contents.
let addRepo (s: FakeServer) (r: RepoSpec) =
    let id = "id-" + r.Name
    s.Set(repoUrl r.Collection r.Project r.Name, repoJson r)
    let folders =
        r.Files
        |> List.collect (fun (path, _) ->
            let parts = path.Trim('/').Split('/')
            [ for i in 1 .. parts.Length - 1 -> "/" + String.Join("/", parts[.. i - 1]) ])
        |> List.distinct
    let items =
        [ yield """{"path":"/","isFolder":true,"gitObjectType":"tree"}"""
          for f in folders -> $"""{{"path":{js f},"isFolder":true,"gitObjectType":"tree","url":"https://evil.example/x"}}"""
          for f, _ in r.Files -> $"""{{"path":{js f},"gitObjectType":"blob","url":"https://evil.example/x"}}""" ]
    s.Set(itemsUrl r.Collection r.Project id, values items)
    for f, content in r.Files do
        s.Set(fileUrl r.Collection r.Project id f, $"""{{"path":{js f},"content":{js content}}}""")

/// Registers the project's repository list and every repository in it.
let addProject (s: FakeServer) c p (repos: RepoSpec list) =
    s.Set(reposUrl c p, values (repos |> List.map repoJson))
    for r in repos do addRepo s r

let private text (parts: string list) = File.ReadAllText(path parts)

/// A repository with a solution and one project using Serilog (Caution on the test radar) and Polly.
let dotnetFiles =
    [ "/Simple.sln", text [ "Simple"; "Simple.sln" ]
      "/App/App.csproj", text [ "Simple"; "App"; "App.csproj" ] ]

let private envWith = Map.ofList [ "DEPCHECK_ADO_TOKEN", token ]

let private runAdo (s: FakeServer) (argv: string list) =
    runWith { defaults with Http = s.Http; Env = envWith } argv

let private names (r: Run) =
    use doc = json r
    [ for g in doc.RootElement.GetProperty("solutions").EnumerateArray() ->
          (match g.TryGetProperty "repository" with
           | true, v -> v.GetString() + " "
           | _ -> "")
          + g.GetProperty("name").GetString() ]

let private notScanned (r: Run) =
    use doc = json r
    [ for n in doc.RootElement.GetProperty("notScanned").EnumerateArray() ->
          n.GetProperty("repository").GetString(), n.GetProperty("reason").GetString() ]

/// One collection `Coll`, project `Proj`, repositories as given.
let private projectServer (repos: RepoSpec list) =
    let s = FakeServer()
    addProject s "Coll" "Proj" repos
    s

// ---------- URL levels ----------

[<Fact>]
let ``a server URL scans every repository of every collection`` () =
    let s = FakeServer()
    s.Set(collectionsUrl, values [ """{"name":"C1"}"""; """{"name":"C2"}""" ])
    s.Set(projectsUrl "C1", values [ """{"name":"P1"}""" ])
    s.Set(projectsUrl "C2", values [ """{"name":"P2"}""" ])
    addProject s "C1" "P1" [ repo "C1" "P1" "R1" dotnetFiles ]
    addProject s "C2" "P2" [ repo "C2" "P2" "R2" dotnetFiles ]
    let r = runAdo s [ host + "/"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    // more than one collection: labels carry the collection too
    Assert.Equal<string list>([ "C1/P1/R1 Simple"; "C2/P2/R2 Simple" ], names r)

[<Fact>]
let ``a collection URL scans every team project`` () =
    let s = FakeServer()
    s.Set(projectsUrl "Coll", values [ """{"name":"P1"}"""; """{"name":"P2"}""" ])
    addProject s "Coll" "P1" [ repo "Coll" "P1" "R1" dotnetFiles ]
    addProject s "Coll" "P2" [ repo "Coll" "P2" "R2" dotnetFiles ]
    let r = runAdo s [ host + "/Coll"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    Assert.Equal<string list>([ "P1/R1 Simple"; "P2/R2 Simple" ], names r)

[<Fact>]
let ``a team project URL scans every repository, and URL-encoded names are decoded`` () =
    let s = FakeServer()
    addProject s "Coll" "My Proj" [ repo "Coll" "My Proj" "R1" dotnetFiles; repo "Coll" "My Proj" "R2" dotnetFiles ]
    let r = runAdo s [ host + "/Coll/My%20Proj/"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    Assert.Equal<string list>([ "My Proj/R1 Simple"; "My Proj/R2 Simple" ], names r)

[<Fact>]
let ``a repository URL scans only that repository`` () =
    let s = projectServer [ repo "Coll" "Proj" "R1" dotnetFiles; repo "Coll" "Proj" "R2" dotnetFiles ]
    let r = runAdo s [ host + "/Coll/Proj/_git/R1"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    Assert.Equal<string list>([ "Proj/R1 Simple" ], names r)
    Assert.DoesNotContain(s.Calls, fun (u, _) -> u.Contains("id-R2", ordinal))

[<Fact>]
let ``several URLs and local paths combine into one report`` () =
    let s = projectServer [ repo "Coll" "Proj" "R1" dotnetFiles ]
    let r = runAdo s [ host + "/Coll/Proj/_git/R1"; path [ "NoSolution" ]; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    Assert.Equal<string list>([ "NoSolution (no solution)"; "Proj/R1 Simple" ], names r)

[<Fact>]
let ``an unrecognised URL shape is a usage error`` () =
    let s = FakeServer()
    let r = runAdo s [ host + "/a/b/c" ]
    Assert.Equal(2, r.Code)
    Assert.Empty s.Calls

// ---------- tokens and transport ----------

[<Fact>]
let ``the token comes from DEPCHECK_ADO_TOKEN first`` () =
    let s = projectServer [ repo "Coll" "Proj" "R1" dotnetFiles ]
    let env = Map.ofList [ "DEPCHECK_ADO_TOKEN", "pat"; "SYSTEM_ACCESSTOKEN", "pipeline" ]
    runWith { defaults with Http = s.Http; Env = env } [ host + "/Coll/Proj" ] |> ignore
    Assert.NotEmpty s.Calls
    Assert.All(s.Calls, fun (_, t) -> Assert.Equal("pat", t))

[<Fact>]
let ``SYSTEM_ACCESSTOKEN is used when DEPCHECK_ADO_TOKEN is not set`` () =
    let s = projectServer [ repo "Coll" "Proj" "R1" dotnetFiles ]
    let r = runWith { defaults with Http = s.Http; Env = Map.ofList [ "SYSTEM_ACCESSTOKEN", "pipeline" ] } [ host + "/Coll/Proj" ]
    Assert.Equal(0, r.Code)
    Assert.All(s.Calls, fun (_, t) -> Assert.Equal("pipeline", t))

[<Fact>]
let ``a remote target without a token is an error before any request`` () =
    let s = projectServer [ repo "Coll" "Proj" "R1" dotnetFiles ]
    let r = runWith { defaults with Http = s.Http } [ host + "/Coll/Proj" ]
    Assert.Equal(2, r.Code)
    Assert.Contains("DEPCHECK_ADO_TOKEN", r.Err, ordinal)
    Assert.Empty s.Calls

[<Fact>]
let ``there is no token option on the command line`` () =
    let s = FakeServer()
    let r = runAdo s [ "--token"; "x"; host + "/Coll/Proj" ]
    Assert.Equal(2, r.Code)
    Assert.Empty s.Calls

[<Fact>]
let ``plain http URLs are refused`` () =
    let s = projectServer [ repo "Coll" "Proj" "R1" dotnetFiles ]
    let r = runAdo s [ "http://ado.example/Coll/Proj" ]
    Assert.Equal(2, r.Code)
    Assert.Contains("https", r.Err, ordinal)
    Assert.Empty s.Calls

[<Fact>]
let ``the token is only ever sent to the target host`` () =
    let s = projectServer [ repo "Coll" "Proj" "R1" dotnetFiles ]
    runAdo s [ host + "/Coll/Proj" ] |> ignore
    Assert.NotEmpty s.Calls
    Assert.All(s.Calls, fun (u, _) -> Assert.StartsWith(host + "/", u, ordinal))

[<Theory>]
[<InlineData("https://ado.example/Coll/_apis/x", true)>]
[<InlineData("https://ADO.example/Coll/_apis/x", true)>]
[<InlineData("http://ado.example/Coll/_apis/x", false)>]
[<InlineData("https://ado.example:8443/Coll", false)>]
[<InlineData("https://evil.example/Coll", false)>]
[<InlineData("https://ado.example.evil.example/Coll", false)>]
[<InlineData("https://sub.ado.example/Coll", false)>]
let ``the token may only go to the exact https host and port of the target`` (request: string, allowed: bool) =
    Assert.Equal(allowed, AzureDevOps.mayReceiveToken (Uri "https://ado.example/Coll/Proj") (Uri request))

[<Fact>]
let ``a URL with user information is refused`` () =
    Assert.True(Result.isError (AzureDevOps.parse "https://user:pw@ado.example/Coll"))

// ---------- failures ----------

[<Fact>]
let ``a top-level failure exits 2`` () =
    let s = FakeServer()
    s.Fail(reposUrl "Coll" "Proj", AzureDevOps.Status 401)
    let r = runAdo s [ host + "/Coll/Proj" ]
    Assert.Equal(2, r.Code)
    Assert.Contains("HTTP 401", r.Err, ordinal)
    Assert.DoesNotContain(token, r.Err, ordinal)

[<Fact>]
let ``a server whose collections cannot be listed suggests collection URLs`` () =
    let s = FakeServer()
    s.Fail(collectionsUrl, AzureDevOps.Status 403)
    let r = runAdo s [ host ]
    Assert.Equal(2, r.Code)
    Assert.Contains("collection URLs", r.Err, ordinal)

[<Fact>]
let ``an unreachable host exits 2`` () =
    let s = FakeServer()
    s.Fail(repoUrl "Coll" "Proj" "R1", AzureDevOps.Failed "No such host is known")
    let r = runAdo s [ host + "/Coll/Proj/_git/R1" ]
    Assert.Equal(2, r.Code)
    Assert.Contains("No such host", r.Err, ordinal)

[<Fact>]
let ``one failing repository is a warning and the scan continues`` () =
    let s = projectServer [ repo "Coll" "Proj" "Bad" dotnetFiles; repo "Coll" "Proj" "Good" dotnetFiles ]
    s.Fail(itemsUrl "Coll" "Proj" "id-Bad", AzureDevOps.Status 500)
    let r = runAdo s [ host + "/Coll/Proj"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    Assert.Equal<string list>([ "Proj/Good Simple" ], names r)
    Assert.Contains("Proj/Bad", r.Err, ordinal)
    Assert.Equal<(string * string) list>([ "Proj/Bad", "failed: HTTP 500" ], notScanned r)

[<Fact>]
let ``an unreadable file is a warning and the rest of the repository is read`` () =
    let files = dotnetFiles @ [ "/Other/Other.csproj", "<Project />" ]
    let sln = "Microsoft Visual Studio Solution File, Format Version 12.00\nProject(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"App\", \"App\\App.csproj\", \"{00000001-0000-0000-0000-000000000000}\"\nEndProject\nProject(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Other\", \"Other\\Other.csproj\", \"{00000002-0000-0000-0000-000000000000}\"\nEndProject\nGlobal\nEndGlobal\n"
    let s = projectServer [ repo "Coll" "Proj" "R1" ((files |> List.filter (fun (p, _) -> p <> "/Simple.sln")) @ [ "/Simple.sln", sln ]) ]
    s.Fail(fileUrl "Coll" "Proj" "id-R1" "/Other/Other.csproj", AzureDevOps.Status 500)
    let r = runAdo s [ host + "/Coll/Proj"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    Assert.Contains("Serilog", r.Out, ordinal)
    Assert.Contains("Proj/R1:/Other/Other.csproj", r.Err, ordinal)

[<Fact>]
let ``nothing readable anywhere exits 2`` () =
    let s = projectServer [ repo "Coll" "Proj" "Web" [ "/package.json", "{}" ] ]
    let r = runAdo s [ host + "/Coll/Proj" ]
    Assert.Equal(2, r.Code)
    Assert.Contains("Proj/Web", r.Err, ordinal)

// ---------- not scanned ----------

[<Fact>]
let ``repositories that are not scanned are listed with a reason`` () =
    let s =
        projectServer
            [ repo "Coll" "Proj" "App" dotnetFiles
              { repo "Coll" "Proj" "Off" dotnetFiles with Disabled = true }
              { repo "Coll" "Proj" "NoBranch" [] with Branch = None }
              repo "Coll" "Proj" "Empty" []
              repo "Coll" "Proj" "Web" [ "/package.json", "{}"; "/src/index.js", "" ]
              repo "Coll" "Proj" "Svc" [ "/pom.xml", "<project/>" ]
              repo "Coll" "Proj" "Gradle" [ "/build.gradle", "" ]
              repo "Coll" "Proj" "Py" [ "/requirements.txt", "" ]
              repo "Coll" "Proj" "Py2" [ "/pyproject.toml", "" ]
              repo "Coll" "Proj" "Go" [ "/go.mod", "" ]
              repo "Coll" "Proj" "Docs" [ "/README.md", ""; "/node_modules/x/package.json", "{}" ]
              repo "Coll" "Proj" "Mixed" (dotnetFiles @ [ "/web/package.json", "{}" ]) ]
    let r = runAdo s [ host + "/Coll/Proj"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    Assert.Equal<string list>([ "Proj/App Simple"; "Proj/Mixed Simple" ], names r)
    Assert.Equal<(string * string) list>(
        [ "Proj/Docs", "no .NET solution or project"
          "Proj/Empty", "empty or no default branch"
          "Proj/Go", "no .NET solution or project (looks like Go)"
          "Proj/Gradle", "no .NET solution or project (looks like Java)"
          "Proj/NoBranch", "empty or no default branch"
          "Proj/Off", "disabled"
          "Proj/Py", "no .NET solution or project (looks like Python)"
          "Proj/Py2", "no .NET solution or project (looks like Python)"
          "Proj/Svc", "no .NET solution or project (looks like Java)"
          "Proj/Web", "no .NET solution or project (looks like Node)" ],
        notScanned r)
    // disabled and empty repositories are never listed
    Assert.DoesNotContain(s.Calls, fun (u, _) -> u.Contains("id-Off", ordinal) || u.Contains("id-NoBranch", ordinal))

[<Fact>]
let ``the terminal output labels groups and ends with the not scanned list`` () =
    let s = projectServer [ repo "Coll" "Proj" "App" dotnetFiles; repo "Coll" "Proj" "Web" [ "/package.json", "{}" ] ]
    let r = runAdo s [ host + "/Coll/Proj" ]
    Assert.Equal(0, r.Code)
    Assert.Contains("[Proj/App]", r.Out, ordinal)
    Assert.Contains("1 repositories not scanned:", r.Out, ordinal)
    Assert.Contains("  Proj/Web: no .NET solution or project (looks like Node)", r.Out, ordinal)

[<Fact>]
let ``a repository over the file cap is not scanned`` () =
    let s = projectServer [ repo "Coll" "Proj" "Huge" dotnetFiles ]
    let items = [ for i in 0 .. AzureDevOps.maxItems -> $"""{{"path":"/f{i}.txt","gitObjectType":"blob"}}""" ]
    s.Set(itemsUrl "Coll" "Proj" "id-Huge", values items)
    let r = runAdo s [ host + "/Coll/Proj"; "--format"; "json" ]
    Assert.Equal(2, r.Code)
    Assert.Contains("over the file cap", r.Err, ordinal)

[<Fact>]
let ``a file over the size cap is not read`` () =
    let big = "<Project>" + String(' ', 6 * 1024 * 1024) + "</Project>"
    let s = projectServer [ repo "Coll" "Proj" "R1" (dotnetFiles @ [ "/Directory.Build.props", big ]) ]
    let r = runAdo s [ host + "/Coll/Proj"; "--format"; "json" ]
    Assert.Contains("larger than 5 MB", r.Err, ordinal)
    Assert.DoesNotContain("Serilog", r.Out, ordinal)

// ---------- config, transitive ----------

[<Fact>]
let ``the current folder's depcheck.json is ignored when a target is remote`` () =
    withTempDir (fun dir ->
        File.WriteAllText(Path.Combine(dir, "depcheck.json"), $"""{{ "radar": {js (path [ "radar.csv" ])} }}""")
        let s = projectServer [ repo "Coll" "Proj" "R1" dotnetFiles ]
        let r = runWith { defaults with Http = s.Http; Env = envWith; ConfigDirs = [ dir ]; CurrentDir = dir } [ host + "/Coll/Proj" ]
        Assert.Equal(0, r.Code)
        Assert.Contains("Ignoring", r.Err, ordinal)
        Assert.Contains("Azure DevOps", r.Err, ordinal)
        Assert.Contains("No radar configured", r.Err, ordinal))

[<Fact>]
let ``the profile depcheck.json is still honoured for remote targets`` () =
    withTempDir (fun dir ->
        File.WriteAllText(Path.Combine(dir, "depcheck.json"), $"""{{ "radar": {js (path [ "radar.csv" ])} }}""")
        let s = projectServer [ repo "Coll" "Proj" "R1" dotnetFiles ]
        let r = runWith { defaults with Http = s.Http; Env = envWith; TrustedDirs = [ dir ] } [ host + "/Coll/Proj"; "--fail-on-hold" ]
        Assert.Equal(1, r.Code))

[<Fact>]
let ``transitive warns once for remote targets while local targets still restore`` () =
    let s = projectServer [ repo "Coll" "Proj" "R1" dotnetFiles; repo "Coll" "Proj" "R2" dotnetFiles ]
    let restore, calls = recordingRestore ()
    let r =
        runWith { defaults with Http = s.Http; Env = envWith; Restore = restore } [ host + "/Coll/Proj"; path [ "NoSolution" ]; "--transitive" ]
    Assert.Equal(0, r.Code)
    Assert.Equal(1, r.Err.Split("not supported for Azure DevOps").Length - 1)
    Assert.Equal<string list>([ "Lib.csproj"; "Tool.fsproj" ], calls ())

// ---------- what is read ----------

[<Fact>]
let ``remote packages.config and Directory.Packages.props projects are read`` () =
    let files =
        [ "/Legacy.sln", text [ "Legacy"; "Legacy.sln" ]
          "/Old/Old.csproj", text [ "Legacy"; "Old"; "Old.csproj" ]
          "/Old/packages.config", text [ "Legacy"; "Old"; "packages.config" ] ]
    let cpm =
        [ "/Cpm.sln", text [ "Cpm"; "Cpm.sln" ]
          "/Directory.Build.props", text [ "Cpm"; "Directory.Build.props" ]
          "/Directory.Packages.props", text [ "Cpm"; "Directory.Packages.props" ]
          "/App/App.csproj", text [ "Cpm"; "App"; "App.csproj" ] ]
    let s = projectServer [ repo "Coll" "Proj" "Legacy" files; repo "Coll" "Proj" "Cpm" cpm ]
    let remote = runAdo s [ host + "/Coll/Proj"; "--format"; "json"; "--include"; "all" ]
    let local = runAdo s [ path [ "Legacy" ]; path [ "Cpm" ]; "--format"; "json"; "--include"; "all" ]
    let packages (r: Run) =
        use doc = json r
        [ for p in doc.RootElement.GetProperty("packages").EnumerateArray() ->
              p.GetProperty("name").GetString(), [ for v in p.GetProperty("versions").EnumerateArray() -> v.GetProperty("version").GetString() ] ]
    Assert.Equal(0, remote.Code)
    Assert.NotEmpty(packages local)
    Assert.Equal<(string * string list) list>(packages local, packages remote)

[<Fact>]
let ``a remote repository with projects but no solution is one projects group`` () =
    let files = [ "/src/Lib/Lib.csproj", text [ "NoSolution"; "Lib"; "Lib.csproj" ]; "/bin/Ignored.csproj", "<Project />" ]
    let s = projectServer [ repo "Coll" "Proj" "Libs" files ]
    let r = runAdo s [ host + "/Coll/Proj"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    use doc = json r
    let g = doc.RootElement.GetProperty("solutions")[0]
    Assert.Equal("Libs (no solution)", g.GetProperty("name").GetString())
    Assert.Equal("projects", g.GetProperty("kind").GetString())
    Assert.Equal("Proj/Libs", g.GetProperty("repository").GetString())
    Assert.Equal(1, g.GetProperty("packages").GetArrayLength())

[<Fact>]
let ``the json has repository, kind and notScanned`` () =
    let s = projectServer [ repo "Coll" "Proj" "App" dotnetFiles; repo "Coll" "Proj" "Web" [ "/package.json", "{}" ] ]
    let r = runAdo s [ host + "/Coll/Proj"; path [ "Simple" ]; "--format"; "json" ]
    use doc = json r
    let groups = [ for g in doc.RootElement.GetProperty("solutions").EnumerateArray() -> g ]
    let remote = groups |> List.find (fun g -> g.TryGetProperty("repository") |> fst)
    let local = groups |> List.find (fun g -> not (g.TryGetProperty("repository") |> fst))
    Assert.Equal("Proj/App", remote.GetProperty("repository").GetString())
    Assert.Equal("/Simple.sln", remote.GetProperty("path").GetString())
    Assert.Equal("solution", remote.GetProperty("kind").GetString())
    Assert.Equal("solution", local.GetProperty("kind").GetString())
    Assert.Equal(1, doc.RootElement.GetProperty("notScanned").GetArrayLength())

[<Fact>]
let ``by package shows which repositories use each version`` () =
    let older = [ "/Simple.sln", text [ "Simple"; "Simple.sln" ]; "/App/App.csproj", (text [ "Simple"; "App"; "App.csproj" ]).Replace("3.1.1", "2.0.0") ]
    let s = projectServer [ repo "Coll" "Proj" "A" dotnetFiles; repo "Coll" "Proj" "B" older ]
    let r = runAdo s [ host + "/Coll/Proj"; "--format"; "json" ]
    use doc = json r
    let serilog = doc.RootElement.GetProperty("packages").EnumerateArray() |> Seq.find (fun p -> p.GetProperty("name").GetString() = "Serilog")
    let versions = [ for v in serilog.GetProperty("versions").EnumerateArray() -> v.GetProperty("version").GetString(), [ for x in v.GetProperty("solutions").EnumerateArray() -> x.GetString() ] ]
    Assert.Equal<(string * string list) list>([ "2.0.0", [ "Proj/B: Simple" ]; "3.1.1", [ "Proj/A: Simple" ] ], versions)

[<Fact>]
let ``the html not scanned section is encoded and self-contained`` () =
    withTempDir (fun dir ->
        let s = projectServer [ repo "Coll" "Proj" "App" dotnetFiles; repo "Coll" "Proj" "<img src=x onerror=alert(1)>" [ "/go.mod", "" ] ]
        let file = Path.Combine(dir, "r.html")
        let r = runAdo s [ host + "/Coll/Proj"; "--format"; "html"; "--out"; file ]
        Assert.Equal(0, r.Code)
        let html = File.ReadAllText file
        Assert.Contains("id=\"not-scanned\"", html, ordinal)
        Assert.Contains("&lt;img src=x", html, ordinal)
        Assert.DoesNotContain("<img", html, ordinal)
        Assert.DoesNotContain("https://", html, ordinal))

[<Fact>]
let ``fail-on-hold works across repositories`` () =
    let clean = [ "/Simple.sln", text [ "Simple"; "Simple.sln" ]; "/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>" ]
    let s = projectServer [ repo "Coll" "Proj" "Clean" clean; repo "Coll" "Proj" "Old" dotnetFiles ]
    Assert.Equal(1, (runAdo s [ host + "/Coll/Proj"; "--radar"; path [ "radar.csv" ]; "--fail-on-hold" ]).Code)
    Assert.Equal(0, (runAdo s [ host + "/Coll/Proj/_git/Clean"; "--radar"; path [ "radar.csv" ]; "--fail-on-hold" ]).Code)

// ---------- review fixes ----------

[<Fact>]
let ``a repository whose solutions all fail to load is listed as failed`` () =
    let s = projectServer [ repo "Coll" "Proj" "Broken" [ "/Bad.slnx", "<Solution><Project" ]; repo "Coll" "Proj" "App" dotnetFiles ]
    let r = runAdo s [ host + "/Coll/Proj"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    let entry = notScanned r |> List.find (fun (n, _) -> n = "Proj/Broken")
    Assert.StartsWith("failed: ", snd entry, ordinal)

[<Theory>]
[<InlineData("""{"value":[1,2]}""")>]
[<InlineData("""[]""")>]
[<InlineData("""{"value":[{"path":"/a\u0000b.csproj"},{"path":7}]}""")>]
let ``malformed listings fail one repository, not the run`` (body: string) =
    let s = projectServer [ repo "Coll" "Proj" "Odd" dotnetFiles; repo "Coll" "Proj" "App" dotnetFiles ]
    s.Set(itemsUrl "Coll" "Proj" "id-Odd", body)
    let r = runAdo s [ host + "/Coll/Proj"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    Assert.Contains("Proj/App Simple", names r)
    Assert.Contains(notScanned r, fun (n, _) -> n = "Proj/Odd")

[<Fact>]
let ``a malformed repository list is a top-level failure, not a crash`` () =
    let s = FakeServer()
    s.Set(reposUrl "Coll" "Proj", """{"value":["x"]}""")
    let r = runAdo s [ host + "/Coll/Proj" ]
    Assert.Equal(2, r.Code)

[<Fact>]
let ``a failing URL is reported before the radar is loaded`` () =
    let s = FakeServer()
    s.Fail(reposUrl "Coll" "Proj", AzureDevOps.Status 401)
    let r = runAdo s [ host + "/Coll/Proj"; "--radar"; path [ "missing.csv" ] ]
    Assert.Equal(2, r.Code)
    Assert.Contains("HTTP 401", r.Err, ordinal)

[<Fact>]
let ``repositories on different hosts get different labels`` () =
    let s = projectServer [ repo "Coll" "Proj" "R1" dotnetFiles ]
    let other = FakeServer()
    let http: AzureDevOps.Http =
        fun url tok limit ->
            if url.StartsWith("https://other.example/", ordinal) then
                s.Http (url.Replace("https://other.example/", host + "/")) tok limit
            else
                s.Http url tok limit
    ignore other
    let r = runWith { defaults with Http = http; Env = envWith } [ host + "/Coll/Proj"; "https://other.example/Coll/Proj"; "--format"; "json" ]
    Assert.Equal(0, r.Code)
    Assert.Equal<string list>([ "ado.example/Coll/Proj/R1 Simple"; "other.example/Coll/Proj/R1 Simple" ], names r)

[<Fact>]
let ``warnings name files by repository path`` () =
    let s = projectServer [ repo "Coll" "Proj" "R1" (dotnetFiles @ [ "/Directory.Build.props", "<Project" ]) ]
    let r = runAdo s [ host + "/Coll/Proj" ]
    Assert.Contains("Proj/R1:/App/App.csproj", r.Err, ordinal)
    Assert.DoesNotContain("depcheck-remote", r.Err, ordinal)

// ---------- redirects in the production client ----------

/// Runs AzureDevOps.getWith against canned responses and records the requests and their auth headers.
let private redirects (responses: (string * (int * string option)) list) (url: string) =
    let sent = ResizeArray<string * bool>()
    let send (req: Net.Http.HttpRequestMessage) (_: Threading.CancellationToken) =
        sent.Add(req.RequestUri.AbsoluteUri, not (isNull req.Headers.Authorization))
        let code, location = responses |> List.find (fun (u, _) -> u = req.RequestUri.AbsoluteUri) |> snd
        let resp = new Net.Http.HttpResponseMessage(enum<Net.HttpStatusCode> code)
        location |> Option.iter (fun l -> resp.Headers.Location <- Uri(l, UriKind.RelativeOrAbsolute))
        resp.Content <- new Net.Http.StringContent("{}")
        resp
    AzureDevOps.getWith send url token 1000L, List.ofSeq sent

[<Fact>]
let ``a redirect on the same host is followed with the token`` () =
    let result, sent = redirects [ "https://ado.example/a", (302, Some "/b"); "https://ado.example/b", (200, None) ] "https://ado.example/a"
    Assert.Equal(Ok "{}", result)
    Assert.Equal<(string * bool) list>([ "https://ado.example/a", true; "https://ado.example/b", true ], sent)

[<Theory>]
[<InlineData("https://evil.example/b")>]
[<InlineData("http://ado.example/b")>]
[<InlineData("https://ado.example:444/b")>]
let ``a redirect elsewhere is refused and nothing is sent there`` (target: string) =
    let result, sent = redirects [ "https://ado.example/a", (302, Some target) ] "https://ado.example/a"
    Assert.True(Result.isError result)
    Assert.Equal<(string * bool) list>([ "https://ado.example/a", true ], sent)

[<Fact>]
let ``redirect loops stop`` () =
    let result, sent = redirects [ "https://ado.example/a", (302, Some "/a") ] "https://ado.example/a"
    Assert.True(Result.isError result)
    Assert.True(sent.Length <= 6)

[<Fact>]
let ``a sign-in page answered with 203 is an error`` () =
    let result, _ = redirects [ "https://ado.example/a", (203, None) ] "https://ado.example/a"
    Assert.Equal(Error(AzureDevOps.Status 203), result)

[<Fact>]
let ``restore never gets the Azure DevOps token variables`` () =
    Environment.SetEnvironmentVariable("DEPCHECK_ADO_TOKEN", "pat")
    Environment.SetEnvironmentVariable("SYSTEM_ACCESSTOKEN", "pipeline")
    try
        let info = Restore.startInfo "dotnet" (path [ "Simple"; "Simple.sln" ])
        Assert.DoesNotContain(info.Environment.Keys, fun k -> k.Equals("DEPCHECK_ADO_TOKEN", StringComparison.OrdinalIgnoreCase))
        Assert.DoesNotContain(info.Environment.Keys, fun k -> k.Equals("SYSTEM_ACCESSTOKEN", StringComparison.OrdinalIgnoreCase))
    finally
        Environment.SetEnvironmentVariable("DEPCHECK_ADO_TOKEN", null)
        Environment.SetEnvironmentVariable("SYSTEM_ACCESSTOKEN", null)
