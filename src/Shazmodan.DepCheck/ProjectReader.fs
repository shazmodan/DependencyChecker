module Shazmodan.DepCheck.ProjectReader

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Xml.Linq
open Shazmodan.DepCheck.Source

let private local (name: string) (e: XElement) = e.Name.LocalName = name

let private attr (name: string) (e: XElement) =
    match e.Attribute(XName.Get name) with
    | null -> None
    | a -> Some a.Value

/// Value from an attribute or a same-named child element.
let private attrOrChild (name: string) (e: XElement) =
    match attr name e with
    | Some v -> Some v
    | None ->
        e.Elements()
        |> Seq.tryFind (local name)
        |> Option.map (fun c -> c.Value.Trim())

/// MSBuild uses the nearest file of this name, walking up from the folder.
let private nearest (source: FileSource) (fileName: string) (startDir: string) =
    let rec go (dir: DirectoryInfo) =
        if isNull dir then
            None
        else
            let candidate = Path.Combine(dir.FullName, fileName)
            if source.FileExists candidate then Some candidate else go dir.Parent
    go (DirectoryInfo startDir)

/// Directory.Build.props files that apply to a folder, outermost first. A file that imports its parent
/// through GetPathOfFileAbove pulls the next one up in.
let private buildPropsChain (source: FileSource) (dir: string) : XElement list =
    let importsParent (root: XElement) =
        root.Descendants()
        |> Seq.exists (fun e ->
            local "Import" e
            && (attr "Project" e
                |> Option.exists (fun p ->
                    p.Contains("GetPathOfFileAbove", StringComparison.OrdinalIgnoreCase)
                    && p.Contains("Directory.Build.props", StringComparison.OrdinalIgnoreCase))))
    let rec go (startDir: string) (depth: int) (acc: XElement list) =
        match (if depth > 10 then None else nearest source "Directory.Build.props" startDir) with
        | None -> acc
        | Some file ->
            let root = loadXml source file
            let parent = Path.GetDirectoryName(Path.GetDirectoryName file)
            if importsParent root && not (isNull parent) then
                go parent (depth + 1) (root :: acc)
            else
                root :: acc
    go dir 0 []

let private properties (roots: XElement list) =
    let d = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    for root in roots do
        for pg in root.Elements() |> Seq.filter (local "PropertyGroup") do
            for p in pg.Elements() do
                d[p.Name.LocalName] <- p.Value.Trim()
    d

let private maxExpanded = 8192

/// One round of $(Name) substitution. None when the result would exceed the cap (self-referential bombs).
let private expandOnce (props: Dictionary<string, string>) (v: string) : string option =
    let sb = StringBuilder()
    let mutable i = 0
    let mutable fits = true
    while fits && i < v.Length do
        if v[i] = '$' && i + 1 < v.Length && v[i + 1] = '(' then
            let close = v.IndexOf(')', i + 2)
            if close < 0 then
                sb.Append(v, i, v.Length - i) |> ignore
                i <- v.Length
            else
                let name = v.Substring(i + 2, close - i - 2)
                match props.TryGetValue name with
                | true, x -> sb.Append x |> ignore
                | _ -> sb.Append(v, i, close - i + 1) |> ignore
                i <- close + 1
        else
            sb.Append v[i] |> ignore
            i <- i + 1
        if sb.Length > maxExpanded then fits <- false
    if fits then Some(sb.ToString()) else None

/// Resolves simple $(Property) references. Anything that cannot be resolved within the size cap stays as written.
let private resolve (props: Dictionary<string, string>) (value: string) =
    let mutable v = value
    let mutable round = 0
    let mutable stop = false
    while not stop && round < 5 do
        match expandOnce props v with
        | Some next when next <> v ->
            v <- next
            round <- round + 1
        | Some _ -> stop <- true
        | None ->
            v <- value
            stop <- true
    v

let private items (name: string) (roots: XElement list) =
    roots
    |> List.collect (fun r ->
        r.Elements()
        |> Seq.filter (local "ItemGroup")
        |> Seq.collect (fun g -> g.Elements() |> Seq.filter (local name))
        |> List.ofSeq)

let private splitFrameworks (s: string) =
    s.Split([| ';' |], StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
    |> List.ofArray

let private packagesConfig (source: FileSource) (projectDir: string) =
    let p = Path.Combine(projectDir, "packages.config")
    if source.FileExists p then
        (loadXml source p).Elements()
        |> Seq.filter (local "package")
        |> Seq.choose (fun e ->
            attr "id" e
            |> Option.map (fun id ->
                { Id = id
                  Version = defaultArg (attr "version" e) ""
                  Kind = Direct }))
        |> List.ofSeq
    else
        []

let readFrom (source: FileSource) (projectPath: string) : Result<ProjectInfo, string> =
    try
        if not (source.FileExists projectPath) then
            Error $"Project file not found: {projectPath}"
        else
            let full = Path.GetFullPath projectPath
            let dir = Path.GetDirectoryName full
            let project = loadXml source full
            let buildProps = buildPropsChain source dir
            let packageProps = nearest source "Directory.Packages.props" dir |> Option.map (loadXml source)
            let roots = buildProps @ [ project ]
            let props = properties [ yield! Option.toList packageProps; yield! roots ]
            let warnings = ResizeArray<string>()

            let central = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            for pv in items "PackageVersion" (Option.toList packageProps) do
                match attr "Include" pv, attrOrChild "Version" pv with
                | Some id, Some v -> central[id] <- resolve props v
                | _ -> ()

            let fromReferences =
                items "PackageReference" roots
                |> List.choose (fun e ->
                    attr "Include" e
                    |> Option.map (fun id ->
                        let version =
                            match attrOrChild "VersionOverride" e, attrOrChild "Version" e with
                            | Some v, _ -> resolve props v
                            | None, Some v -> resolve props v
                            | None, None ->
                                match central.TryGetValue id with
                                | true, v -> v
                                | _ -> ""
                        { Id = id; Version = version; Kind = Direct }))

            let isPrivate (e: XElement) =
                match attrOrChild "PrivateAssets" e with
                | Some v ->
                    (resolve props v).Split(';', StringSplitOptions.TrimEntries)
                    |> Array.exists (fun a -> String.Equals(a, "all", StringComparison.OrdinalIgnoreCase))
                | None -> false

            let privatePackages =
                items "PackageReference" roots
                |> List.filter isPrivate
                |> List.choose (attr "Include")
                |> List.map (fun id -> id.ToLowerInvariant())
                |> Set.ofList

            let projectReferences =
                items "ProjectReference" roots
                |> List.choose (fun e ->
                    attr "Include" e
                    |> Option.map (fun inc ->
                        { Include = (resolve props inc).Trim().Replace('\\', Path.DirectorySeparatorChar)
                          PrivateAssets = isPrivate e }))
                |> List.distinct

            // The same package may be referenced with different versions (for example per target framework).
            let packages =
                (fromReferences @ packagesConfig source dir)
                |> List.distinctBy (fun p -> p.Id.ToLowerInvariant(), p.Version)

            let tfms =
                let get n = match props.TryGetValue n with | true, v when v <> "" -> Some v | _ -> None
                let raw =
                    match get "TargetFrameworks", get "TargetFramework", get "TargetFrameworkVersion" with
                    | Some v, _, _
                    | None, Some v, _ -> splitFrameworks (resolve props v)
                    | None, None, Some v -> [ TargetFrameworks.fromLegacyVersion (resolve props v) ]
                    | _ -> []
                let unresolved, known = raw |> List.partition (fun t -> t.Contains "$(")
                for u in unresolved do
                    warnings.Add $"Could not resolve target framework '{u}' in {full}"
                if raw.IsEmpty then warnings.Add $"No target framework found in {full}"
                known

            let pinning =
                [ "ManagePackageVersionsCentrally"; "CentralPackageTransitivePinningEnabled" ]
                |> List.forall (fun n ->
                    match props.TryGetValue n with
                    | true, v -> String.Equals((resolve props v).Trim(), "true", StringComparison.OrdinalIgnoreCase)
                    | _ -> false)

            Ok
                { Path = full
                  TargetFrameworks = tfms
                  Packages = packages
                  ProjectReferences = projectReferences
                  PrivatePackages = privatePackages
                  Warnings = List.ofSeq warnings
                  CentralPins = if pinning then central |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq else Map.empty
                  TransitiveFrom = None }
    with ex ->
        Error $"Could not read {projectPath}: {ex.Message}"


let read (projectPath: string) : Result<ProjectInfo, string> = readFrom disk projectPath
