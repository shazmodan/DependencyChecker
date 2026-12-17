module Shazmodan.DepCheck.Output.Terminal

open System
open System.Text
open Shazmodan.DepCheck
open Shazmodan.DepCheck.Report

let private esc = string (char 27)
let private c = Safe.clean

let private paint (color: bool) (code: string) (text: string) =
    if color then $"{esc}[{code}m{text}{esc}[0m" else text

let private ringText (r: Report) (color: bool) (e: RadarEntry option) =
    match e with
    | None -> "-"
    | Some x when isFlagged r (Some x) -> paint color "31;1" (c x.Ring)
    | Some e -> c e.Ring

let private severityText (color: bool) (severity: Vulnerabilities.Severity) =
    let code =
        match severity with
        | Vulnerabilities.Critical
        | Vulnerabilities.High -> "31;1"
        | Vulnerabilities.Moderate
        | Vulnerabilities.Low -> "33"
    paint color code (Vulnerabilities.severityName severity)

let private advisoriesText (color: bool) (advisories: Vulnerabilities.Advisory list) =
    match advisories |> List.map (fun a -> a.Severity) |> List.distinct with
    | [] -> "-"
    | severities -> String.Join(", ", severities |> List.map (severityText color))

let private visibleLength (s: string) =
    System.Text.RegularExpressions.Regex.Replace(s, "\u001b\\[[0-9;]*m", "").Length

let private pad (width: int) (s: string) = s + String(' ', max 0 (width - visibleLength s))

let private table (rows: string list list) =
    let widths =
        [ 0 .. (rows |> List.map List.length |> List.max) - 1 ]
        |> List.map (fun i -> rows |> List.map (fun r -> if i < r.Length then visibleLength r[i] else 0) |> List.max)
    rows
    |> List.map (fun r ->
        r |> List.mapi (fun i c -> if i = r.Length - 1 then c else pad widths[i] c) |> String.concat "  ")

let render (color: bool) (r: Report) : string =
    let sb = StringBuilder()
    for s in r.Solutions do
        let repository = s.Repository |> Option.map (fun x -> paint color "36" $"  [{c x}]") |> Option.defaultValue ""
        sb.AppendLine(paint color "1" (c s.Name) + repository + paint color "2" $"  ({c s.Path})") |> ignore
        let fw =
            s.Frameworks
            |> List.map (fun f ->
                match f.Entry with
                | Some _ -> $"{c f.Moniker} [{c f.Display}: {ringText r color f.Entry}]"
                | None -> c f.Moniker)
        sb.AppendLine("  Target frameworks: " + (if fw.IsEmpty then "-" else String.Join(", ", fw))) |> ignore
        if s.Packages.IsEmpty then
            sb.AppendLine "  (no packages)" |> ignore
        else
            let checkedVulnerabilities = r.Vulnerable.IsSome
            let rows =
                [ yield
                      [ "Package"; "Version"; "Ring"
                        if checkedVulnerabilities then "Vulnerabilities"
                        "" ]
                  for p in s.Packages ->
                      [ c p.Id
                        c (String.Join(", ", p.Versions))
                        ringText r color p.Entry
                        if checkedVulnerabilities then advisoriesText color p.Advisories
                        (if p.IsTransitive then "via " + c (String.Join(", ", p.Via)) else "") ] ]
            for line in table rows do
                sb.AppendLine("  " + line.TrimEnd()) |> ignore
        if s.UsedFeeds then
            sb.AppendLine("  " + paint color "2" ("Note: " + feedsNote)) |> ignore
        sb.AppendLine() |> ignore
    let rings = c (String.Join(", ", r.FailRings))
    let vulnerable = r.Vulnerable |> Option.map (fun n -> $", {n} vulnerable") |> Option.defaultValue ""
    sb.AppendLine($"{r.Solutions.Length} solutions, {r.Packages.Length} packages, {r.Flagged} flagged ({rings}){vulnerable}") |> ignore
    let advisories = r.Packages |> List.collect (fun p -> p.Advisories |> List.map (fun a -> p.Name, a))
    if not advisories.IsEmpty then
        sb.AppendLine() |> ignore
        sb.AppendLine(paint color "31;1" "Vulnerable packages") |> ignore
        let rows =
            advisories
            |> List.map (fun (name, a) -> [ c name; c a.Version; severityText color a.Severity; (if a.Url = "" then "-" else c a.Url) ])
        for line in table rows do
            sb.AppendLine("  " + line.TrimEnd()) |> ignore
    if not r.NotScanned.IsEmpty then
        sb.AppendLine($"{r.NotScanned.Length} repositories not scanned:") |> ignore
        for n in r.NotScanned do
            sb.AppendLine($"  {c n.Repository}: {c n.Reason}") |> ignore
    if not r.UntrustedFeeds.IsEmpty then
        sb.AppendLine() |> ignore
        sb.AppendLine(paint color "33;1" "Untrusted package feeds (not queried)") |> ignore
        for f in r.UntrustedFeeds do
            sb.AppendLine("  " + c f.Url) |> ignore
            if not f.NamedIn.IsEmpty then
                sb.AppendLine("    named in: " + c (String.Join(", ", f.NamedIn))) |> ignore
            if not f.Unresolved.IsEmpty then
                sb.AppendLine("    not resolved: " + c (String.Join(", ", f.Unresolved))) |> ignore
            match f.Reason, f.HowToTrust with
            | Some reason, _ -> sb.AppendLine("    can't be trusted: " + c reason) |> ignore
            | None, Some how ->
                for line in how.Split('\n') do
                    sb.AppendLine("    " + c line) |> ignore
            | None, None -> ()
    sb.ToString()
