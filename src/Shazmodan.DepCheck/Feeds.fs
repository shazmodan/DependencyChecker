/// Reads package version lists and .nuspec files from NuGet V3 feeds, for the resolver. Only feeds the user trusts
/// (FeedTrust) are contacted; the others are collected for the report. Answers are cached under the cache folder:
/// a .nuspec for good (a published version does not change), service indexes and version lists for a day.
module Shazmodan.DepCheck.Feeds

open System
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open NuGet.Versioning

type Options =
    { Http: AzureDevOps.Http
      /// Sent only to trusted feeds that may receive it.
      Token: string option
      Policy: FeedTrust.Policy
      CacheDir: string
      Now: unit -> DateTimeOffset
      /// Requests one run may make, cached answers not counted.
      MaxRequests: int }

let defaultMaxRequests = 5000

/// A feed a scanned repository names that the user has not trusted. It was never contacted.
type UntrustedFeed =
    { Url: string
      NamedIn: string list
      /// Packages that were not resolved because they could only have come from this feed.
      Unresolved: string list
      /// Why the feed can never be trusted (http, a local folder ...); None when trusting it is up to the user.
      Reason: string option }

type private UntrustedState =
    { Url: string
      NamedIn: SortedSet<string>
      Unresolved: SortedSet<string>
      Reason: string option }

type Client =
    private
        { Options: Options
          mutable Requests: int
          Warnings: ResizeArray<string>
          Bases: Dictionary<string, Result<string, string>>
          Untrusted: ResizeArray<UntrustedState> }

/// A trusted feed and whether it may receive the token.
type private Source = { Name: string; Url: string; SendToken: bool }

let private limit = 1024L * 1024L
let private dayOld = TimeSpan.FromHours 24.0
let private ci = StringComparer.OrdinalIgnoreCase

/// NuGet's package id rule, so an id from a .nuspec can safely become part of a URL and a cache path.
let private validId = Regex(@"^\w+([_.-]\w+)*$", RegexOptions.CultureInvariant)

let create (options: Options) : Client =
    { Options = options
      Requests = 0
      Warnings = ResizeArray()
      Bases = Dictionary(StringComparer.Ordinal)
      Untrusted = ResizeArray() }

let warnings (c: Client) : string list = List.ofSeq c.Warnings

let untrusted (c: Client) : UntrustedFeed list =
    c.Untrusted
    |> Seq.map (fun (u: UntrustedState) ->
        ({ Url = u.Url
           NamedIn = List.ofSeq u.NamedIn
           Unresolved = List.ofSeq u.Unresolved
           Reason = u.Reason }
        : UntrustedFeed))
    |> List.ofSeq

let private warn (c: Client) (w: string) =
    if not (c.Warnings.Contains w) then
        c.Warnings.Add w

let private get (c: Client) (limit: int64) (sendToken: bool) (url: string) : Result<string, AzureDevOps.HttpError> =
    if c.Requests >= c.Options.MaxRequests then
        warn c $"Stopped after {c.Options.MaxRequests} feed requests; the transitive lists are incomplete."
        Error(AzureDevOps.Failed "the feed request limit was reached")
    else
        c.Requests <- c.Requests + 1
        let token = if sendToken then defaultArg c.Options.Token "" else ""
        match c.Options.Http url token limit with
        | Ok body when int64 body.Length > limit -> Error AzureDevOps.TooLarge
        | r -> r

let private cachePath (c: Client) (feedUrl: string) (parts: string list) =
    let key =
        SHA256.HashData(Encoding.UTF8.GetBytes feedUrl)
        |> Convert.ToHexString
        |> fun h -> h.Substring(0, 16).ToLowerInvariant()
    Path.Combine(Array.ofList (c.Options.CacheDir :: "nuget" :: key :: parts))

/// The answer from the cache when it is fresh enough, else from the feed (then cached). When the feed fails, an
/// older cached answer is used with a warning.
let private fetchUpTo (c: Client) (limit: int64) (feed: Source) (url: string) (path: string) (maxAge: TimeSpan option) =
    let cached =
        try
            if File.Exists path then
                let age = c.Options.Now().UtcDateTime - File.GetLastWriteTimeUtc path
                Some(Safe.readText limit path, (match maxAge with None -> true | Some m -> age < m))
            else
                None
        with _ ->
            None
    match cached with
    | Some(text, true) -> Ok text
    | _ ->
        match get c limit feed.SendToken url, cached with
        | Ok body, _ ->
            try
                Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
                File.WriteAllText(path, body)
                File.SetLastWriteTimeUtc(path, c.Options.Now().UtcDateTime)
            with _ ->
                ()
            Ok body
        | Error e, Some(text, _) ->
            warn c $"{FeedTrust.display feed.Url}: {AzureDevOps.describe e}; using cached feed data."
            Ok text
        | Error e, None -> Error e

let private fetch (c: Client) = fetchUpTo c limit

/// The @id of the first service index resource whose @type starts with `prefix`.
let private resource (serviceIndex: string) (prefix: string) : string option =
    use doc = JsonDocument.Parse serviceIndex
    match doc.RootElement.TryGetProperty "resources" with
    | true, rs when rs.ValueKind = JsonValueKind.Array ->
        rs.EnumerateArray()
        |> Seq.tryPick (fun r ->
            let str (name: string) =
                match r.TryGetProperty name with
                | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                | _ -> None
            match str "@type", str "@id" with
            | Some t, Some id when t.StartsWith(prefix, StringComparison.Ordinal) -> Some id
            | _ -> None)
    | _ -> None

/// A URL a feed's answer points to, when it is https on the feed's own host (and so may be requested).
let private onFeedHost (feed: Source) (url: string) : string option =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, u when u.Scheme = Uri.UriSchemeHttps && u.UserInfo = "" && FeedTrust.sameOrigin u (Uri feed.Url) -> Some u.AbsoluteUri
    | _ -> None

/// The feed's package base address, from its service index. It must be on the feed's own host.
let private baseAddress (c: Client) (feed: Source) : Result<string, string> =
    match c.Bases.TryGetValue feed.Url with
    | true, b -> b
    | _ ->
        let shown = FeedTrust.display feed.Url
        let result =
            match fetch c feed feed.Url (cachePath c feed.Url [ "index.json" ]) (Some dayOld) with
            | Error(AzureDevOps.Status(401 | 403 as code)) when not feed.SendToken ->
                Error
                    $"The feed {shown} answered HTTP {code}. If it needs the Azure DevOps token, add \"sendToken\": true to its \"trustedFeeds\" entry."
            | Error e -> Error $"Could not read the feed {shown}: {AzureDevOps.describe e}."
            | Ok body ->
                try
                    match resource body "PackageBaseAddress/3.0.0" with
                    | None -> Error $"The feed {shown} is not a NuGet V3 feed (no PackageBaseAddress in its service index)."
                    | Some a ->
                        match onFeedHost feed a with
                        | Some parsed -> Ok(if parsed.EndsWith('/') then parsed else parsed + "/")
                        | None ->
                            Error
                                $"The feed {shown} keeps its packages at {FeedTrust.display a}, which is not on the feed's own host; the feed is not used."
                with ex ->
                    Error $"Could not read the service index of {shown}: {ex.Message}"
        match result with
        | Error e -> warn c e
        | Ok _ -> ()
        c.Bases[feed.Url] <- result
        result

let private checkId (id: string) =
    if id.Length <= 100 && validId.IsMatch id then Ok(id.ToLowerInvariant())
    else Error $"'{Safe.clean id}' is not a valid package id; it was not looked up."

let private versionsOn (c: Client) (feed: Source) (id: string) : Result<NuGetVersion list, string> =
    checkId id
    |> Result.bind (fun lower ->
        baseAddress c feed
        |> Result.bind (fun b ->
            match fetch c feed (b + lower + "/index.json") (cachePath c feed.Url [ "packages"; lower; "index.json" ]) (Some dayOld) with
            | Error(AzureDevOps.Status 404) -> Ok []
            | Error e -> Error $"Could not read the versions of {id} from {FeedTrust.display feed.Url}: {AzureDevOps.describe e}."
            | Ok body ->
                try
                    use doc = JsonDocument.Parse body
                    match doc.RootElement.TryGetProperty "versions" with
                    | true, vs when vs.ValueKind = JsonValueKind.Array ->
                        Ok(
                            vs.EnumerateArray()
                            |> Seq.choose (fun v ->
                                if v.ValueKind <> JsonValueKind.String then
                                    None
                                else
                                    let mutable parsed: NuGetVersion = null
                                    if NuGetVersion.TryParse(v.GetString(), &parsed) then Some parsed else None)
                            |> List.ofSeq
                        )
                    | _ -> Ok []
                with ex ->
                    Error $"Could not read the versions of {id} from {FeedTrust.display feed.Url}: {ex.Message}"))

let private nuspecOn (c: Client) (feed: Source) (id: string) (version: NuGetVersion) =
    checkId id
    |> Result.bind (fun lower ->
        baseAddress c feed
        |> Result.bind (fun b ->
            let v = version.ToNormalizedString().ToLowerInvariant()
            match fetch c feed $"{b}{lower}/{v}/{lower}.nuspec" (cachePath c feed.Url [ "packages"; lower; v + ".nuspec" ]) None with
            | Error e -> Error $"Could not read {id} {v} from {FeedTrust.display feed.Url}: {AzureDevOps.describe e}."
            | Ok body ->
                Nuspec.parse body |> Result.mapError (fun e -> $"Could not read {id} {v} from {FeedTrust.display feed.Url}: {e}")))

let private register (c: Client) (feed: NuGetConfig.Feed) (reason: string option) =
    let shown = FeedTrust.display feed.Url
    let state =
        match c.Untrusted |> Seq.tryFind (fun u -> u.Url = shown) with
        | Some s -> s
        | None ->
            let s =
                { Url = shown
                  NamedIn = SortedSet<string>(StringComparer.Ordinal)
                  Unresolved = SortedSet<string>(StringComparer.Ordinal)
                  Reason = reason }
            c.Untrusted.Add s
            s
    for f in feed.NamedIn do
        state.NamedIn.Add f |> ignore
    state

/// The resolver's view of the feeds one project's nuget.config files set up. Feeds named in `always` are tried for
/// every package, after the ones the package source mapping picks (they come from --feed).
let private feedWith (c: Client) (settings: NuGetConfig.Settings) (always: string list) : Resolver.Feed =
    let classified =
        settings.Feeds
        |> List.map (fun f ->
            match FeedTrust.classify c.Options.Policy f.Url with
            | FeedTrust.Trusted sendToken ->
                // classify accepted it, so it parses; request exactly the Uri that was classified
                let url = match FeedTrust.parse f.Url with Ok u -> u.AbsoluteUri | Error _ -> ""
                f, Choice1Of2 { Name = f.Name; Url = url; SendToken = sendToken }
            | FeedTrust.Untrusted -> f, Choice2Of2(register c f None)
            | FeedTrust.NeverTrustable reason -> f, Choice2Of2(register c f (Some reason)))
    let trustedAny = classified |> List.exists (function _, Choice1Of2 _ -> true | _ -> false)
    if not settings.HasMapping && trustedAny then
        for _, v in classified do
            match v with
            | Choice2Of2 u ->
                warn
                    c
                    $"The untrusted feed {u.Url} was skipped and there is no packageSourceMapping, so packages it may hold were looked up on the trusted feeds only; transitive lists may be incomplete or differ from a restore."
            | Choice1Of2 _ -> ()
    let servedBy = Dictionary<string, Source>(ci)
    let versions (id: string) =
        let names = HashSet<string>(NuGetConfig.feedsFor settings id @ always, ci)
        let candidates = classified |> List.filter (fun (f, _) -> names.Contains f.Name)
        let trusted = candidates |> List.choose (function _, Choice1Of2 s -> Some s | _ -> None)
        let untrustedHere = candidates |> List.choose (function _, Choice2Of2 u -> Some u | _ -> None)
        let askAll = trusted.Length > 1 && not settings.HasMapping
        let rec ask (feeds: Source list) (found: (Source * NuGetVersion list) list) (errors: string list) =
            match feeds with
            | [] -> List.rev found, List.rev errors
            | _ when not askAll && not found.IsEmpty -> List.rev found, List.rev errors
            | f :: rest ->
                match versionsOn c f id with
                | Ok [] -> ask rest found errors
                | Ok vs -> ask rest ((f, vs) :: found) errors
                | Error e -> ask rest found (e :: errors)
        let found, errors = ask trusted [] []
        match found with
        | (first, vs) :: others ->
            servedBy[id] <- first
            // a feed that failed may have held the package: say where it came from instead
            for e in errors do
                warn c $"{e.TrimEnd('.')}. {id} was taken from {first.Name} instead."
            if not others.IsEmpty then
                let all = String.Join(", ", (first :: List.map fst others) |> List.map (fun f -> f.Name))
                warn
                    c
                    $"{id} is on more than one feed ({all}); {first.Name} is used. A packageSourceMapping in nuget.config makes sure a package can't be replaced by one of the same name from another feed."
            Ok vs
        | [] when not untrustedHere.IsEmpty ->
            for u in untrustedHere do
                u.Unresolved.Add id |> ignore
            match errors with
            | [] -> Error $"{id} was not found on a trusted feed; see Untrusted package feeds."
            | e :: _ -> Error $"{id} was not found on a trusted feed ({e.TrimEnd('.')}); see Untrusted package feeds."
        | [] when not errors.IsEmpty -> Error errors.Head
        | [] when candidates.IsEmpty ->
            if settings.Feeds.IsEmpty then
                Error $"{id} has no feed: no package feeds are configured."
            elif NuGetConfig.isMapped settings id then
                Error $"{id} has no feed: packageSourceMapping maps it to a feed that is not defined or is disabled."
            else
                Error $"{id} has no feed: it matches no packageSourceMapping pattern."
        | [] ->
            let searched = String.Join(", ", trusted |> List.map (fun f -> f.Name))
            Error $"{id} was not found on the feeds ({searched})."
    { Versions = versions
      Groups =
        fun id version ->
            match servedBy.TryGetValue id with
            | true, feed -> nuspecOn c feed id version
            | _ -> Error $"{id} was not looked up on any feed." }

/// The resolver's view of the feeds one project's nuget.config files set up.
let feedFor (c: Client) (settings: NuGetConfig.Settings) : Resolver.Feed = feedWith c settings []

/// Fills in the transitive packages of every project in the group that has none yet (no assets file, or a remote
/// source), from the feeds its nuget.config files name plus `extraFeeds`, including the packages that flow in through
/// its project references (read through `source`, inside `scanRoot` only). `shown` turns a file path into what the
/// report says. Safe to call from several threads.
let resolveGroup
    (c: Client)
    (extraFeeds: NuGetConfig.Feed list)
    (source: Source.FileSource)
    (scanRoot: string)
    (shown: string -> string)
    (group: SolutionInfo)
    : SolutionInfo * string list =
    lock c (fun () ->
        let warnings = ResizeArray<string>()
        let known = Dictionary<string, Result<ProjectInfo, string>>(StringComparer.Ordinal)
        for p in group.Projects do
            known[p.Path] <- Ok p
        let read (path: string) =
            match known.TryGetValue path with
            | true, r -> r
            | _ ->
                let r =
                    if source.IsLocal && Safe.throughLink scanRoot path then
                        Error $"Skipped {path}: it is reached through a symbolic link or junction."
                    else
                        ProjectReader.readFrom source path
                known[path] <- r
                r
        let projects =
            group.Projects
            |> List.map (fun p ->
                if p.TransitiveFrom.IsSome then
                    p
                else
                    let settings, configWarnings = NuGetConfig.read source scanRoot (Path.GetDirectoryName p.Path)
                    warnings.AddRange configWarnings
                    let settings =
                        { settings with
                            Feeds =
                                (settings.Feeds |> List.map (fun f -> { f with NamedIn = List.map shown f.NamedIn }))
                                @ (extraFeeds
                                   |> List.filter (fun e -> not (settings.Feeds |> List.exists (fun f -> String.Equals(f.Url, e.Url, StringComparison.OrdinalIgnoreCase))))) }
                    let direct = p.Packages |> List.filter (fun x -> x.Kind = Direct)
                    let always = extraFeeds |> List.map (fun f -> f.Name)
                    let references (tfm: string) =
                        let nodes, referenceWarnings = References.build read scanRoot p tfm
                        // they name the project, and come once per framework and per project that reaches them
                        for w in referenceWarnings do
                            if not (warnings.Contains w) then
                                warnings.Add w
                        nodes
                    let outcome =
                        Resolver.resolveWith references (feedWith c settings always) Resolver.defaultLimits p.TargetFrameworks direct p.CentralPins
                    for w in outcome.Warnings do
                        warnings.Add $"{p.Path}: {w}"
                    let extra =
                        outcome.Packages
                        |> List.map (fun x -> { Id = x.Id; Version = x.Version; Kind = Transitive x.BroughtInBy })
                    { p with
                        Packages = p.Packages @ extra
                        TransitiveFrom = Some FromFeeds })
        { group with Projects = projects }, List.ofSeq warnings)

/// nuget.org's vulnerability files are larger than the other answers a feed gives.
let private vulnerabilityLimit = 32L * 1024L * 1024L

let private hashOf (url: string) =
    SHA256.HashData(Encoding.UTF8.GetBytes url) |> Convert.ToHexString |> fun h -> h.Substring(0, 16).ToLowerInvariant()

/// The feed's vulnerability data, or None when its service index has no VulnerabilityInfo resource.
let private vulnerabilitiesOn (c: Client) (feed: Source) : Result<Vulnerabilities.Db option, string> =
    let shown = FeedTrust.display feed.Url
    let offHost (url: string) =
        Error $"The feed {shown} keeps its vulnerability data at {FeedTrust.display url}, which is not on the feed's own host; it is not used."
    let page (db: Result<Vulnerabilities.Db, string>) (url: string) =
        db
        |> Result.bind (fun db ->
            match onFeedHost feed url with
            | None -> offHost url
            | Some u ->
                match fetchUpTo c vulnerabilityLimit feed u (cachePath c feed.Url [ "vulnerabilities"; hashOf u + ".json" ]) (Some dayOld) with
                | Error e -> Error $"Could not read the vulnerability data of {shown}: {AzureDevOps.describe e}."
                | Ok body ->
                    Vulnerabilities.parsePage body
                    |> Result.map (Vulnerabilities.merge db)
                    |> Result.mapError (fun e -> $"Could not read the vulnerability data of {shown}: {e}"))
    match fetch c feed feed.Url (cachePath c feed.Url [ "index.json" ]) (Some dayOld) with
    | Error e -> Error $"Could not read the feed {shown}: {AzureDevOps.describe e}."
    | Ok body ->
        match (try Ok(resource body "VulnerabilityInfo/") with ex -> Error ex.Message) with
        | Error e -> Error $"Could not read the service index of {shown}: {e}"
        | Ok None -> Ok None
        | Ok(Some index) ->
            match onFeedHost feed index with
            | None -> offHost index
            | Some index ->
                match fetchUpTo c vulnerabilityLimit feed index (cachePath c feed.Url [ "vulnerabilities"; "index.json" ]) (Some dayOld) with
                | Error e -> Error $"Could not read the vulnerability data of {shown}: {AzureDevOps.describe e}."
                | Ok body ->
                    Vulnerabilities.parseIndex body
                    |> Result.mapError (fun e -> $"Could not read the vulnerability data of {shown}: {e}")
                    |> Result.bind (List.fold page (Ok Vulnerabilities.empty))
                    |> Result.map Some

type VulnerabilityData =
    { /// The merged data of every trusted feed that has some; None when none had any.
      Db: Vulnerabilities.Db option
      /// Some feed had data, and no trusted feed's data failed to load. A feed without vulnerability data is fine.
      Complete: bool }

/// Known vulnerabilities from every trusted feed among `feedUrls` and the feeds this client already used, merged.
/// Problems are warnings. Untrusted feeds are never contacted.
let vulnerabilities (c: Client) (feedUrls: string list) : VulnerabilityData =
    lock c (fun () ->
        let used = c.Bases |> Seq.filter (fun kv -> Result.isOk kv.Value) |> Seq.map (fun kv -> kv.Key) |> List.ofSeq
        let feeds =
            (feedUrls @ used)
            |> List.choose (fun url ->
                match FeedTrust.classify c.Options.Policy url, FeedTrust.parse url with
                | FeedTrust.Trusted sendToken, Ok u -> Some { Name = FeedTrust.display u.AbsoluteUri; Url = u.AbsoluteUri; SendToken = sendToken }
                | _ -> None)
            |> List.distinctBy (fun f -> f.Url)
        let results = feeds |> List.map (fun f -> f, vulnerabilitiesOn c f)
        let found =
            results
            |> List.choose (fun (f, r) ->
                match r with
                | Ok(Some db) ->
                    match Vulnerabilities.skipped db with
                    | 0 -> ()
                    | 1 -> warn c $"1 vulnerability entry from {f.Name} could not be read and was left out."
                    | n -> warn c $"{n} vulnerability entries from {f.Name} could not be read and were left out."
                    Some db
                | Ok None -> None
                | Error e ->
                    warn c e
                    None)
        let failed = results |> List.exists (fun (_, r) -> Result.isError r)
        match found with
        | [] ->
            warn c "No trusted feed had vulnerability data, so vulnerabilities are not shown."
            { Db = None; Complete = false }
        | first :: rest -> { Db = Some(List.fold Vulnerabilities.merge first rest); Complete = not failed })
