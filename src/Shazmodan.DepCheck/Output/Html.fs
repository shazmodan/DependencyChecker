module Shazmodan.DepCheck.Output.Html

open System
open System.Net
open System.Text
open Shazmodan.DepCheck
open Shazmodan.DepCheck.Report

let private enc (s: string) = WebUtility.HtmlEncode s

let private css = """
:root{--bg:#fff;--fg:#1d2330;--mut:#667085;--line:#e4e7ec;--card:#f9fafb;--bad:#b42318;--badbg:#fee4e2;--ok:#067647;--okbg:#dcfae6;--warn:#93370d;--warnbg:#fef0c7;--info:#175cd3;--infobg:#d1e9ff}
@media(prefers-color-scheme:dark){:root{--bg:#101828;--fg:#f2f4f7;--mut:#98a2b3;--line:#344054;--card:#182230;--bad:#fda29b;--badbg:#55160c;--ok:#75e0a7;--okbg:#053321;--warn:#fec84b;--warnbg:#4e1d09;--info:#84caff;--infobg:#06254f}}
*{box-sizing:border-box}body{margin:0;font:14px/1.5 system-ui,Segoe UI,sans-serif;background:var(--bg);color:var(--fg)}
header,main{max-width:1100px;margin:0 auto;padding:16px 20px}h1{margin:0 0 4px;font-size:20px}.mut{color:var(--mut)}
.bar{display:flex;gap:12px;align-items:center;flex-wrap:wrap;margin:12px 0}input[type=search]{padding:6px 10px;border:1px solid var(--line);border-radius:6px;background:var(--card);color:var(--fg);min-width:240px}
.tabs button{padding:6px 14px;border:1px solid var(--line);background:var(--card);color:var(--fg);cursor:pointer}.tabs button:first-child{border-radius:6px 0 0 6px}.tabs button:last-child{border-radius:0 6px 6px 0}.tabs button[aria-selected=true]{background:var(--fg);color:var(--bg)}
details.item{border:1px solid var(--line);border-radius:8px;margin:8px 0;background:var(--card)}details.item>summary{cursor:pointer;padding:8px 12px;display:flex;gap:8px;align-items:center;flex-wrap:wrap}
.body{padding:0 12px 10px}table{border-collapse:collapse;width:100%}th,td{text-align:left;padding:4px 8px;border-top:1px solid var(--line);vertical-align:top}th{color:var(--mut);font-weight:600}
.badge{display:inline-block;padding:0 8px;border-radius:10px;font-size:12px;font-weight:600;background:var(--infobg);color:var(--info)}
.badge.Caution{background:var(--badbg);color:var(--bad)}.badge.Adopt{background:var(--okbg);color:var(--ok)}.badge.Trial,.badge.mismatch{background:var(--warnbg);color:var(--warn)}.badge.none{background:var(--line);color:var(--mut)}
details.ns{border:1px solid var(--line);border-radius:8px;margin:8px 0;background:var(--card)}details.ns>summary{cursor:pointer;padding:8px 12px}
.chip{display:inline-block;margin:0 6px 4px 0}.warn{background:var(--warnbg);color:var(--warn);padding:6px 12px;border-radius:6px;margin:4px 0}
.only-flagged .item:not(.flagged),.only-flagged tr.row:not(.flagged){display:none}[hidden]{display:none!important}
.flagged>summary .name,tr.flagged .name{color:var(--bad)}
.badge.Critical,.badge.High{background:var(--badbg);color:var(--bad)}.badge.Moderate,.badge.Low{background:var(--warnbg);color:var(--warn)}a.badge{text-decoration:none}
.only-vulnerable .item:not(.vulnerable),.only-vulnerable tr.row:not(.vulnerable){display:none}
summary>*,td,.chip,.warn{min-width:0;overflow-wrap:anywhere}
@media(max-width:700px){header,main{padding:10px}input[type=search]{min-width:0;flex:1 1 100%}.body{padding:0 8px 8px}
table,tbody,tr,td{display:block}thead{display:none}tr{border-top:1px solid var(--line);padding:6px 0}
td{display:flex;gap:8px;border:0;padding:1px 0}td::before{content:attr(data-label);flex:0 0 5.5em;color:var(--mut);font-weight:600}}
"""

let private js = """
const q=document.getElementById('q'),f=document.getElementById('flagged'),v=document.getElementById('vulnerable');
function apply(){const t=q.value.trim().toLowerCase();document.body.classList.toggle('only-flagged',f.checked);document.body.classList.toggle('only-vulnerable',!!v&&v.checked);
document.querySelectorAll('[data-search]').forEach(e=>{e.hidden=t!==''&&!e.dataset.search.includes(t)});
document.querySelectorAll('tr.row').forEach(r=>{const s=r.closest('details.item');r.hidden=t!==''&&!s.dataset.name.includes(t)&&!r.dataset.search.includes(t)});}
q.addEventListener('input',apply);f.addEventListener('change',apply);if(v)v.addEventListener('change',apply);
document.querySelectorAll('.tabs button').forEach(b=>b.addEventListener('click',()=>{
document.querySelectorAll('.tabs button').forEach(x=>x.setAttribute('aria-selected',x===b));
document.querySelectorAll('main>section').forEach(s=>s.hidden=s.id!==b.dataset.tab);}));
"""

let private badge (e: RadarEntry option) =
    match e with
    | Some e ->
        let cls = if e.Ring.Length > 0 && e.Ring |> Seq.forall Char.IsLetter then e.Ring else "other"
        let tip =
            [ (if e.Quadrant <> "" then "Quadrant: " + e.Quadrant else "")
              (if e.Status <> "" then "Status: " + e.Status else "")
              e.Description ]
            |> List.filter (fun s -> s <> "")
            |> String.concat Environment.NewLine
        $"""<span class="badge {enc cls}" title="{enc tip}">{enc e.Ring}</span>"""
        + (if e.IsNew then """ <span class="badge">new</span>""" else "")
    | None -> """<span class="badge none">not on radar</span>"""

/// One badge per advisory, linking to it when its URL is https (the only links the page has; nothing is loaded).
let private advisoryBadges (advisories: Vulnerabilities.Advisory list) =
    match advisories with
    | [] -> """<span class="mut">-</span>"""
    | xs ->
        xs
        |> List.map (fun a ->
            let severity = Vulnerabilities.severityName a.Severity
            let tip = enc (if a.Url = "" then $"{severity}: version {a.Version}" else $"{severity}: version {a.Version}, {a.Url}")
            if a.Url.StartsWith("https://", StringComparison.Ordinal) then
                $"""<a class="badge {severity}" href="{enc a.Url}" target="_blank" rel="noopener noreferrer" title="{tip}">{severity}</a>"""
            else
                $"""<span class="badge {severity}" title="{tip}">{severity}</span>""")
        |> String.concat " "

let render (r: Report) : string =
    let sb = StringBuilder()
    let add (s: string) = sb.AppendLine s |> ignore
    let flagged e = if isFlagged r e then " flagged" else ""
    let lower (s: string) = enc (s.ToLowerInvariant())
    let checkedVulnerabilities = r.Vulnerable.IsSome
    let vulnerable (advisories: Vulnerabilities.Advisory list) = if advisories.IsEmpty then "" else " vulnerable"

    add "<!DOCTYPE html>"
    add """<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">"""
    add "<title>Dependency report</title>"
    add ("<style>" + css + "</style></head><body>")
    add "<header>"
    add "<h1>Dependency report</h1>"
    add (
        $"""<div class="mut">{r.Solutions.Length} solutions &middot; {r.Packages.Length} packages &middot; {r.Flagged} flagged ({enc (String.Join(", ", r.FailRings))}){(match r.Vulnerable with Some n -> $" &middot; {n} vulnerable" | None -> "")}{(if r.NotScanned.IsEmpty then "" else $" &middot; {r.NotScanned.Length} not scanned")}</div>"""
    )
    for w in r.Warnings do
        add $"""<div class="warn">{enc w}</div>"""
    if not r.NotScanned.IsEmpty then
        add $"""<details class="ns" id="not-scanned"><summary><strong>Not scanned</strong> <span class="mut">{r.NotScanned.Length} repositories</span></summary><div class="body"><table><thead><tr><th>Repository</th><th>Reason</th></tr></thead><tbody>"""
        for n in r.NotScanned do
            add $"""<tr><td data-label="Repository">{enc n.Repository}</td><td data-label="Reason">{enc n.Reason}</td></tr>"""
        add "</tbody></table></div></details>"
    if not r.UntrustedFeeds.IsEmpty then
        add $"""<details class="ns" id="untrusted-feeds" open><summary><strong>Untrusted package feeds</strong> <span class="mut">{r.UntrustedFeeds.Length} not queried</span></summary><div class="body"><table><thead><tr><th>Feed</th><th>Named in</th><th>Not resolved</th><th>To trust it</th></tr></thead><tbody>"""
        for f in r.UntrustedFeeds do
            let trust =
                match f.Reason, f.HowToTrust with
                | Some reason, _ -> $"""Can't be trusted: {enc reason}"""
                | None, Some how -> $"""<pre>{enc how}</pre>"""
                | None, None -> ""
            add (
                $"""<tr><td data-label="Feed">{enc f.Url}</td><td data-label="Named in">{enc (String.Join(", ", f.NamedIn))}</td>"""
                + $"""<td data-label="Not resolved">{enc (String.Join(", ", f.Unresolved))}</td><td data-label="To trust it">{trust}</td></tr>"""
            )
        add "</tbody></table></div></details>"
    add """<div class="bar"><div class="tabs" role="tablist"><button role="tab" aria-selected="true" data-tab="by-solution">By solution</button><button role="tab" aria-selected="false" data-tab="by-package">By package</button></div>"""
    add (
        """<input id="q" type="search" placeholder="Search" aria-label="Search"><label><input id="flagged" type="checkbox"> Flagged only</label>"""
        + (if checkedVulnerabilities then """<label><input id="vulnerable" type="checkbox"> Vulnerable only</label>""" else "")
        + "</div>"
    )
    add "</header><main>"

    // ---- by solution ----
    add """<section id="by-solution">"""
    for s in r.Solutions do
        let flaggedCount =
            (s.Packages |> List.filter (fun p -> isFlagged r p.Entry) |> List.length)
            + (s.Frameworks |> List.filter (fun f -> isFlagged r f.Entry) |> List.length)
        let hasVulnerable = s.Packages |> List.exists (fun p -> not p.Advisories.IsEmpty)
        let repository = s.Repository |> Option.defaultValue ""
        let repoBadge = if repository = "" then "" else """<span class="badge">""" + enc repository + "</span>"
        let search =
            String.Join(" ", s.Name :: repository :: (s.Packages |> List.map (fun p -> p.Id)) @ (s.Frameworks |> List.map (fun f -> f.Display + " " + f.Moniker)))
        add (
            $"""<details class="item{(if flaggedCount > 0 then " flagged" else "")}{(if hasVulnerable then " vulnerable" else "")}" data-name="{lower s.Name}" data-search="{lower search}" open><summary><strong class="name">{enc s.Name}</strong>{repoBadge}<span class="mut">{enc s.Path}</span>"""
            + (if flaggedCount > 0 then $"""<span class="badge Caution">{flaggedCount} flagged</span>""" else "")
            + "</summary><div class=\"body\">"
        )
        add "<div><strong>Target frameworks:</strong> "
        for f in s.Frameworks do
            add $"""<span class="chip">{enc f.Moniker} {badge f.Entry}</span>"""
        if s.Frameworks.IsEmpty then add "<span class=\"mut\">none found</span>"
        add "</div>"
        if s.Packages.IsEmpty then
            add """<p class="mut">No packages.</p>"""
        else
            let vulnerabilitiesHead = if checkedVulnerabilities then "<th>Vulnerabilities</th>" else ""
            add $"<table><thead><tr><th>Package</th><th>Version</th><th>Ring</th>{vulnerabilitiesHead}<th>Used in</th></tr></thead><tbody>"
            for p in s.Packages do
                let used = if p.IsTransitive then "via " + String.Join(", ", p.Via) else String.Join(", ", p.Projects)
                add (
                    $"""<tr class="row{flagged p.Entry}{vulnerable p.Advisories}" data-search="{lower p.Id}"><td class="name" data-label="Package">{enc p.Id}</td><td data-label="Version">{enc (String.Join(", ", p.Versions))}</td><td data-label="Ring"><span>{badge p.Entry}</span></td>"""
                    + (if checkedVulnerabilities then $"""<td data-label="Vulnerabilities">{advisoryBadges p.Advisories}</td>""" else "")
                    + $"""<td class="mut" data-label="Used in">{enc used}</td></tr>"""
                )
            add "</tbody></table>"
        if s.UsedFeeds then
            add $"""<p class="mut">{enc feedsNote}</p>"""
        add "</div></details>"
    add "</section>"

    // ---- by package ----
    add """<section id="by-package" hidden>"""
    let summary (kind: string) (s: Summary) =
        add (
            $"""<details class="item{flagged s.Entry}{vulnerable s.Advisories}" data-name="{lower s.Name}" data-search="{lower s.Name}"><summary><strong class="name">{enc s.Name}</strong>{badge s.Entry}{(if s.Advisories.IsEmpty then "" else advisoryBadges s.Advisories)}<span class="mut">{kind} &middot; {s.Solutions.Length} solution(s)</span>"""
            + (if s.VersionMismatch then """<span class="badge mismatch">version mismatch</span>""" else "")
            + "</summary><div class=\"body\"><table><thead><tr><th>Version</th><th>Solutions</th></tr></thead><tbody>"
        )
        for (v, sols) in s.Versions do
            add $"""<tr><td data-label="Version">{enc (if v = "" then "(unspecified)" else v)}</td><td data-label="Solutions">{enc (String.Join(", ", sols))}</td></tr>"""
        add "</tbody></table></div></details>"
    for s in r.Packages do summary "package" s
    for s in r.Frameworks do summary "target framework" s
    add "</section>"

    add ("</main><script>" + js + "</script></body></html>")
    sb.ToString()
