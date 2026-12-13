/// Which package feeds the user has sanctioned. A scanned repository may name feeds, but only the user trusts them.
module Shazmodan.DepCheck.FeedTrust

open System
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.RegularExpressions

let nugetOrg = "https://api.nuget.org/v3/index.json"

/// A `trustedFeeds` entry. A URL ending in `/*` trusts every feed under that path.
type Entry = { Url: string; SendToken: bool }

type Policy =
    { Trusted: Entry list
      /// Azure DevOps servers scanned in this run: their feeds are trusted and get the token.
      Servers: Uri list }

type Verdict =
    | Trusted of sendToken: bool
    | Untrusted
    | NeverTrustable of reason: string

let private envVar = Regex(@"%[^%/\\]+%", RegexOptions.CultureInvariant)

/// A feed URL depcheck may ever contact: absolute https, with no environment variables to expand, no backslash (which
/// parsers disagree on) and no user name or password. Requests use the parsed Uri, never the original text.
let parse (url: string) : Result<Uri, string> =
    if String.IsNullOrWhiteSpace url then
        Error "the feed URL is empty"
    elif url.Contains(char 92) then
        Error "it contains a backslash, which can hide the real host"
    elif url.Contains("%2f", StringComparison.OrdinalIgnoreCase) || url.Contains("%5c", StringComparison.OrdinalIgnoreCase) then
        Error "it contains an encoded slash, which can hide the real path"
    elif envVar.IsMatch url then
        Error "it contains an environment variable (%...%), which depcheck never expands"
    else
        match Uri.TryCreate(url.Trim(), UriKind.Absolute) with
        | true, u when u.Scheme = Uri.UriSchemeHttps && u.UserInfo <> "" ->
            Error "it contains a user name or password; depcheck never sends credentials from a feed URL"
        | true, u when u.Scheme = Uri.UriSchemeHttps -> Ok u
        | true, u when u.Scheme = Uri.UriSchemeHttp -> Error "it uses http; depcheck only reads feeds over https"
        | true, u when u.IsFile || u.IsUnc -> Error "it is a local folder or file share; depcheck only reads feeds over https"
        | true, u -> Error $"it uses {u.Scheme}; depcheck only reads feeds over https"
        | _ -> Error "it is a local folder or not a URL; depcheck only reads feeds over https"

/// Same scheme, host and port.
let sameOrigin (a: Uri) (b: Uri) =
    String.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
    && String.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
    && a.Port = b.Port

let private path (u: Uri) = u.AbsolutePath.TrimEnd '/'

let private matches (entry: string) (u: Uri) =
    let star = entry.EndsWith("/*", StringComparison.Ordinal)
    let entry = if star then entry.Substring(0, entry.Length - 2) else entry
    match parse entry with
    | Error _ -> false
    | Ok e when not (sameOrigin e u) -> false
    | Ok e when star -> path u = path e || (path u).StartsWith(path e + "/", StringComparison.Ordinal)
    | Ok e -> path u = path e && String.Equals(e.Query, u.Query, StringComparison.Ordinal)

let classify (policy: Policy) (url: string) : Verdict =
    match parse url with
    | Error reason -> NeverTrustable reason
    | Ok u ->
        let onServer = policy.Servers |> List.exists (sameOrigin u)
        match policy.Trusted |> List.filter (fun e -> matches e.Url u) with
        | [] when onServer -> Trusted true
        | [] -> Untrusted
        | entries -> Trusted(onServer || entries |> List.exists (fun e -> e.SendToken))

/// The URL without user info (`user:password@`), for showing to people only: never request what this returns.
let display (url: string) : string =
    match url.IndexOf("://", StringComparison.Ordinal) with
    | -1 -> url
    | i ->
        let start = i + 3
        let authorityEnd =
            match url.IndexOfAny([| '/'; char 92; '?'; '#' |], start) with
            | -1 -> url.Length
            | e -> e
        match url.LastIndexOf('@', authorityEnd - 1, authorityEnd - start) with
        | -1 -> url
        | at -> url.Substring(0, start) + url.Substring(at + 1)

let private json = JsonSerializerOptions(Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)

/// How to trust a feed: the `trustedFeeds` entry to put in the user's depcheck.json.
let howToTrust (configPath: string) (hasTrustedFeeds: bool) (url: string) : string =
    let quoted = JsonSerializer.Serialize(display url, json)
    let token = "Add \"sendToken\": true to the entry if the feed needs the Azure DevOps token."
    if hasTrustedFeeds then
        $"To trust it, add this entry to \"trustedFeeds\" in {configPath}:\n  {{ \"url\": {quoted} }}\n{token}"
    else
        $"To trust it, add it to {configPath}:\n  \"trustedFeeds\": [\n    {{ \"url\": {quoted} }}\n  ]\n{token}"
