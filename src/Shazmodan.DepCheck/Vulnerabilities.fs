/// Known package vulnerabilities, from a NuGet feed's VulnerabilityInfo resource (what `dotnet list package
/// --vulnerable` reads). The data is untrusted: bad entries are skipped, and only https advisory URLs are kept.
module Shazmodan.DepCheck.Vulnerabilities

open System
open System.Collections.Generic
open System.Text.Json
open System.Text.RegularExpressions
open NuGet.Versioning

/// Ordered from least to most severe.
type Severity =
    | Low
    | Moderate
    | High
    | Critical

/// A known vulnerability of one version of a package.
type Advisory =
    { Version: string
      Severity: Severity
      /// The advisory page: an absolute https URL, or "" when the feed gave none that is safe to link to.
      Url: string }

type private Entry =
    { Range: VersionRange
      Severity: Severity
      Url: string }

type Db =
    private
        { /// Lower-cased package id -> its entries, without duplicates.
          Entries: Map<string, Entry list>
          /// Entries that could not be read (bad id, severity or range).
          Skipped: int }

let empty = { Entries = Map.empty; Skipped = 0 }

/// How many entries of the data could not be read and were left out.
let skipped (db: Db) = db.Skipped

/// Appends the entries of `extra` not already in `known`, in linear time.
let private appendNew (known: Entry list) (extra: Entry seq) =
    let seen = HashSet<Entry>(known, HashIdentity.Structural)
    known @ (extra |> Seq.filter seen.Add |> List.ofSeq)

let severityName (s: Severity) =
    match s with
    | Low -> "Low"
    | Moderate -> "Moderate"
    | High -> "High"
    | Critical -> "Critical"

let parseSeverity (s: string) : Severity option =
    [ Low; Moderate; High; Critical ]
    |> List.tryFind (fun x -> String.Equals(severityName x, s, StringComparison.OrdinalIgnoreCase))

/// NuGet's package id rule.
let private validId = Regex(@"^\w+([_.-]\w+)*$", RegexOptions.CultureInvariant)

let private httpsUrl (s: string) =
    match Uri.TryCreate(s, UriKind.Absolute) with
    | true, u when u.Scheme = Uri.UriSchemeHttps && u.UserInfo = "" -> u.AbsoluteUri
    | _ -> ""

let private str (e: JsonElement) (name: string) =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
    | _ -> None

let private entry (e: JsonElement) : Entry option =
    if e.ValueKind <> JsonValueKind.Object then
        None
    else
        let severity =
            match e.TryGetProperty "severity" with
            | true, v when v.ValueKind = JsonValueKind.Number ->
                match v.TryGetInt32() with
                | true, 0 -> Some Low
                | true, 1 -> Some Moderate
                | true, 2 -> Some High
                | true, 3 -> Some Critical
                | _ -> None
            | _ -> None
        let range =
            str e "versions"
            |> Option.bind (fun r ->
                let mutable parsed: VersionRange = null
                if VersionRange.TryParse(r, &parsed) then Some parsed else None)
        match severity, range with
        | Some s, Some r ->
            Some
                { Range = r
                  Severity = s
                  Url = str e "url" |> Option.map httpsUrl |> Option.defaultValue "" }
        | _ -> None

/// One vulnerability page: `{ "<package id>": [ { "url", "severity" (0-3), "versions" (a range) } ] }`.
let parsePage (body: string) : Result<Db, string> =
    try
        use doc = JsonDocument.Parse body
        if doc.RootElement.ValueKind <> JsonValueKind.Object then
            Error "a vulnerability page must be a JSON object"
        else
            let byId = Dictionary<string, ResizeArray<Entry>>(StringComparer.Ordinal)
            let mutable skipped = 0
            for p in doc.RootElement.EnumerateObject() do
                let items = if p.Value.ValueKind = JsonValueKind.Array then List.ofSeq (p.Value.EnumerateArray()) else []
                if p.Name.Length <= 100 && validId.IsMatch p.Name then
                    let id = p.Name.ToLowerInvariant()
                    let list =
                        match byId.TryGetValue id with
                        | true, l -> l
                        | _ ->
                            let l = ResizeArray()
                            byId[id] <- l
                            l
                    for item in items do
                        match entry item with
                        | Some e -> list.Add e
                        | None -> skipped <- skipped + 1
                else
                    skipped <- skipped + items.Length
            Ok
                { Entries =
                    byId
                    |> Seq.filter (fun kv -> kv.Value.Count > 0)
                    |> Seq.map (fun kv -> kv.Key, appendNew [] kv.Value)
                    |> Map.ofSeq
                  Skipped = skipped }
    with ex ->
        Error ex.Message

/// The page URLs of a vulnerability index: `[ { "@name", "@id", "@updated" } ]`.
let parseIndex (body: string) : Result<string list, string> =
    try
        use doc = JsonDocument.Parse body
        if doc.RootElement.ValueKind <> JsonValueKind.Array then
            Error "a vulnerability index must be a JSON array"
        else
            doc.RootElement.EnumerateArray()
            |> Seq.choose (fun e -> if e.ValueKind = JsonValueKind.Object then str e "@id" else None)
            |> List.ofSeq
            |> Ok
    with ex ->
        Error ex.Message

let merge (a: Db) (b: Db) : Db =
    { Entries =
        b.Entries
        |> Map.fold (fun (m: Map<string, Entry list>) id es -> m |> Map.add id (appendNew (Map.tryFind id m |> Option.defaultValue []) es)) a.Entries
      Skipped = a.Skipped + b.Skipped }

/// The advisories for one version of a package, most severe first. A version that is not a plain version (a range,
/// a floating version) matches nothing.
let find (db: Db) (id: string) (version: string) : Advisory list =
    let mutable parsed: NuGetVersion = null
    match Map.tryFind (id.ToLowerInvariant()) db.Entries with
    | Some es when NuGetVersion.TryParse(version, &parsed) ->
        let v = parsed
        es
        |> List.filter (fun e -> e.Range.Satisfies v)
        |> List.map (fun e -> { Version = version; Severity = e.Severity; Url = e.Url })
        |> List.distinct
        |> List.sortWith (fun a b ->
            match compare b.Severity a.Severity with
            | 0 -> String.CompareOrdinal(a.Url, b.Url)
            | c -> c)
    | _ -> []

/// The package has advisories, but this version is not a plain version (a range, a floating version) and so could
/// not be checked against them.
let uncheckable (db: Db) (id: string) (version: string) : bool =
    let mutable parsed: NuGetVersion = null
    db.Entries.ContainsKey(id.ToLowerInvariant()) && not (NuGetVersion.TryParse(version, &parsed))
