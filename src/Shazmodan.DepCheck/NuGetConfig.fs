/// Reads the package sources and package source mapping a scanned repository's nuget.config files set up, the way
/// restore merges them: outermost file first, nearer files adding to, removing from or clearing what came before.
/// Only files from the project's folder up to the scan root are read; the machine-wide NuGet.Config is not, so the
/// list starts with nuget.org as its default would. Credentials and API keys in the files are never read.
module Shazmodan.DepCheck.NuGetConfig

open System
open System.Collections.Generic
open System.IO
open System.Xml.Linq
open Shazmodan.DepCheck.Source

type Feed =
    { Name: string
      Url: string
      /// The nuget.config files that set this feed (none for the nuget.org default).
      NamedIn: string list }

type Settings =
    { Feeds: Feed list
      HasMapping: bool
      /// Feed name -> package id patterns (`Contoso.*`, an exact id, or `*`).
      Mapping: (string * string list) list }

let private ci = StringComparer.OrdinalIgnoreCase

let private named (name: string) (e: XElement) =
    e.Elements() |> Seq.filter (fun c -> String.Equals(c.Name.LocalName, name, StringComparison.Ordinal))

let private attr (name: string) (e: XElement) =
    match e.Attribute(XName.Get name) with
    | null -> None
    | a when String.IsNullOrWhiteSpace a.Value -> None
    | a -> Some(a.Value.Trim())

/// The nuget.config files that apply to a project, outermost first, never above the scan root.
let private configFiles (source: FileSource) (scanRoot: string) (projectDir: string) =
    let root = Path.GetFullPath scanRoot
    let rec up (dir: string) (acc: string list) =
        let here =
            if source.DirectoryExists dir then
                source.FilesIn dir
                |> List.filter (fun f -> String.Equals(Path.GetFileName f, "nuget.config", StringComparison.OrdinalIgnoreCase))
                |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
                |> List.truncate 1
            else
                []
        let acc = here @ acc
        match Path.GetDirectoryName(Path.TrimEndingDirectorySeparator dir) with
        | null -> acc
        | parent when Safe.isUnder root parent -> up parent acc
        | _ -> acc
    let start = Path.GetFullPath projectDir
    if Safe.isUnder root start then up start [] else []

let read (source: FileSource) (scanRoot: string) (projectDir: string) : Settings * string list =
    let warnings = ResizeArray<string>()
    let feeds = ResizeArray<Feed>([ { Name = "nuget.org"; Url = FeedTrust.nugetOrg; NamedIn = [] } ])
    let disabled = HashSet<string>(ci)
    let mapping = ResizeArray<string * string list>()
    let indexOf (items: ResizeArray<'a>) (key: 'a -> string) (name: string) =
        items.FindIndex(fun x -> String.Equals(key x, name, StringComparison.OrdinalIgnoreCase))
    for file in configFiles source scanRoot projectDir do
        match (try Ok(loadXml source file) with ex -> Error ex.Message) with
        | Error e -> warnings.Add $"Could not read {file}: {e}"
        | Ok config ->
            for sources in named "packageSources" config do
                for e in sources.Elements() do
                    match e.Name.LocalName, attr "key" e with
                    | "clear", _ -> feeds.Clear()
                    | "add", Some key ->
                        match attr "value" e with
                        | Some url ->
                            let feed = { Name = key; Url = url; NamedIn = [ file ] }
                            match indexOf feeds (fun f -> f.Name) key with
                            | -1 -> feeds.Add feed
                            | i -> feeds[i] <- feed
                        | None -> ()
                    | "remove", Some key ->
                        match indexOf feeds (fun f -> f.Name) key with
                        | -1 -> ()
                        | i -> feeds.RemoveAt i
                    | _ -> ()
            for d in named "disabledPackageSources" config do
                for e in d.Elements() do
                    match e.Name.LocalName, attr "key" e, attr "value" e with
                    | "clear", _, _ -> disabled.Clear()
                    | "add", Some key, Some v when String.Equals(v, "true", StringComparison.OrdinalIgnoreCase) ->
                        disabled.Add key |> ignore
                    | "add", Some key, _ -> disabled.Remove key |> ignore
                    | _ -> ()
            for m in named "packageSourceMapping" config do
                for e in m.Elements() do
                    match e.Name.LocalName, attr "key" e with
                    | "clear", _ -> mapping.Clear()
                    | "packageSource", Some key ->
                        let patterns = named "package" e |> Seq.choose (attr "pattern") |> List.ofSeq
                        match indexOf mapping fst key with
                        | -1 -> mapping.Add((key, patterns))
                        | i -> mapping[i] <- (key, patterns)
                    | _ -> ()
    { Feeds = feeds |> Seq.filter (fun f -> not (disabled.Contains f.Name)) |> List.ofSeq
      HasMapping = mapping.Count > 0
      Mapping = List.ofSeq mapping },
    List.ofSeq warnings

/// How specific a pattern is for an id: an exact id beats any prefix, a longer prefix beats a shorter one.
let private score (pattern: string) (id: string) =
    if pattern.EndsWith('*') then
        let prefix = pattern.TrimEnd '*'
        if id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) then Some prefix.Length else None
    elif String.Equals(pattern, id, StringComparison.OrdinalIgnoreCase) then
        Some Int32.MaxValue
    else
        None

/// True when some packageSourceMapping pattern matches the id (whether or not the feed it names exists).
let isMapped (settings: Settings) (packageId: string) : bool =
    settings.Mapping |> List.exists (fun (_, patterns) -> patterns |> List.exists (fun p -> (score p packageId).IsSome))

/// The names of the feeds a package may come from, in feed order. Without a mapping that is every feed; with one,
/// the feeds whose most specific matching pattern is the best, and none when no pattern matches.
let feedsFor (settings: Settings) (packageId: string) : string list =
    let names = settings.Feeds |> List.map (fun f -> f.Name)
    if not settings.HasMapping then
        names
    else
        let scored =
            settings.Mapping
            |> List.choose (fun (key, patterns) ->
                patterns |> List.choose (fun p -> score p packageId) |> List.sortDescending |> List.tryHead |> Option.map (fun s -> key, s))
        match scored with
        | [] -> []
        | _ ->
            let best = scored |> List.map snd |> List.max
            let winners = HashSet<string>(scored |> List.filter (fun (_, s) -> s = best) |> List.map fst, ci)
            names |> List.filter winners.Contains
