/// Reads the dependency groups of a package's .nuspec, as served by a NuGet V3 feed.
module Shazmodan.DepCheck.Nuspec

open System
open System.IO
open System.Text
open System.Xml.Linq
open NuGet.Frameworks
open NuGet.Versioning

type Dependency = { Id: string; Range: VersionRange }

type Group =
    { TargetFramework: string option
      Dependencies: Dependency list }

let private named (name: string) (e: XElement) =
    e.Elements() |> Seq.filter (fun c -> String.Equals(c.Name.LocalName, name, StringComparison.Ordinal))

let private attr (name: string) (e: XElement) =
    match e.Attribute(XName.Get name) with
    | null -> None
    | a when String.IsNullOrWhiteSpace a.Value -> None
    | a -> Some(a.Value.Trim())

let private dependencies (e: XElement) =
    named "dependency" e
    |> Seq.choose (fun d ->
        attr "id" d
        |> Option.map (fun id ->
            let range =
                match attr "version" d with
                | None -> VersionRange.All
                | Some v ->
                    match VersionRange.TryParse v with
                    | true, r -> r
                    | _ -> failwithf "dependency %s has an invalid version range '%s'" id v
            { Id = id; Range = range }))
    |> List.ofSeq

/// The size a .nuspec may have.
let maxBytes = 1024 * 1024

/// Parses a .nuspec. A `<dependencies>` element without `<group>` children is one group for every framework.
let parse (xml: string) : Result<Group list, string> =
    try
        if Encoding.UTF8.GetByteCount xml > maxBytes then
            failwith "the .nuspec is larger than 1 MB"
        use stream = new MemoryStream(Encoding.UTF8.GetBytes xml)
        let root = Safe.parseXml stream
        let deps =
            named "metadata" root |> Seq.collect (named "dependencies") |> Seq.tryHead
        match deps with
        | None -> Ok []
        | Some deps ->
            let groups = named "group" deps |> List.ofSeq
            if groups.IsEmpty then
                Ok [ { TargetFramework = None; Dependencies = dependencies deps } ]
            else
                Ok(
                    groups
                    |> List.map (fun g ->
                        { TargetFramework = attr "targetFramework" g
                          Dependencies = dependencies g })
                )
    with ex ->
        Error ex.Message

/// The dependencies of the group NuGet would pick for the project's target framework: the nearest compatible one,
/// else the group without a target framework, else none.
let dependenciesFor (tfm: string) (groups: Group list) : Dependency list =
    let project = NuGetFramework.Parse tfm
    let framed =
        groups
        |> List.choose (fun g -> g.TargetFramework |> Option.map (fun f -> NuGetFramework.Parse f, g))
    let nearest =
        FrameworkReducer().GetNearest(project, framed |> List.map fst)
        |> Option.ofObj
        |> Option.bind (fun f -> framed |> List.tryFind (fun (g, _) -> g.Equals f))
        |> Option.map snd
    match nearest with
    | Some g -> g.Dependencies
    | None ->
        groups
        |> List.tryFind (fun g -> g.TargetFramework.IsNone)
        |> Option.map (fun g -> g.Dependencies)
        |> Option.defaultValue []
