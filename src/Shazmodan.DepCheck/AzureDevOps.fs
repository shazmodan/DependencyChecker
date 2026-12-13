/// Reads repositories on an on-prem Azure DevOps Server over its REST API (api-version 5.0), without cloning and
/// without running anything from them. Every request goes through an injected `Http` function.
module Shazmodan.DepCheck.AzureDevOps

open System
open System.IO
open System.Net.Http
open System.Text
open System.Text.Json

type HttpError =
    | Status of int
    | TooLarge
    | Failed of string

/// GET `url` with `token`; the body, or an error when it is larger than the given number of bytes.
type Http = string -> string -> int64 -> Result<string, HttpError>

let describe (e: HttpError) =
    match e with
    | Status 203 -> "HTTP 203 (the server answered with a sign-in page)"
    | Status code -> $"HTTP {code}"
    | TooLarge -> "the response is too large"
    | Failed m -> m

type Level =
    | Server
    | Collection of collection: string
    | Project of collection: string * project: string
    | Repository of collection: string * project: string * repository: string

type Target = { Url: string; Base: Uri; Level: Level }

/// `https://host/`, `/{collection}`, `/{collection}/{project}` or `/{collection}/{project}/_git/{repo}`.
let parse (url: string) : Result<Target, string> =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | false, _ -> Error $"Not a valid URL: {url}"
    | true, u when u.Scheme <> Uri.UriSchemeHttps -> Error $"Only https Azure DevOps URLs are accepted: {url}"
    | true, u when u.UserInfo <> "" -> Error "An Azure DevOps URL must not contain a user name or password; put the token in DEPCHECK_ADO_TOKEN."
    | true, u ->
        let segments =
            u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            |> Array.map Uri.UnescapeDataString
            |> List.ofArray
        let level =
            match segments with
            | [] -> Ok Server
            | [ c ] -> Ok(Collection c)
            | [ c; p ] -> Ok(Project(c, p))
            | [ c; p; git; r ] when git.Equals("_git", StringComparison.OrdinalIgnoreCase) -> Ok(Repository(c, p, r))
            | _ -> Error $"Not an Azure DevOps server, collection, team project or repository URL: {url}"
        level
        |> Result.map (fun l ->
            { Url = url
              Base = Uri(u.GetLeftPart UriPartial.Authority + "/")
              Level = l })

/// The token goes only to the exact host and port of the target, and only over https. Redirects are checked with
/// this too.
let mayReceiveToken (target: Uri) (request: Uri) : bool =
    request.IsAbsoluteUri
    && request.Scheme = Uri.UriSchemeHttps
    && String.Equals(request.Host, target.Host, StringComparison.OrdinalIgnoreCase)
    && request.Port = target.Port

let private client =
    lazy (new HttpClient(new HttpClientHandler(AllowAutoRedirect = false, UseDefaultCredentials = false), Timeout = TimeSpan.FromMinutes 2.0))

/// One request, whole body included, may take this long.
let private requestTimeout = TimeSpan.FromMinutes 5.0

/// GET with basic authentication, through `send`. Redirects are followed only where mayReceiveToken allows, and the
/// body is read no further than the limit. An empty token sends no credentials; such a request may be redirected to
/// another host, but never away from https.
let getWith (send: HttpRequestMessage -> Threading.CancellationToken -> HttpResponseMessage) : Http =
    fun url token limit ->
        try
            use cts = new Threading.CancellationTokenSource(requestTimeout)
            let target = Uri url
            let anonymous = String.IsNullOrEmpty token
            let rec go (u: Uri) hops =
                if hops > 5 then
                    Error(Failed "too many redirects")
                elif not (u.IsAbsoluteUri && u.Scheme = Uri.UriSchemeHttps) then
                    Error(Failed $"refused to follow a redirect to {u.Scheme}://{u.Host}")
                elif not anonymous && not (mayReceiveToken target u) then
                    Error(Failed $"refused to follow a redirect to {u.Scheme}://{u.Host}")
                else
                    use request = new HttpRequestMessage(HttpMethod.Get, u)
                    if not anonymous then
                        request.Headers.Authorization <-
                            Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + token)))
                    request.Headers.Accept.ParseAdd "application/json"
                    use response = send request cts.Token
                    let code = int response.StatusCode
                    if code >= 300 && code < 400 && not (isNull response.Headers.Location) then
                        let next = if response.Headers.Location.IsAbsoluteUri then response.Headers.Location else Uri(u, response.Headers.Location)
                        go next (hops + 1)
                    elif code = 203 || not response.IsSuccessStatusCode then
                        Error(Status code)
                    elif response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value > limit then
                        Error TooLarge
                    else
                        use s = response.Content.ReadAsStream cts.Token
                        use buffer = new MemoryStream()
                        let chunk = Array.zeroCreate<byte> 81920
                        let read () = s.ReadAsync(chunk, 0, chunk.Length, cts.Token).GetAwaiter().GetResult()
                        let mutable n = read ()
                        let mutable tooBig = false
                        while n > 0 && not tooBig do
                            buffer.Write(chunk, 0, n)
                            if buffer.Length > limit then tooBig <- true else n <- read ()
                        if tooBig then Error TooLarge else Ok(Encoding.UTF8.GetString(buffer.ToArray()))
            go target 0
        with
        | :? OperationCanceledException -> Error(Failed "the request timed out")
        | ex -> Error(Failed ex.Message)

/// The production Http.
let httpGet: Http =
    getWith (fun request ct -> client.Value.Send(request, HttpCompletionOption.ResponseHeadersRead, ct))

// ---------- REST calls ----------

let private listLimit = 16L * 1024L * 1024L
let private itemsLimit = 64L * 1024L * 1024L
let private pageSize = 100

/// A repository listing longer than this is not scanned.
let maxItems = 100000

let private seg (s: string) = Uri.EscapeDataString s

/// Requests the URL and checks the body against the limit itself as well, whatever the Http function does.
let private get (http: Http) (token: string) (limit: int64) (url: string) : Result<string, HttpError> =
    match http url token limit with
    | Ok body when int64 body.Length > limit -> Error TooLarge
    | r -> r

let private values (body: string) (map: JsonElement -> 'T option) : Result<'T list, HttpError> =
    try
        use doc = JsonDocument.Parse body
        if doc.RootElement.ValueKind <> JsonValueKind.Object then raise (InvalidOperationException())
        match doc.RootElement.TryGetProperty "value" with
        | true, v when v.ValueKind = JsonValueKind.Array ->
            Ok(v.EnumerateArray() |> Seq.filter (fun e -> e.ValueKind = JsonValueKind.Object) |> Seq.choose map |> List.ofSeq)
        | _ -> Error(Failed "unexpected response from the server")
    with
    | :? JsonException -> Error(Failed "unexpected response from the server (not JSON)")
    | :? InvalidOperationException -> Error(Failed "unexpected response from the server")

let private str (name: string) (e: JsonElement) =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
    | _ -> None

let private flag (name: string) (e: JsonElement) =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.True -> true
    | _ -> false

/// Collections and projects come in pages of `$top`; stop at a short page (or after 100 pages).
let private paged http token (urlFor: int -> string) : Result<string list, HttpError> =
    let rec go page (acc: string list) =
        get http token listLimit (urlFor (page * pageSize))
        |> Result.bind (fun body -> values body (str "name"))
        |> Result.bind (fun names ->
            let acc = acc @ names
            if names.Length < pageSize || page >= 99 then Ok(List.distinct acc) else go (page + 1) acc)
    go 0 []

type Repo =
    { Base: Uri
      Collection: string
      Project: string
      Name: string
      Id: string
      DefaultBranch: string option
      IsDisabled: bool }

let private repo (b: Uri) (collection: string) (e: JsonElement) : Repo option =
    match str "name" e, str "id" e with
    | Some name, Some id ->
        let project =
            match e.TryGetProperty "project" with
            | true, p when p.ValueKind = JsonValueKind.Object -> str "name" p
            | _ -> None
        Some
            { Base = b
              Collection = collection
              Project = defaultArg project ""
              Name = name
              Id = id
              DefaultBranch = str "defaultBranch" e |> Option.filter (fun s -> s <> "")
              IsDisabled = flag "isDisabled" e }
    | _ -> None

let private collectionsUrl (b: Uri) skip = $"{b}_apis/projectCollections?api-version=5.0&$top={pageSize}&$skip={skip}"
let private projectsUrl (b: Uri) c skip = $"{b}{seg c}/_apis/projects?api-version=5.0&$top={pageSize}&$skip={skip}"
let private reposUrl (b: Uri) c p = $"{b}{seg c}/{seg p}/_apis/git/repositories?api-version=5.0"
let private repoUrl (b: Uri) c p r = $"{b}{seg c}/{seg p}/_apis/git/repositories/{seg r}?api-version=5.0"

let private branchOf (r: Repo) =
    let b = r.DefaultBranch.Value
    if b.StartsWith("refs/heads/", StringComparison.Ordinal) then b.Substring 11 else b

let private version (r: Repo) =
    $"versionDescriptor.version={seg (branchOf r)}&versionDescriptor.versionType=branch"

let private itemsUrl (r: Repo) =
    $"{r.Base}{seg r.Collection}/{seg r.Project}/_apis/git/repositories/{seg r.Id}/items?recursionLevel=Full&{version r}&api-version=5.0"

let private fileUrl (r: Repo) (path: string) =
    $"{r.Base}{seg r.Collection}/{seg r.Project}/_apis/git/repositories/{seg r.Id}/items?path={seg path}&{version r}&includeContent=true&api-version=5.0"

/// Lower-level listings that fail (one collection or project in a wider scan) are left out with a reason.
type private Enumerated =
    { Repos: Repo list
      Skipped: NotScanned list
      Warnings: string list }

let private topLevelError (t: Target) (what: string) (e: HttpError) =
    let hint =
        match e, t.Level with
        | Status 401, _
        | Status 203, _ -> " Check the token in DEPCHECK_ADO_TOKEN or SYSTEM_ACCESSTOKEN."
        | _, Server -> " Listing collections may need rights the token does not have; pass collection URLs instead."
        | _ -> ""
    $"Could not read {what} {t.Url}: {describe e}.{hint}"

let private enumerate (http: Http) (token: string) (t: Target) : Result<Enumerated, string> =
    let b = t.Base
    let skipped = ResizeArray<NotScanned>()
    let warnings = ResizeArray<string>()
    let failedBelow (label: string) (e: HttpError) =
        warnings.Add $"Could not list the repositories of {label}: {describe e}"
        skipped.Add { Repository = label; Reason = $"failed: {describe e}" }
    let reposOf c p =
        get http token listLimit (reposUrl b c p) |> Result.bind (fun body -> values body (repo b c))
    let projectsOf c = paged http token (projectsUrl b c)
    let inProject c p =
        match reposOf c p with
        | Ok rs -> rs
        | Error e ->
            failedBelow $"{c}/{p}" e
            []
    let inCollection c =
        match projectsOf c with
        | Ok ps -> ps |> List.collect (inProject c)
        | Error e ->
            failedBelow c e
            []
    let found =
        match t.Level with
        | Server ->
            paged http token (collectionsUrl b)
            |> Result.mapError (topLevelError t "the collections of")
            |> Result.map (List.collect inCollection)
        | Collection c ->
            projectsOf c
            |> Result.mapError (topLevelError t "the team projects of")
            |> Result.map (List.collect (inProject c))
        | Project(c, p) -> reposOf c p |> Result.mapError (topLevelError t "the repositories of")
        | Repository(c, p, r) ->
            get http token listLimit (repoUrl b c p r)
            |> Result.bind (fun body ->
                try
                    use doc = JsonDocument.Parse body
                    match (if doc.RootElement.ValueKind = JsonValueKind.Object then repo b c doc.RootElement else None) with
                    | Some x -> Ok [ x ]
                    | None -> Error(Failed "unexpected response from the server")
                with _ ->
                    Error(Failed "unexpected response from the server (not JSON)"))
            |> Result.mapError (topLevelError t "the repository")
    found
    |> Result.map (fun repos ->
        { Repos = repos
          Skipped = List.ofSeq skipped
          Warnings = List.ofSeq warnings })

// ---------- one repository ----------

type private Item = { Path: string; IsFolder: bool }

let private item (e: JsonElement) : Item option =
    str "path" e
    |> Option.map (fun p ->
        { Path = p
          IsFolder = flag "isFolder" e || str "gitObjectType" e = Some "tree" })

/// Marker files of other ecosystems, for the reason given when a repository holds no .NET code.
let private ecosystems =
    [ "Node", [ "package.json" ]
      "Java", [ "pom.xml"; "build.gradle"; "build.gradle.kts" ]
      "Python", [ "pyproject.toml"; "requirements.txt" ]
      "Go", [ "go.mod" ] ]

let private guessEcosystem (files: string list) =
    let names =
        files
        // the same folders as Discovery skips, so node_modules does not make a repository look like Node
        |> List.filter (fun p ->
            let parts = p.Split('/', StringSplitOptions.RemoveEmptyEntries)
            parts |> Array.take (max 0 (parts.Length - 1)) |> Array.forall (Discovery.isSkippedFolder >> not))
        |> List.map (fun p -> p.Substring(p.LastIndexOf('/') + 1).ToLowerInvariant())
        |> Set.ofList
    ecosystems |> List.tryFind (fun (_, markers) -> markers |> List.exists names.Contains) |> Option.map fst

let private noDotnet (files: string list) =
    match guessEcosystem files with
    | Some e -> $"no .NET solution or project (looks like {e})"
    | None -> "no .NET solution or project"

let private fileContent (http: Http) (token: string) (r: Repo) (limit: int64) (path: string) : byte[] =
    // the content comes inside JSON, so allow for escaping; the source checks the decoded size against `limit`
    match get http token (limit * 2L + 65536L) (fileUrl r path) with
    | Error e -> failwith (describe e)
    | Ok body ->
        let content =
            try
                use doc = JsonDocument.Parse body
                if doc.RootElement.ValueKind = JsonValueKind.Object then str "content" doc.RootElement else None
            with :? JsonException ->
                None
        match content with
        | Some c -> Encoding.UTF8.GetBytes c
        | None -> failwith "unexpected response from the server"

type RepoResult =
    { Groups: SolutionInfo list
      NotScanned: NotScanned option
      Warnings: string list }

let private skip label reason =
    { Groups = []; NotScanned = Some { Repository = label; Reason = reason }; Warnings = [] }

/// Paths under the virtual root become `/src/App.sln`; warnings name the repository instead of the virtual root.
let private present (root: string) (label: string) (groups: SolutionInfo list) (warnings: string list) =
    let display (p: string) =
        match Path.GetRelativePath(root, p) with
        | "." -> "/"
        | rel -> "/" + rel.Replace(Path.DirectorySeparatorChar, '/')
    let groups =
        groups
        |> List.map (fun g ->
            { g with
                Path = display g.Path
                Repository = Some label
                Projects = g.Projects |> List.map (fun p -> { p with Path = display p.Path }) })
    // `<root>\src\App.csproj` in a message becomes `<label>:/src/App.csproj`
    let pattern = Text.RegularExpressions.Regex(Text.RegularExpressions.Regex.Escape root + @"([^\s:;,'""]*)", Text.RegularExpressions.RegexOptions.IgnoreCase)
    let warnings =
        warnings
        |> List.map (fun w ->
            pattern.Replace(w, fun m -> label + ":/" + m.Groups[1].Value.TrimStart(Path.DirectorySeparatorChar, '/').Replace(Path.DirectorySeparatorChar, '/')))
    groups, warnings

/// Scans one repository at its default branch. Nothing is restored and no project.assets.json is read.
let private listingGate = new Threading.SemaphoreSlim(1)

/// Adds transitive packages to a group read from a repository: (source, repository root, how to show a path of the
/// repository, group) -> group, warnings.
type Transitive = Source.FileSource -> string -> (string -> string) -> SolutionInfo -> SolutionInfo * string list

/// No transitive packages.
let directOnly: Transitive = fun _ _ _ g -> g, []

let scanRepository (http: Http) (token: string) (transitive: Transitive) (label: string) (r: Repo) : RepoResult =
    if r.IsDisabled then
        skip label "disabled"
    elif r.DefaultBranch.IsNone then
        skip label "empty or no default branch"
    else
        let listing =
            // listings can be tens of MB: hold one in memory at a time
            listingGate.Wait()
            try get http token itemsLimit (itemsUrl r) |> Result.bind (fun body -> values body item)
            finally listingGate.Release() |> ignore
        match listing with
        | Error TooLarge -> skip label "over the file cap (the file listing is too large)"
        | Error e ->
            { skip label $"failed: {describe e}" with Warnings = [ $"Could not list the files of {label}: {describe e}" ] }
        | Ok items when items.Length > maxItems -> skip label $"over the file cap (more than {maxItems} files)"
        | Ok items ->
            let files = items |> List.filter (fun i -> not i.IsFolder) |> List.map (fun i -> i.Path)
            let folders = items |> List.filter (fun i -> i.IsFolder) |> List.map (fun i -> i.Path)
            if files.IsEmpty then
                skip label "empty or no default branch"
            else
                let root = Path.Combine(Path.GetTempPath(), "depcheck-remote", Guid.NewGuid().ToString("N"))
                let source = Source.fromListing root files folders (fileContent http token r)
                match Discovery.discover source root with
                | Error _ -> skip label (noDotnet files)
                | Ok(found, discoveryWarnings) ->
                    let results =
                        match found with
                        | Discovery.Solutions solutions -> solutions |> List.map (Scan.solutionFrom source root false)
                        | Discovery.Projects(projectsRoot, projectFiles) ->
                            [ Ok(Scan.projectsFrom source projectsRoot r.Name false projectFiles) ]
                    let results =
                        results
                        |> List.map (
                            Result.map (fun (g, w) ->
                                let shown (p: string) =
                                    match Path.GetRelativePath(root, p) with
                                    | "." -> label + ":/"
                                    | rel -> label + ":/" + rel.Replace(Path.DirectorySeparatorChar, '/')
                                let g, extra = transitive source root shown g
                                g, w @ extra)
                        )
                    let warnings =
                        discoveryWarnings
                        @ (results |> List.collect (function Ok(_, w) -> w | Error e -> [ e ]))
                    let groups = results |> List.choose (function Ok(g, _) -> Some g | Error _ -> None)
                    let groups, warnings = present root label groups warnings
                    if groups.IsEmpty then
                        // nothing could be read: say so in the list, not only among the warnings
                        let first = warnings |> List.tryHead |> Option.defaultValue "no solution could be read"
                        { Groups = []; NotScanned = Some { Repository = label; Reason = $"failed: {first}" }; Warnings = warnings }
                    else
                        { Groups = groups; NotScanned = None; Warnings = warnings }

type Outcome =
    { Groups: SolutionInfo list
      NotScanned: NotScanned list
      Warnings: string list }

/// Lists every repository the targets name, then scans them four at a time. A target that cannot be listed at all
/// is an error; anything below it that fails is reported and skipped.
let scan (http: Http) (token: string) (transitive: Transitive) (targets: Target list) : Result<Outcome, string> =
    let rec enumerateAll (acc: Enumerated list) (ts: Target list) =
        match ts with
        | [] -> Ok(List.rev acc)
        | t :: rest ->
            match enumerate http token t with
            | Error e -> Error e
            | Ok x -> enumerateAll (x :: acc) rest
    enumerateAll [] targets
    |> Result.map (fun enumerated ->
        let repos =
            enumerated
            |> List.collect (fun x -> x.Repos)
            |> List.distinctBy (fun r -> r.Base.Host.ToLowerInvariant(), r.Base.Port, r.Collection.ToLowerInvariant(), r.Id.ToLowerInvariant())
        let distinct f = repos |> List.map f |> List.distinct |> List.length
        let manyHosts = distinct (fun r -> r.Base.Authority.ToLowerInvariant()) > 1
        let manyCollections = distinct (fun r -> r.Base.Authority.ToLowerInvariant(), r.Collection.ToLowerInvariant()) > 1
        let label (r: Repo) =
            if manyHosts then $"{r.Base.Authority}/{r.Collection}/{r.Project}/{r.Name}"
            elif manyCollections then $"{r.Collection}/{r.Project}/{r.Name}"
            else $"{r.Project}/{r.Name}"
        let results =
            let safely (r: Repo) =
                let l = label r
                try
                    scanRepository http token transitive l r
                with ex ->
                    { skip l $"failed: {ex.Message}" with Warnings = [ $"Could not scan {l}: {ex.Message}" ] }
            Async.Parallel([ for r in repos -> async { return safely r } ], maxDegreeOfParallelism = 4)
            |> Async.RunSynchronously
            |> List.ofArray
        { Groups = results |> List.collect (fun x -> x.Groups)
          NotScanned =
            (enumerated |> List.collect (fun x -> x.Skipped)) @ (results |> List.choose (fun x -> x.NotScanned))
            |> List.sortWith (fun a b -> String.Compare(a.Repository, b.Repository, StringComparison.OrdinalIgnoreCase))
          Warnings = (enumerated |> List.collect (fun x -> x.Warnings)) @ (results |> List.collect (fun x -> x.Warnings)) })
