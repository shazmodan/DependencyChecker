module FeedTrustTests

open System
open System.Text.Json
open Xunit
open Shazmodan.DepCheck

let private artifacts = "https://pkgs.contoso.local/_packaging/Main/nuget/v3/index.json"

let private policy (entries: (string * bool) list) (servers: string list) : FeedTrust.Policy =
    { Trusted = entries |> List.map (fun (url, token) -> ({ Url = url; SendToken = token }: FeedTrust.Entry))
      Servers = servers |> List.map Uri }

let private verdict p url = FeedTrust.classify p url

[<Fact>]
let ``a listed feed is trusted, with or without the token`` () =
    let p = policy [ artifacts, true; FeedTrust.nugetOrg, false ] []
    Assert.Equal(FeedTrust.Trusted true, verdict p artifacts)
    Assert.Equal(FeedTrust.Trusted false, verdict p FeedTrust.nugetOrg)

[<Fact>]
let ``a feed that is not listed is untrusted`` () =
    Assert.Equal(FeedTrust.Untrusted, verdict (policy [ FeedTrust.nugetOrg, false ] []) artifacts)

[<Fact>]
let ``host case and a trailing slash do not matter, path case does`` () =
    let p = policy [ "https://PKGS.contoso.local/feed/v3/index.json/", false ] []
    Assert.Equal(FeedTrust.Trusted false, verdict p "https://pkgs.CONTOSO.local/feed/v3/index.json")
    Assert.Equal(FeedTrust.Untrusted, verdict p "https://pkgs.contoso.local/FEED/v3/index.json")

[<Fact>]
let ``another port or scheme does not match`` () =
    let p = policy [ "https://pkgs.contoso.local/feed/index.json", false ] []
    Assert.Equal(FeedTrust.Untrusted, verdict p "https://pkgs.contoso.local:8443/feed/index.json")
    Assert.Equal(FeedTrust.Trusted false, verdict p "https://pkgs.contoso.local:443/feed/index.json")

[<Fact>]
let ``a trailing star trusts every feed under that path and nothing beside it`` () =
    let p = policy [ "https://pkgs.contoso.local/_packaging/*", false ] []
    Assert.Equal(FeedTrust.Trusted false, verdict p artifacts)
    Assert.Equal(FeedTrust.Untrusted, verdict p "https://pkgs.contoso.local/_packaging2/x/index.json")
    Assert.Equal(FeedTrust.Untrusted, verdict p "https://pkgs.contoso.local/_packaging/../evil/index.json")

[<Fact>]
let ``feeds on a scanned server are trusted and get the token`` () =
    let p = policy [] [ "https://devops.contoso.local/DefaultCollection" ]
    Assert.Equal(FeedTrust.Trusted true, verdict p "https://devops.contoso.local/DefaultCollection/_packaging/Main/nuget/v3/index.json")
    Assert.Equal(FeedTrust.Untrusted, verdict p "https://devops.contoso.local:444/_packaging/Main/nuget/v3/index.json")
    Assert.Equal(FeedTrust.Untrusted, verdict p "https://other.contoso.local/_packaging/Main/nuget/v3/index.json")

[<Theory>]
[<InlineData("http://pkgs.contoso.local/index.json")>]
[<InlineData(@"C:\packages")>]
[<InlineData(@"\\server\share\packages")>]
[<InlineData("../packages")>]
[<InlineData("https://%FEED_HOST%/index.json")>]
[<InlineData("file:///C:/packages")>]
let ``non-https, local and environment-variable feeds can never be trusted`` (url: string) =
    let p = policy [ url, true ] []
    match verdict p url with
    | FeedTrust.NeverTrustable reason -> Assert.False(String.IsNullOrWhiteSpace reason)
    | other -> Assert.Fail $"expected NeverTrustable, got {other}"

[<Fact>]
let ``display removes user info`` () =
    Assert.Equal(artifacts, FeedTrust.display "https://user:secret@pkgs.contoso.local/_packaging/Main/nuget/v3/index.json")
    Assert.Equal(@"C:\packages", FeedTrust.display @"C:\packages")

let private jsonInside (text: string) =
    let start = text.IndexOf('{')
    text.Substring(start, text.LastIndexOf('}') - start + 1)

[<Fact>]
let ``the example names the config file and parses as a trustedFeeds entry`` () =
    let url = "https://user:secret@pkgs.example.net/nuget/v3/index.json?a=1&b=\"2\""
    let text = FeedTrust.howToTrust @"C:\Users\you\AppData\Roaming\depcheck\depcheck.json" false url
    Assert.Contains(@"C:\Users\you\AppData\Roaming\depcheck\depcheck.json", text, StringComparison.Ordinal)
    Assert.DoesNotContain("secret", text, StringComparison.Ordinal)
    Assert.Contains("\"trustedFeeds\"", text, StringComparison.Ordinal)
    Assert.Contains("sendToken", text, StringComparison.Ordinal)
    let s = text.IndexOf("\"trustedFeeds\"", StringComparison.Ordinal)
    use doc = JsonDocument.Parse("{" + text.Substring(s, text.IndexOf(']', s) - s + 1) + "}")
    let entry = doc.RootElement.GetProperty("trustedFeeds")[0]
    Assert.Equal("https://pkgs.example.net/nuget/v3/index.json?a=1&b=\"2\"", entry.GetProperty("url").GetString())

[<Fact>]
let ``with trustedFeeds already in the file the example is a single entry to add`` () =
    let text = FeedTrust.howToTrust "/home/you/.config/depcheck/depcheck.json" true artifacts
    Assert.Contains("add this entry to \"trustedFeeds\"", text, StringComparison.Ordinal)
    use doc = JsonDocument.Parse(jsonInside text)
    Assert.Equal(artifacts, doc.RootElement.GetProperty("url").GetString())

[<Theory>]
[<InlineData(@"https://pkgs.contoso.local\@evil.example/v3/index.json")>]
[<InlineData("https://user:secret@pkgs.contoso.local/_packaging/Main/nuget/v3/index.json")>]
[<InlineData("https://pkgs.contoso.local@evil.example/v3/index.json")>]
[<InlineData("https://pkgs.contoso.local/_packaging/..%2F..%2Fevil/index.json")>]
[<InlineData("https://pkgs.contoso.local/_packaging/x%5c..%5cevil/index.json")>]
let ``a feed URL with a backslash or user info can never be trusted`` (url: string) =
    let p = policy [ artifacts, true; "https://pkgs.contoso.local/*", true ] [ "https://pkgs.contoso.local/" ]
    match verdict p url with
    | FeedTrust.NeverTrustable _ -> ()
    | other -> Assert.Fail $"expected NeverTrustable, got {other}"

[<Fact>]
let ``display never invents a different host`` () =
    Assert.DoesNotContain("https://evil.example", FeedTrust.display @"https://ado.corp\@evil.example/x", StringComparison.Ordinal)
