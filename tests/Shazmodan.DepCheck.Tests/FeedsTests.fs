module FeedsTests

open System
open System.IO
open System.Net
open System.Net.Http
open Xunit
open NuGet.Versioning
open Shazmodan.DepCheck

let private main = "https://pkgs.contoso.local/main/v3/index.json"
let private mainBase = "https://pkgs.contoso.local/main/v3/flat/"
let private orgBase = "https://api.nuget.org/v3-flatcontainer/"

let private serviceIndex (baseUrl: string) =
    $"""{{ "version": "3.0.0", "resources": [ {{ "@id": "{baseUrl}", "@type": "PackageBaseAddress/3.0.0" }} ] }}"""

let private nuspec (deps: string) =
    $"""<package><metadata><id>x</id><version>1.0.0</version><dependencies><group>{deps}</group></dependencies></metadata></package>"""

/// A fake network: URL -> body, recording every request with the token it carried.
type private Net(responses: (string * string) list) =
    let calls = Collections.Generic.List<string * string>()
    let map = Map responses
    member _.Calls = List.ofSeq calls
    member _.Urls = calls |> Seq.map fst |> List.ofSeq
    member _.Http: AzureDevOps.Http =
        fun url token _ ->
            calls.Add((url, token))
            match Map.tryFind url map with
            | Some "401" -> Error(AzureDevOps.Status 401)
            | Some "500" -> Error(AzureDevOps.Status 500)
            | Some body -> Ok body
            | None -> Error(AzureDevOps.Status 404)

let private standard =
    [ FeedTrust.nugetOrg, serviceIndex orgBase
      orgBase + "serilog/index.json", """{ "versions": [ "3.0.0", "3.1.1" ] }"""
      orgBase + "serilog/3.1.1/serilog.nuspec", nuspec """<dependency id="Microsoft.Extensions.Logging.Abstractions" version="8.0.0" />"""
      main, serviceIndex mainBase
      mainBase + "contoso.logging/index.json", """{ "versions": [ "1.0.0" ] }"""
      mainBase + "contoso.logging/1.0.0/contoso.logging.nuspec", nuspec "" ]

let private settings (feeds: (string * string) list) (mapping: (string * string list) list) : NuGetConfig.Settings =
    { Feeds = feeds |> List.map (fun (n, u) -> ({ Name = n; Url = u; NamedIn = [ "/repo/nuget.config" ] }: NuGetConfig.Feed))
      HasMapping = not mapping.IsEmpty
      Mapping = mapping }

let private both = settings [ "nuget.org", FeedTrust.nugetOrg; "Main", main ] []

let private policy (trusted: (string * bool) list) : FeedTrust.Policy =
    { Trusted = trusted |> List.map (fun (u, t) -> ({ Url = u; SendToken = t }: FeedTrust.Entry))
      Servers = [] }

let private client (net: Net) (p: FeedTrust.Policy) (cache: string) (now: DateTimeOffset) =
    Feeds.create
        { Http = net.Http
          Token = Some "secret-token"
          Policy = p
          CacheDir = cache
          Now = fun () -> now
          MaxRequests = 100 }

let private withCache f =
    Harness.withTempDir (fun dir -> f dir)

let private now = DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero)

let private versions (feed: Resolver.Feed) id =
    feed.Versions id |> Result.map (List.map (fun (v: NuGetVersion) -> v.ToNormalizedString()))

[<Fact>]
let ``reads versions and dependencies through the feed's package base address`` () =
    withCache (fun cache ->
        let net = Net standard
        let c = client net (policy [ FeedTrust.nugetOrg, false ]) cache now
        let feed = Feeds.feedFor c (settings [ "nuget.org", FeedTrust.nugetOrg ] [])
        Assert.Equal(Ok [ "3.0.0"; "3.1.1" ], versions feed "Serilog")
        let groups = Fixtures.ok (feed.Groups "Serilog" (NuGetVersion.Parse "3.1.1"))
        Assert.Equal("Microsoft.Extensions.Logging.Abstractions", (Nuspec.dependenciesFor "net8.0" groups).Head.Id)
        Assert.Equal<string list>(
            [ FeedTrust.nugetOrg; orgBase + "serilog/index.json"; orgBase + "serilog/3.1.1/serilog.nuspec" ],
            net.Urls
        ))

[<Fact>]
let ``an untrusted feed gets no request and is reported with what it left unresolved`` () =
    withCache (fun cache ->
        let net = Net standard
        let c = client net (policy [ FeedTrust.nugetOrg, false ]) cache now
        let feed = Feeds.feedFor c both
        Assert.True(Result.isError (feed.Versions "Contoso.Logging"))
        Assert.DoesNotContain(net.Urls, fun u -> u.StartsWith("https://pkgs.contoso.local", StringComparison.Ordinal))
        let u = Assert.Single(Feeds.untrusted c)
        Assert.Equal(main, u.Url)
        Assert.Equal<string list>([ "/repo/nuget.config" ], u.NamedIn)
        Assert.Equal<string list>([ "Contoso.Logging" ], u.Unresolved)
        Assert.Equal(None, u.Reason))

[<Fact>]
let ``an http feed is reported with the reason it can never be trusted`` () =
    withCache (fun cache ->
        let net = Net standard
        let c = client net (policy [ FeedTrust.nugetOrg, false; "http://plain.example/index.json", false ]) cache now
        Feeds.feedFor c (settings [ "nuget.org", FeedTrust.nugetOrg; "Plain", "http://plain.example/index.json" ] []) |> ignore
        let u = Assert.Single(Feeds.untrusted c)
        Assert.True(u.Reason.IsSome)
        Assert.DoesNotContain(net.Urls, fun u -> u.Contains("plain.example", StringComparison.Ordinal)))

[<Fact>]
let ``the token goes only to a feed trusted with sendToken`` () =
    withCache (fun cache ->
        let net = Net standard
        let c = client net (policy [ FeedTrust.nugetOrg, false; main, true ]) cache now
        let feed = Feeds.feedFor c both
        Fixtures.ok (feed.Versions "Serilog") |> ignore
        Fixtures.ok (feed.Versions "Contoso.Logging") |> ignore
        for url, token in net.Calls do
            let expected = if url.StartsWith("https://pkgs.contoso.local/", StringComparison.Ordinal) then "secret-token" else ""
            Assert.True((expected = token), $"{url} got token '{token}'"))

[<Fact>]
let ``a trusted feed without sendToken gets no token`` () =
    withCache (fun cache ->
        let net = Net standard
        let c = client net (policy [ main, false ]) cache now
        Fixtures.ok ((Feeds.feedFor c (settings [ "Main", main ] [])).Versions "Contoso.Logging") |> ignore
        Assert.All(net.Calls, fun (_, token) -> Assert.Equal("", token)))

[<Fact>]
let ``a 401 without a token suggests sendToken`` () =
    withCache (fun cache ->
        let net = Net [ main, "401" ]
        let c = client net (policy [ main, false ]) cache now
        let r = (Feeds.feedFor c (settings [ "Main", main ] [])).Versions "Contoso.Logging"
        Assert.True(Result.isError r)
        Assert.Contains(Feeds.warnings c, fun w -> w.Contains("sendToken", StringComparison.Ordinal)))

[<Fact>]
let ``a package base address on another host is refused`` () =
    withCache (fun cache ->
        let net = Net [ main, serviceIndex "https://elsewhere.example/flat/" ]
        let c = client net (policy [ main, true ]) cache now
        let r = (Feeds.feedFor c (settings [ "Main", main ] [])).Versions "Contoso.Logging"
        Assert.True(Result.isError r)
        Assert.DoesNotContain(net.Urls, fun u -> u.Contains("elsewhere", StringComparison.Ordinal))
        Assert.Contains(Feeds.warnings c, fun w -> w.Contains("elsewhere.example", StringComparison.Ordinal)))

[<Fact>]
let ``a mapped package is only looked for on its feed`` () =
    withCache (fun cache ->
        let net = Net standard
        let c = client net (policy [ FeedTrust.nugetOrg, false; main, true ]) cache now
        let s = settings [ "nuget.org", FeedTrust.nugetOrg; "Main", main ] [ "Main", [ "Contoso.*" ]; "nuget.org", [ "*" ] ]
        let feed = Feeds.feedFor c s
        Fixtures.ok (feed.Versions "Contoso.Logging") |> ignore
        Assert.DoesNotContain(net.Urls, fun u -> u.StartsWith(orgBase, StringComparison.Ordinal)))

[<Fact>]
let ``a mapped package whose only feed is untrusted is reported as unresolved`` () =
    withCache (fun cache ->
        let net = Net standard
        let c = client net (policy [ FeedTrust.nugetOrg, false ]) cache now
        let s = settings [ "nuget.org", FeedTrust.nugetOrg; "Main", main ] [ "Main", [ "Contoso.*" ]; "nuget.org", [ "*" ] ]
        Assert.True(Result.isError ((Feeds.feedFor c s).Versions "Contoso.Logging"))
        Assert.DoesNotContain(net.Urls, fun u -> u.Contains("contoso.logging", StringComparison.Ordinal))
        Assert.Equal<string list>([ "Contoso.Logging" ], (Assert.Single(Feeds.untrusted c)).Unresolved))

[<Fact>]
let ``without a mapping, a package on two trusted feeds is a dependency-confusion warning`` () =
    withCache (fun cache ->
        let net =
            Net(
                standard
                @ [ mainBase + "serilog/index.json", """{ "versions": [ "3.1.1" ] }""" ]
            )
        let c = client net (policy [ FeedTrust.nugetOrg, false; main, true ]) cache now
        Fixtures.ok ((Feeds.feedFor c both).Versions "Serilog") |> ignore
        Assert.Contains(Feeds.warnings c, fun w -> w.Contains("Serilog", StringComparison.Ordinal) && w.Contains("packageSourceMapping", StringComparison.Ordinal)))

[<Fact>]
let ``an id that cannot be a package id is refused without a request`` () =
    withCache (fun cache ->
        let net = Net standard
        let c = client net (policy [ FeedTrust.nugetOrg, false ]) cache now
        let feed = Feeds.feedFor c (settings [ "nuget.org", FeedTrust.nugetOrg ] [])
        Assert.True(Result.isError (feed.Versions "../../evil"))
        Assert.DoesNotContain(net.Urls, fun u -> u.Contains("evil", StringComparison.Ordinal)))

[<Fact>]
let ``cached answers avoid the network until the version list is a day old`` () =
    withCache (fun cache ->
        let first = Net standard
        let feed1 = Feeds.feedFor (client first (policy [ FeedTrust.nugetOrg, false ]) cache now) (settings [ "nuget.org", FeedTrust.nugetOrg ] [])
        Fixtures.ok (feed1.Versions "Serilog") |> ignore
        Fixtures.ok (feed1.Groups "Serilog" (NuGetVersion.Parse "3.1.1")) |> ignore
        let second = Net standard
        let feed2 = Feeds.feedFor (client second (policy [ FeedTrust.nugetOrg, false ]) cache (now.AddHours 1.0)) (settings [ "nuget.org", FeedTrust.nugetOrg ] [])
        Fixtures.ok (feed2.Versions "Serilog") |> ignore
        Fixtures.ok (feed2.Groups "Serilog" (NuGetVersion.Parse "3.1.1")) |> ignore
        Assert.Empty second.Urls
        let third = Net standard
        let feed3 = Feeds.feedFor (client third (policy [ FeedTrust.nugetOrg, false ]) cache (now.AddDays 2.0)) (settings [ "nuget.org", FeedTrust.nugetOrg ] [])
        Fixtures.ok (feed3.Versions "Serilog") |> ignore
        Fixtures.ok (feed3.Groups "Serilog" (NuGetVersion.Parse "3.1.1")) |> ignore
        Assert.Equal<string list>([ FeedTrust.nugetOrg; orgBase + "serilog/index.json" ], third.Urls))

[<Fact>]
let ``a stale cached version list is used with a warning when the feed fails`` () =
    withCache (fun cache ->
        let first = Net standard
        let s = settings [ "nuget.org", FeedTrust.nugetOrg ] []
        Fixtures.ok ((Feeds.feedFor (client first (policy [ FeedTrust.nugetOrg, false ]) cache now) s).Versions "Serilog") |> ignore
        let down = Net []
        let c = client down (policy [ FeedTrust.nugetOrg, false ]) cache (now.AddDays 2.0)
        Assert.Equal(Ok [ "3.0.0"; "3.1.1" ], versions (Feeds.feedFor c s) "Serilog")
        Assert.Contains(Feeds.warnings c, fun w -> w.Contains("cached", StringComparison.Ordinal)))

[<Fact>]
let ``the request limit stops further requests`` () =
    withCache (fun cache ->
        let net = Net standard
        let c =
            Feeds.create
                { Http = net.Http
                  Token = None
                  Policy = policy [ FeedTrust.nugetOrg, false ]
                  CacheDir = cache
                  Now = fun () -> now
                  MaxRequests = 2 }
        let feed = Feeds.feedFor c (settings [ "nuget.org", FeedTrust.nugetOrg ] [])
        Fixtures.ok (feed.Versions "Serilog") |> ignore
        Assert.True(Result.isError (feed.Groups "Serilog" (NuGetVersion.Parse "3.1.1")))
        Assert.Equal(2, net.Urls.Length))

// ---------- the real HTTP function without a token ----------

let private respond (code: HttpStatusCode) (location: string option) (body: string) =
    let r = new HttpResponseMessage(code, Content = new StringContent(body))
    location |> Option.iter (fun l -> r.Headers.Location <- Uri l)
    r

[<Fact>]
let ``without a token no credentials are sent and redirects stay on the same host`` () =
    let seen = Collections.Generic.List<string * bool>()
    let send (req: HttpRequestMessage) _ =
        seen.Add((string req.RequestUri, not (isNull req.Headers.Authorization)))
        match string req.RequestUri with
        | "https://api.nuget.org/v3/index.json" -> respond HttpStatusCode.Found (Some "https://cdn.example/index.json") ""
        | "https://cdn.example/index.json" -> respond HttpStatusCode.OK None "ok"
        | "https://api.nuget.org/insecure" -> respond HttpStatusCode.Found (Some "http://cdn.example/x") ""
        | _ -> respond HttpStatusCode.NotFound None ""
    let http = AzureDevOps.getWith send
    Assert.True(Result.isError (http "https://api.nuget.org/v3/index.json" "" 1000L))
    Assert.True(Result.isError (http "https://api.nuget.org/insecure" "" 1000L))
    Assert.All(seen, fun (_, auth) -> Assert.False auth)
    Assert.DoesNotContain(seen, fun (u, _) -> u.StartsWith("http:", StringComparison.Ordinal))
    Assert.DoesNotContain(seen, fun (u, _) -> u.Contains("cdn.example", StringComparison.Ordinal))

[<Fact>]
let ``a backslash trick in a feed URL sends nothing, and no token, to another host`` () =
    withCache (fun cache ->
        let net = Net standard
        let p: FeedTrust.Policy = { Trusted = []; Servers = [ Uri "https://pkgs.contoso.local/" ] }
        let c = client net p cache now
        let feed = Feeds.feedFor c (settings [ "x", @"https://pkgs.contoso.local\@evil.example/v3/index.json" ] [])
        Assert.True(Result.isError (feed.Versions "Serilog"))
        Assert.Empty net.Calls
        Assert.True((Assert.Single(Feeds.untrusted c)).Reason.IsSome))

[<Fact>]
let ``requests go to the URL that was classified`` () =
    withCache (fun cache ->
        let net = Net standard
        let c = client net (policy [ main, true ]) cache now
        Fixtures.ok ((Feeds.feedFor c (settings [ "Main", "https://PKGS.contoso.local/main/v3/index.json" ] [])).Versions "Contoso.Logging") |> ignore
        Assert.All(net.Urls, fun u -> Assert.StartsWith("https://pkgs.contoso.local/", u, StringComparison.Ordinal)))

[<Fact>]
let ``without a mapping, an untrusted feed beside trusted ones makes a warning`` () =
    withCache (fun cache ->
        let net = Net standard
        let c = client net (policy [ FeedTrust.nugetOrg, false ]) cache now
        Fixtures.ok ((Feeds.feedFor c both).Versions "Serilog") |> ignore
        Assert.Contains(Feeds.warnings c, fun w -> w.Contains(main, StringComparison.Ordinal) && w.Contains("incomplete", StringComparison.Ordinal)))

[<Fact>]
let ``a failing earlier feed is a warning when a later feed has the package`` () =
    withCache (fun cache ->
        let net = Net(standard @ [ mainBase + "serilog/index.json", "500" ])
        let c = client net (policy [ main, true; FeedTrust.nugetOrg, false ]) cache now
        let s = settings [ "Main", main; "nuget.org", FeedTrust.nugetOrg ] []
        Fixtures.ok ((Feeds.feedFor c s).Versions "Serilog") |> ignore
        Assert.Contains(Feeds.warnings c, fun w -> w.Contains("Serilog", StringComparison.Ordinal) && w.Contains("nuget.org", StringComparison.Ordinal) && w.Contains("HTTP 500", StringComparison.Ordinal)))

[<Fact>]
let ``no feeds at all, and a mapping to an undefined feed, are told apart`` () =
    withCache (fun cache ->
        let c = client (Net standard) (policy [ FeedTrust.nugetOrg, false ]) cache now
        let none = (Feeds.feedFor c (settings [] [])).Versions "Serilog"
        Assert.Equal(Error "Serilog has no feed: no package feeds are configured.", none)
        let undefined = (Feeds.feedFor c (settings [ "nuget.org", FeedTrust.nugetOrg ] [ "Gone", [ "Serilog" ] ])).Versions "Serilog"
        Assert.Equal(Error "Serilog has no feed: packageSourceMapping maps it to a feed that is not defined or is disabled.", undefined)
        let unmapped = (Feeds.feedFor c (settings [ "nuget.org", FeedTrust.nugetOrg ] [ "nuget.org", [ "Other.*" ] ])).Versions "Serilog"
        Assert.Equal(Error "Serilog has no feed: it matches no packageSourceMapping pattern.", unmapped))

// ---- vulnerabilities ----

let private vulnIndex = "https://api.nuget.org/v3/vulnerabilities/index.json"
let private vulnPage = "https://api.nuget.org/v3/vulnerabilities/base.json"

let private withVulnerabilities (indexUrl: string) (pageUrl: string) =
    [ FeedTrust.nugetOrg,
      $"""{{ "version": "3.0.0", "resources": [ {{ "@id": "{orgBase}", "@type": "PackageBaseAddress/3.0.0" }}, {{ "@id": "{indexUrl}", "@type": "VulnerabilityInfo/6.7.0" }} ] }}"""
      indexUrl, $"""[ {{ "@name": "base", "@id": "{pageUrl}", "@updated": "2026-12-01T00:00:00Z" }} ]"""
      pageUrl, """{ "serilog": [ { "url": "https://github.com/advisories/GHSA-1", "severity": 2, "versions": "[3.0.0, 3.1.0)" } ] }""" ]

let private severities (data: Feeds.VulnerabilityData) id version =
    data.Db |> Option.map (fun db -> Vulnerabilities.find db id version |> List.map (fun a -> a.Severity))

[<Fact>]
let ``vulnerabilities are read from a trusted feed's VulnerabilityInfo resource and cached for a day`` () =
    withCache (fun cache ->
        let net = Net(withVulnerabilities vulnIndex vulnPage)
        let db = Feeds.vulnerabilities (client net (policy [ FeedTrust.nugetOrg, false ]) cache now) [ FeedTrust.nugetOrg ]
        Assert.True db.Complete
        Assert.Equal(Some [ Vulnerabilities.High ], severities db "Serilog" "3.0.0")
        Assert.Equal(Some [], severities db "Serilog" "3.1.1")
        Assert.Equal<string list>([ FeedTrust.nugetOrg; vulnIndex; vulnPage ], net.Urls)
        let again = Net []
        let cached = Feeds.vulnerabilities (client again (policy [ FeedTrust.nugetOrg, false ]) cache (now.AddHours 23.0)) [ FeedTrust.nugetOrg ]
        Assert.Equal(Some [ Vulnerabilities.High ], severities cached "Serilog" "3.0.0")
        Assert.Empty again.Urls)

[<Fact>]
let ``feeds already used for resolving are asked for vulnerabilities too`` () =
    withCache (fun cache ->
        let net = Net(withVulnerabilities vulnIndex vulnPage @ standard.Tail)
        let c = client net (policy [ FeedTrust.nugetOrg, false ]) cache now
        (Feeds.feedFor c (settings [ "nuget.org", FeedTrust.nugetOrg ] [])).Versions "Serilog" |> ignore
        Assert.Equal(Some [ Vulnerabilities.High ], severities (Feeds.vulnerabilities c []) "Serilog" "3.0.0"))

[<Fact>]
let ``an untrusted feed is never asked for vulnerabilities`` () =
    withCache (fun cache ->
        let net = Net(withVulnerabilities vulnIndex vulnPage)
        let db = Feeds.vulnerabilities (client net (policy []) cache now) [ FeedTrust.nugetOrg ]
        Assert.Equal(None, db.Db)
        Assert.False db.Complete
        Assert.Empty net.Urls)

[<Fact>]
let ``without vulnerability data on any feed there is none, with a warning`` () =
    withCache (fun cache ->
        let net = Net standard
        let c = client net (policy [ FeedTrust.nugetOrg, false ]) cache now
        let data = Feeds.vulnerabilities c [ FeedTrust.nugetOrg ]
        Assert.Equal(None, data.Db)
        Assert.False data.Complete
        Assert.Contains(Feeds.warnings c, fun w -> w.Contains("vulnerab", StringComparison.Ordinal)))

[<Theory>]
[<InlineData("https://elsewhere.example/index.json", "https://api.nuget.org/v3/vulnerabilities/base.json")>]
[<InlineData("https://api.nuget.org/v3/vulnerabilities/index.json", "https://elsewhere.example/base.json")>]
[<InlineData("https://api.nuget.org/v3/vulnerabilities/index.json", "http://api.nuget.org/v3/vulnerabilities/base.json")>]
let ``vulnerability data on another host or over http is refused without a request`` (indexUrl: string, pageUrl: string) =
    withCache (fun cache ->
        let net = Net(withVulnerabilities indexUrl pageUrl)
        let c = client net (policy [ FeedTrust.nugetOrg, false ]) cache now
        Assert.Equal(None, (Feeds.vulnerabilities c [ FeedTrust.nugetOrg ]).Db)
        Assert.DoesNotContain(net.Urls, fun u -> u.Contains("elsewhere", StringComparison.Ordinal) || u.StartsWith("http:", StringComparison.Ordinal))
        Assert.Contains(Feeds.warnings c, fun w -> w.Contains("own host", StringComparison.Ordinal)))

[<Fact>]
let ``vulnerability files may be larger than other feed answers`` () =
    withCache (fun cache ->
        let limits = Collections.Generic.Dictionary<string, int64>()
        let net = Net(withVulnerabilities vulnIndex vulnPage)
        let http: AzureDevOps.Http =
            fun url token limit ->
                limits[url] <- limit
                net.Http url token limit
        let c =
            Feeds.create
                { Http = http
                  Token = None
                  Policy = policy [ FeedTrust.nugetOrg, false ]
                  CacheDir = cache
                  Now = fun () -> now
                  MaxRequests = 100 }
        Feeds.vulnerabilities c [ FeedTrust.nugetOrg ] |> ignore
        Assert.True(limits[vulnPage] > limits[FeedTrust.nugetOrg]))

[<Fact>]
let ``a trusted feed whose vulnerability data fails makes the data incomplete, even when another feed had some`` () =
    withCache (fun cache ->
        let net = Net(withVulnerabilities vulnIndex vulnPage @ [ main, $"""{{ "version": "3.0.0", "resources": [ {{ "@id": "{mainBase}", "@type": "PackageBaseAddress/3.0.0" }}, {{ "@id": "https://pkgs.contoso.local/main/v3/vuln/index.json", "@type": "VulnerabilityInfo/6.7.0" }} ] }}"""; "https://pkgs.contoso.local/main/v3/vuln/index.json", "500" ])
        let c = client net (policy [ FeedTrust.nugetOrg, false; main, false ]) cache now
        let data = Feeds.vulnerabilities c [ FeedTrust.nugetOrg; main ]
        Assert.Equal(Some [ Vulnerabilities.High ], severities data "Serilog" "3.0.0")
        Assert.False data.Complete)

[<Fact>]
let ``a feed without vulnerability data beside one with it leaves the data complete`` () =
    withCache (fun cache ->
        let net = Net(withVulnerabilities vulnIndex vulnPage @ [ main, serviceIndex mainBase ])
        let c = client net (policy [ FeedTrust.nugetOrg, false; main, false ]) cache now
        Assert.True (Feeds.vulnerabilities c [ FeedTrust.nugetOrg; main ]).Complete)

[<Fact>]
let ``skipped vulnerability entries are a warning`` () =
    withCache (fun cache ->
        let net =
            Net(
                withVulnerabilities vulnIndex vulnPage
                |> List.map (fun (u, b) ->
                    if u = vulnPage then u, """{ "serilog": [ { "url": "https://x/1", "severity": 7, "versions": "[1.0.0, )" } ] }""" else u, b)
            )
        let c = client net (policy [ FeedTrust.nugetOrg, false ]) cache now
        Feeds.vulnerabilities c [ FeedTrust.nugetOrg ] |> ignore
        Assert.Contains(Feeds.warnings c, fun w -> w.Contains("1 vulnerability entry", StringComparison.Ordinal)))
