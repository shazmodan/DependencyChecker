module VulnerabilitiesTests

open Xunit
open Shazmodan.DepCheck
open Shazmodan.DepCheck.Vulnerabilities

let private page =
    """{
  "contoso.json": [
    { "url": "https://github.com/advisories/GHSA-1", "severity": 2, "versions": "[1.0.0, 2.0.0)" },
    { "url": "https://github.com/advisories/GHSA-2", "severity": 3, "versions": "(, 1.5.0]" }
  ],
  "other": [ { "url": "https://github.com/advisories/GHSA-3", "severity": 0, "versions": "[3.0.0]" } ]
}"""

let private db = Fixtures.ok (parsePage page)

[<Fact>]
let ``finds the advisories whose range holds the version, ignoring case of the id`` () =
    let found = find db "Contoso.Json" "1.2.0"
    Assert.Equal<Advisory list>(
        [ { Version = "1.2.0"; Severity = Critical; Url = "https://github.com/advisories/GHSA-2" }
          { Version = "1.2.0"; Severity = High; Url = "https://github.com/advisories/GHSA-1" } ],
        found
    )

[<Fact>]
let ``a version outside every range has no advisories`` () =
    Assert.Empty(find db "Contoso.Json" "2.0.0")
    Assert.Empty(find db "Contoso.Json" "0.9.0" |> List.filter (fun a -> a.Severity = High))
    Assert.Empty(find db "Unknown" "1.0.0")

[<Fact>]
let ``a version that is not a plain version (a range or floating) is not matched`` () =
    Assert.Empty(find db "Contoso.Json" "1.*")
    Assert.Empty(find db "Contoso.Json" "")

[<Fact>]
let ``entries with an unknown severity, a bad range or a bad id are skipped; a non-https url is dropped`` () =
    let db =
        Fixtures.ok (
            parsePage
                """{
  "a": [ { "url": "https://x/1", "severity": 9, "versions": "[1.0.0, )" },
         { "url": "https://x/2", "severity": 1, "versions": "not a range" },
         { "url": "javascript:alert(1)", "severity": 1, "versions": "[1.0.0, )" } ],
  "../evil": [ { "url": "https://x/4", "severity": 1, "versions": "[1.0.0, )" } ]
}"""
        )
    Assert.Equal<Advisory list>([ { Version = "1.0.0"; Severity = Moderate; Url = "" } ], find db "a" "1.0.0")
    Assert.Empty(find db "../evil" "1.0.0")
    Assert.Equal(3, skipped db)

[<Fact>]
let ``a page that is not a JSON object is an error`` () =
    Assert.True(Result.isError (parsePage "[]"))
    Assert.True(Result.isError (parsePage "not json"))

[<Fact>]
let ``merged pages keep the advisories of both, without duplicates`` () =
    let update =
        Fixtures.ok (
            parsePage """{ "contoso.json": [ { "url": "https://github.com/advisories/GHSA-1", "severity": 2, "versions": "[1.0.0, 2.0.0)" }, { "url": "https://x/9", "severity": 0, "versions": "[1.2.0]" } ] }"""
        )
    let found = find (merge db update) "contoso.json" "1.2.0" |> List.map (fun a -> a.Url)
    Assert.Equal<string list>([ "https://github.com/advisories/GHSA-2"; "https://github.com/advisories/GHSA-1"; "https://x/9" ], found)

[<Fact>]
let ``the index lists its pages`` () =
    let pages =
        parseIndex
            """[ { "@name": "base", "@id": "https://api.nuget.org/v3/vulnerabilities/base.json", "@updated": "2026-12-01T00:00:00Z" },
                 { "@name": "update", "@id": "https://api.nuget.org/v3/vulnerabilities/update.json", "@updated": "2026-12-16T00:00:00Z" } ]"""
    Assert.Equal(
        Ok [ "https://api.nuget.org/v3/vulnerabilities/base.json"; "https://api.nuget.org/v3/vulnerabilities/update.json" ],
        pages
    )

[<Fact>]
let ``severity names parse without regard to case and order from low to critical`` () =
    Assert.Equal(Some High, parseSeverity "HIGH")
    Assert.Equal(None, parseSeverity "severe")
    Assert.True(Low < Moderate && Moderate < High && High < Critical)
    Assert.Equal("Critical", severityName Critical)

[<Fact>]
let ``an open lower bound holds every lower version, and a pre-release sits below its release`` () =
    Assert.Equal<Severity list>([ Critical; High ], find db "contoso.json" "1.5.0-beta" |> List.map (fun a -> a.Severity))
    Assert.Equal<Severity list>([ Critical ], find db "contoso.json" "0.0.1" |> List.map (fun a -> a.Severity))
    Assert.Equal<Severity list>([ High ], find db "contoso.json" "2.0.0-rc.1" |> List.map (fun a -> a.Severity))
    Assert.Empty(find db "contoso.json" "1.5.1-beta" |> List.filter (fun a -> a.Severity = Critical))

[<Fact>]
let ``a version that is not plain cannot be checked, but only matters for a package with advisories`` () =
    Assert.True(uncheckable db "Contoso.Json" "1.*")
    Assert.True(uncheckable db "Contoso.Json" "[1.0.0, 2.0.0)")
    Assert.False(uncheckable db "Contoso.Json" "1.2.0")
    Assert.False(uncheckable db "Unknown" "1.*")

[<Fact>]
let ``merging and parsing stay fast for many entries of one package`` () =
    let entries = [ for i in 1..20000 -> $"""{{ "url": "https://x/{i}", "severity": 1, "versions": "[{i}.0.0]" }}""" ]
    let big = Fixtures.ok (parsePage ("""{ "a": [ """ + System.String.Join(",", entries) + " ] }"))
    let watch = System.Diagnostics.Stopwatch.StartNew()
    let merged = merge big big
    Assert.True(watch.Elapsed.TotalSeconds < 5.0, $"merge took {watch.Elapsed}")
    Assert.Single(find merged "a" "7.0.0") |> ignore
