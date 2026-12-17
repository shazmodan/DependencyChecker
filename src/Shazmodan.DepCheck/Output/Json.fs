module Shazmodan.DepCheck.Output.Json

open System.Text.Json
open System.Text.Json.Nodes
open Shazmodan.DepCheck
open Shazmodan.DepCheck.Report

let private ring (e: RadarEntry option) = e |> Option.map (fun x -> x.Ring) |> Option.toObj
let private quadrant (e: RadarEntry option) = e |> Option.map (fun x -> x.Quadrant) |> Option.toObj
let private status (e: RadarEntry option) = e |> Option.map (fun x -> x.Status) |> Option.toObj
let private isNew (e: RadarEntry option) = e |> Option.exists (fun x -> x.IsNew)

let private advisories (xs: Vulnerabilities.Advisory list) =
    xs
    |> List.map (fun a ->
        {| version = a.Version
           severity = Vulnerabilities.severityName a.Severity
           url = (if a.Url = "" then null else a.Url) |})
    |> Array.ofList

let private options =
    JsonSerializerOptions(WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

let private summary (s: Summary) =
    {| name = s.Name
       ring = ring s.Entry
       quadrant = quadrant s.Entry
       isNew = isNew s.Entry
       status = status s.Entry
       versionMismatch = s.VersionMismatch
       solutions = s.Solutions |> Array.ofList
       versions = s.Versions |> List.map (fun (v, sols) -> {| version = v; solutions = Array.ofList sols |}) |> Array.ofList
       vulnerabilities = advisories s.Advisories |}

let render (r: Report) : string =
    let doc =
        {| solutions =
            r.Solutions
            |> List.map (fun s ->
                {| name = s.Name
                   path = s.Path
                   kind = (match s.Kind with Solution -> "solution" | Projects -> "projects")
                   transitiveFromFeeds = s.UsedFeeds
                   targetFrameworks =
                    s.Frameworks
                    |> List.map (fun f ->
                        {| moniker = f.Moniker
                           name = f.Display
                           ring = ring f.Entry
                           quadrant = quadrant f.Entry
                           isNew = isNew f.Entry
                           status = status f.Entry
                           projects = Array.ofList f.Projects |})
                    |> Array.ofList
                   packages =
                    s.Packages
                    |> List.map (fun p ->
                        {| id = p.Id
                           versions = Array.ofList p.Versions
                           ring = ring p.Entry
                           quadrant = quadrant p.Entry
                           isNew = isNew p.Entry
                           status = status p.Entry
                           kind = (if p.IsTransitive then "transitive" else "direct")
                           via = Array.ofList p.Via
                           resolvedFrom =
                            (match p.ResolvedFrom with
                             | Some FromFeeds -> "feeds"
                             | Some FromAssets -> "assets"
                             | None -> null)
                           projects = Array.ofList p.Projects
                           vulnerabilities = advisories p.Advisories |})
                    |> Array.ofList |}
                // `repository` only for groups read from Azure DevOps
                |> fun x ->
                    let node = JsonSerializer.SerializeToNode(x, options).AsObject()
                    s.Repository |> Option.iter (fun repo -> node["repository"] <- JsonValue.Create repo)
                    node)
            |> Array.ofList
           packages = r.Packages |> List.map summary |> Array.ofList
           frameworks = r.Frameworks |> List.map summary |> Array.ofList
           flagged = r.Flagged
           failRings = Array.ofList r.FailRings
           vulnerable = Option.toNullable r.Vulnerable
           warnings = Array.ofList r.Warnings
           notScanned = r.NotScanned |> List.map (fun n -> {| repository = n.Repository; reason = n.Reason |}) |> Array.ofList
           untrustedFeeds =
            r.UntrustedFeeds
            |> List.map (fun f ->
                {| url = f.Url
                   namedIn = Array.ofList f.NamedIn
                   unresolved = Array.ofList f.Unresolved
                   trustable = f.Reason.IsNone
                   reason = Option.toObj f.Reason
                   howToTrust = Option.toObj f.HowToTrust |})
            |> Array.ofList |}
    JsonSerializer.Serialize(doc, options)
