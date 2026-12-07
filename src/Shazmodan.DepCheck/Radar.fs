module Shazmodan.DepCheck.Radar

open System
open System.IO
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions

// ---------- parsing ----------

let private isBreakTag (name: string) = name = "p" || name = "li" || name = "div"

let private tagName (tag: string) =
    tag.TrimStart('/').TrimStart()
    |> Seq.takeWhile Char.IsLetterOrDigit
    |> Seq.toArray
    |> String
    |> fun s -> s.ToLowerInvariant()

/// Radar descriptions are HTML. Reduce them to plain text so output code never has to trust markup.
/// Single linear pass, so hostile input cannot cause super-linear running time.
let stripHtml (html: string) : string =
    let sb = StringBuilder()
    let lastGt = html.LastIndexOf '>'
    let mutable i = 0
    while i < html.Length do
        let c = html[i]
        let startsTag =
            c = '<' && i < lastGt && i + 1 < html.Length
            && (Char.IsLetter html[i + 1] || html[i + 1] = '/' || html[i + 1] = '!')
        if startsTag then
            let close = html.IndexOf('>', i)
            let tag = html.Substring(i + 1, close - i - 1)
            let closing = tag.StartsWith "/"
            let name = tagName tag
            if not closing && (name = "script" || name = "style") then
                let e = html.IndexOf("</" + name, close + 1, StringComparison.OrdinalIgnoreCase)
                if e < 0 then
                    i <- html.Length
                else
                    let c2 = html.IndexOf('>', e)
                    i <- if c2 < 0 then html.Length else c2 + 1
            else
                if (closing && isBreakTag name) || name = "br" then sb.Append '\n' |> ignore
                i <- close + 1
        else
            sb.Append c |> ignore
            i <- i + 1
    WebUtility.HtmlDecode(sb.ToString()).Replace("\r", "").Split('\n')
    |> Array.map (fun line -> String.Join(" ", line.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)))
    |> Array.filter (fun line -> line <> "")
    |> String.concat "\n"

/// Like Safe.clean but keeps line breaks (descriptions are multi-line).
let private cleanText (s: string) =
    String.map (fun c -> if Char.IsControl c && c <> '\n' then '?' else c) s

let parseCsv (text: string) : Result<RadarEntry list, string> =
    match Csv.parse text with
    | [] -> Error "The radar CSV is empty"
    | header :: rows ->
        let index name =
            header |> List.tryFindIndex (fun h -> h.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
        match index "name", index "ring" with
        | Some n, Some r ->
            let get (row: string list) (i: int option) =
                match i with
                | Some i when i < row.Length -> row[i].Trim()
                | _ -> ""
            let q, d, isNew, status = index "quadrant", index "description", index "isNew", index "status"
            rows
            |> List.filter (fun row -> row |> List.exists (fun c -> c.Trim() <> ""))
            |> List.map (fun row ->
                { Name = Safe.clean (get row (Some n))
                  Ring = Safe.clean (get row (Some r))
                  Quadrant = Safe.clean (get row q)
                  IsNew = (get row isNew).Equals("true", StringComparison.OrdinalIgnoreCase)
                  Status = Safe.clean (get row status)
                  Description = cleanText (stripHtml (get row d)) })
            |> List.filter (fun e -> e.Name <> "")
            |> Ok
        | _ -> Error "The radar CSV needs at least the columns 'name' and 'ring'"

/// Map file: { "<radar name>": ["<package id glob>", ...], ... }
let parseMap (json: string) : Result<Map<string, string list>, string> =
    try
        use doc = JsonDocument.Parse json
        if doc.RootElement.ValueKind <> JsonValueKind.Object then
            Error "The radar map must be a JSON object of name -> [globs]"
        else
            doc.RootElement.EnumerateObject()
            |> Seq.map (fun p ->
                if p.Value.ValueKind <> JsonValueKind.Array then
                    failwithf "'%s' must map to an array of globs" p.Name
                p.Name,
                p.Value.EnumerateArray()
                |> Seq.map (fun g ->
                    if g.ValueKind <> JsonValueKind.String then
                        failwithf "'%s' may only contain string globs" p.Name
                    g.GetString())
                |> List.ofSeq)
            |> Map.ofSeq
            |> Ok
    with ex ->
        Error $"Could not read the radar map: {ex.Message}"

// ---------- matching ----------

let private norm (s: string) = Regex.Replace(s, @"\s+", "").ToLowerInvariant()

let private literalLength (glob: string) = glob |> Seq.filter (fun c -> c <> '*' && c <> '?') |> Seq.length

/// Explicit map globs win (the most specific matching glob decides; map keys are case-insensitive).
/// Otherwise an entry matches when the package id equals its name or starts with `name.`; the longest name wins.
let matchPackage (entries: RadarEntry list) (map: Map<string, string list>) (packageId: string) : RadarEntry option =
    let globsFor (e: RadarEntry) =
        map
        |> Seq.filter (fun kv -> kv.Key.Equals(e.Name, StringComparison.OrdinalIgnoreCase))
        |> Seq.collect (fun kv -> kv.Value)
    let explicit =
        entries
        |> List.choose (fun e ->
            let hits = globsFor e |> Seq.filter (fun g -> Glob.isMatch g packageId) |> List.ofSeq
            if hits.IsEmpty then None else Some(e, hits |> List.map literalLength |> List.max))
    match explicit with
    | [] ->
        entries
        |> List.filter (fun e ->
            packageId.Equals(e.Name, StringComparison.OrdinalIgnoreCase)
            || packageId.StartsWith(e.Name + ".", StringComparison.OrdinalIgnoreCase))
        |> List.sortByDescending (fun e -> e.Name.Length)
        |> List.tryHead
    | hits -> hits |> List.sortByDescending snd |> List.head |> fst |> Some

let matchFramework (entries: RadarEntry list) (moniker: string) : RadarEntry option =
    let name = norm (TargetFrameworks.displayName moniker)
    entries |> List.tryFind (fun e -> norm e.Name = name)

// ---------- loading ----------

let toExportUrl (input: string) : Result<string, string> =
    match Uri.TryCreate(input, UriKind.Absolute) with
    | true, u when u.Scheme = "https" && u.Host = "docs.google.com" ->
        let m = Regex.Match(u.AbsolutePath, @"^/spreadsheets/d/([A-Za-z0-9_-]+)")
        if not m.Success then
            Error "Not a Google Sheets URL"
        else
            let gid =
                let g = Regex.Match(u.Query + u.Fragment, @"gid=(\d+)")
                if g.Success then g.Groups[1].Value else "0"
            Ok $"https://docs.google.com/spreadsheets/d/{m.Groups[1].Value}/export?format=csv&gid={gid}"
    | _ -> Error "Only https://docs.google.com/spreadsheets/... URLs are accepted as a radar source"

let private maxBytes = 5 * 1024 * 1024

/// docs.google.com, or the per-document download hosts Google Sheets redirects its CSV export to.
let isAllowedHost (u: Uri) : bool =
    u.Scheme = "https"
    && (u.Host = "docs.google.com"
        || Regex.IsMatch(u.Host, @"^doc-[a-z0-9-]+-sheets\.googleusercontent\.com$"))

let private client =
    lazy
        (new HttpClient(
            new SocketsHttpHandler(AllowAutoRedirect = false),
            Timeout = TimeSpan.FromSeconds 30.0
        ))

/// Fetches text over https. Redirects are followed manually and only to Google Sheets hosts; the body is capped at 5 MB.
let httpFetch (url: string) : Result<string, string> =
    try
        let rec go (u: Uri) hops =
            if hops > 5 then
                Error "Too many redirects"
            elif not (isAllowedHost u) then
                Error $"Refusing to fetch from {u.Host}"
            else
                use resp = client.Value.GetAsync(u, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult()
                let code = int resp.StatusCode
                if code >= 300 && code < 400 && not (isNull resp.Headers.Location) then
                    let next = if resp.Headers.Location.IsAbsoluteUri then resp.Headers.Location else Uri(u, resp.Headers.Location)
                    go next (hops + 1)
                elif not resp.IsSuccessStatusCode then
                    Error $"HTTP {code} fetching the radar"
                else
                    use s = resp.Content.ReadAsStream()
                    let buffer = new MemoryStream()
                    let chunk = Array.zeroCreate<byte> 8192
                    let mutable n = s.Read(chunk, 0, chunk.Length)
                    let mutable tooBig = false
                    while n > 0 && not tooBig do
                        buffer.Write(chunk, 0, n)
                        if buffer.Length > int64 maxBytes then tooBig <- true
                        else n <- s.Read(chunk, 0, chunk.Length)
                    if tooBig then Error "Radar response is larger than 5 MB" else Ok(Encoding.UTF8.GetString(buffer.ToArray()))
        go (Uri url) 0
    with ex ->
        Error $"Could not fetch the radar: {ex.Message}"

let private cacheFile (cacheDir: string) (url: string) =
    let hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes url)).ToLowerInvariant()
    Path.Combine(cacheDir, $"radar-{hash}.csv")

let private readCapped (path: string) =
    try
        Ok(Safe.readText (int64 maxBytes) path)
    with ex ->
        Error $"Could not read {path}: {ex.Message}"

/// Loads the radar from a local CSV path or a Google Sheets URL (fetched, then cached; the cache is used if the fetch fails).
let load
    (fetch: string -> Result<string, string>)
    (cacheDir: string)
    (source: string)
    : Result<RadarEntry list * string list, string> =
    if source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
       || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) then
        toExportUrl source
        |> Result.bind (fun url ->
            let cache = cacheFile cacheDir url
            match fetch url |> Result.bind (fun text -> parseCsv text |> Result.map (fun e -> text, e)) with
            | Ok(text, entries) ->
                (try
                    Directory.CreateDirectory cacheDir |> ignore
                    File.WriteAllText(cache, text)
                 with _ -> ())
                Ok(entries, [])
            | Error e when File.Exists cache ->
                readCapped cache
                |> Result.bind parseCsv
                |> Result.map (fun entries -> entries, [ $"{e}; using the cached radar" ])
            | Error e -> Error e)
    elif File.Exists source then
        readCapped source |> Result.bind parseCsv |> Result.map (fun e -> e, [])
    else
        Error $"Radar file not found: {source}"
