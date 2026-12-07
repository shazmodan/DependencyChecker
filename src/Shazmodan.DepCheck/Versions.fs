/// NuGet-style version ordering: segment by segment, padded with zeros, a pre-release below its release.
module Shazmodan.DepCheck.Versions

open System

let private segment (a: string) (b: string) =
    match Int64.TryParse a, Int64.TryParse b with
    | (true, x), (true, y) -> compare x y
    | (true, _), _ -> -1
    | _, (true, _) -> 1
    | _ -> String.Compare(a, b, StringComparison.OrdinalIgnoreCase)

let private segments (a: string[]) (b: string[]) =
    let n = max a.Length b.Length
    let rec go i =
        if i >= n then
            0
        else
            let x = if i < a.Length then a[i] else "0"
            let y = if i < b.Length then b[i] else "0"
            let c = segment x y
            if c <> 0 then c else go (i + 1)
    go 0

/// Pre-release labels are not zero-padded: with equal leading labels the shorter one is lower (beta < beta.0).
let private labels (a: string[]) (b: string[]) =
    let n = min a.Length b.Length
    let rec go i =
        if i >= n then compare a.Length b.Length
        else
            let c = segment a[i] b[i]
            if c <> 0 then c else go (i + 1)
    go 0

let private split (v: string) =
    let v =
        match v.IndexOf '+' with
        | -1 -> v
        | i -> v.Substring(0, i)
    match v.IndexOf '-' with
    | -1 -> v.Split '.', None
    | i -> v.Substring(0, i).Split '.', Some(v.Substring(i + 1).Split '.')

let order (a: string) (b: string) : int =
    let (coreA, preA), (coreB, preB) = split a, split b
    let c = segments coreA coreB
    if c <> 0 then
        c
    else
        match preA, preB with
        | None, None -> 0
        | None, Some _ -> 1
        | Some _, None -> -1
        | Some x, Some y -> labels x y
