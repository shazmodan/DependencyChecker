module Shazmodan.DepCheck.Glob

open System

/// Case-insensitive glob match supporting `*` (any run of characters) and `?` (exactly one character).
let isMatch (pattern: string) (input: string) : bool =
    let p = pattern
    let s = input
    let mutable pi = 0
    let mutable si = 0
    let mutable starPi = -1
    let mutable starSi = 0
    let eq (a: char) (b: char) = Char.ToUpperInvariant a = Char.ToUpperInvariant b
    let mutable failed = false
    while not failed && si < s.Length do
        if pi < p.Length && (p[pi] = '?' || (p[pi] <> '*' && eq p[pi] s[si])) then
            pi <- pi + 1
            si <- si + 1
        elif pi < p.Length && p[pi] = '*' then
            starPi <- pi
            starSi <- si
            pi <- pi + 1
        elif starPi >= 0 then
            pi <- starPi + 1
            starSi <- starSi + 1
            si <- starSi
        else
            failed <- true
    if failed then
        false
    else
        while pi < p.Length && p[pi] = '*' do
            pi <- pi + 1
        pi = p.Length
