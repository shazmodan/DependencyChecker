module NuGetConfigTests

open System
open System.IO
open System.Text
open Xunit
open Shazmodan.DepCheck

let private root = Path.Combine(Path.GetTempPath(), "depcheck-virtual-repo")

/// An in-memory repository: repository path -> file text.
let private repo (files: (string * string) list) =
    let folders =
        files
        |> List.collect (fun (p, _) ->
            let parts = p.Trim('/').Split('/')
            [ for i in 1 .. parts.Length - 1 -> "/" + String.Join("/", parts[0 .. i - 1]) ])
        |> List.distinct
    let content = Map files
    Source.fromListing root (List.map fst files) folders (fun _ p -> Encoding.UTF8.GetBytes(content[p]))

let private local (repoPath: string) = Path.Combine(root, repoPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar))

let private config (body: string) = $"""<?xml version="1.0" encoding="utf-8"?><configuration>{body}</configuration>"""

let private read files projectDir =
    NuGetConfig.read (repo files) root (local projectDir)

let private feeds (s: NuGetConfig.Settings) = s.Feeds |> List.map (fun f -> f.Name, f.Url)

[<Fact>]
let ``without a nuget.config only nuget.org is used`` () =
    let s, w = read [ "/src/App/App.csproj", "<Project />" ] "/src/App"
    Assert.Equal<(string * string) list>([ "nuget.org", FeedTrust.nugetOrg ], feeds s)
    Assert.Empty w

[<Fact>]
let ``sources are added to nuget.org and the file that names them is kept`` () =
    let files =
        [ "/nuget.config", config """<packageSources><add key="Main" value="https://pkgs.contoso.local/main/index.json" /></packageSources>"""
          "/src/App/App.csproj", "<Project />" ]
    let s, _ = read files "/src/App"
    Assert.Equal<(string * string) list>(
        [ "nuget.org", FeedTrust.nugetOrg; "Main", "https://pkgs.contoso.local/main/index.json" ],
        feeds s
    )
    Assert.Equal<string list>([ local "/nuget.config" ], (s.Feeds |> List.find (fun f -> f.Name = "Main")).NamedIn)

[<Fact>]
let ``the nearest file wins, clear and remove apply, and the file name casing does not matter`` () =
    let files =
        [ "/NuGet.Config",
          config
              """<packageSources><clear /><add key="Outer" value="https://outer.example/index.json" />
                 <add key="Shared" value="https://outer.example/shared.json" /></packageSources>"""
          "/src/nuget.config",
          config
              """<packageSources><add key="Shared" value="https://inner.example/shared.json" /><remove key="Outer" />
                 <add key="Inner" value="https://inner.example/index.json" /></packageSources>"""
          "/src/App/App.csproj", "<Project />" ]
    let s, _ = read files "/src/App"
    Assert.Equal<(string * string) list>(
        [ "Shared", "https://inner.example/shared.json"; "Inner", "https://inner.example/index.json" ],
        feeds s
    )

[<Fact>]
let ``disabled sources are left out`` () =
    let files =
        [ "/nuget.config",
          config
              """<packageSources><add key="Old" value="https://old.example/index.json" /></packageSources>
                 <disabledPackageSources><add key="Old" value="true" /></disabledPackageSources>"""
          "/App.csproj", "<Project />" ]
    let s, _ = read files "/"
    Assert.Equal<(string * string) list>([ "nuget.org", FeedTrust.nugetOrg ], feeds s)

[<Fact>]
let ``a nuget.config outside the scan root is not read`` () =
    let files =
        [ "/nuget.config", config """<packageSources><clear /></packageSources>"""
          "/sub/App/App.csproj", "<Project />" ]
    let s, _ = NuGetConfig.read (repo files) (local "/sub") (local "/sub/App")
    Assert.Equal<(string * string) list>([ "nuget.org", FeedTrust.nugetOrg ], feeds s)

[<Fact>]
let ``a broken or DTD nuget.config is a warning and is skipped`` () =
    let files =
        [ "/nuget.config", """<?xml version="1.0"?><!DOCTYPE c [<!ENTITY x "y">]><configuration />"""
          "/App.csproj", "<Project />" ]
    let s, w = read files "/"
    Assert.Equal<(string * string) list>([ "nuget.org", FeedTrust.nugetOrg ], feeds s)
    Assert.Single w |> ignore

[<Fact>]
let ``package source mapping picks the feeds with the longest matching pattern`` () =
    let files =
        [ "/nuget.config",
          config
              """<packageSources><add key="Main" value="https://pkgs.contoso.local/main/index.json" /></packageSources>
                 <packageSourceMapping>
                   <packageSource key="nuget.org"><package pattern="*" /></packageSource>
                   <packageSource key="Main"><package pattern="Contoso.*" /><package pattern="Exact.Id" /></packageSource>
                 </packageSourceMapping>"""
          "/App.csproj", "<Project />" ]
    let s, _ = read files "/"
    Assert.Equal<string list>([ "Main" ], NuGetConfig.feedsFor s "Contoso.Logging")
    Assert.Equal<string list>([ "Main" ], NuGetConfig.feedsFor s "exact.id")
    Assert.Equal<string list>([ "nuget.org" ], NuGetConfig.feedsFor s "Serilog")

[<Fact>]
let ``an id that matches no pattern has no feed`` () =
    let files =
        [ "/nuget.config",
          config
              """<packageSourceMapping><packageSource key="nuget.org"><package pattern="Serilog*" /></packageSource></packageSourceMapping>"""
          "/App.csproj", "<Project />" ]
    let s, _ = read files "/"
    Assert.Empty(NuGetConfig.feedsFor s "Newtonsoft.Json")

[<Fact>]
let ``without a mapping every feed is a candidate, in order`` () =
    let files =
        [ "/nuget.config", config """<packageSources><add key="Main" value="https://pkgs.contoso.local/main/index.json" /></packageSources>"""
          "/App.csproj", "<Project />" ]
    let s, _ = read files "/"
    Assert.False s.HasMapping
    Assert.Equal<string list>([ "nuget.org"; "Main" ], NuGetConfig.feedsFor s "Anything")

[<Fact>]
let ``works on the disk too`` () =
    Harness.withTempDir (fun dir ->
        File.WriteAllText(Path.Combine(dir, "NuGet.config"), config """<packageSources><clear /><add key="X" value="https://x.example/index.json" /></packageSources>""")
        let s, _ = NuGetConfig.read Source.disk dir dir
        Assert.Equal<(string * string) list>([ "X", "https://x.example/index.json" ], feeds s))
