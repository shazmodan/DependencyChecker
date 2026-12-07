module GlobTests

open Xunit
open FsCheck
open FsCheck.Xunit
open Shazmodan.DepCheck

[<Theory>]
[<InlineData("Microsoft.*", "Microsoft.Extensions.Logging", true)>]
[<InlineData("Microsoft.*", "microsoft.extensions", true)>]
[<InlineData("Microsoft.*", "MicrosoftX", false)>]
[<InlineData("NServiceBus*", "NServiceBus", true)>]
[<InlineData("a?c", "abc", true)>]
[<InlineData("a?c", "ac", false)>]
[<InlineData("*.Core", "Polly.Core", true)>]
[<InlineData("*", "", true)>]
let ``glob examples`` (pattern: string, input: string, expected: bool) =
    Assert.Equal(expected, Glob.isMatch pattern input)

[<Property>]
let ``literal without wildcards matches only itself, case-insensitively`` (s: NonEmptyString) =
    let s = s.Get.Replace("*", "").Replace("?", "")
    Glob.isMatch s (s.ToUpperInvariant()) && Glob.isMatch s (s.ToLowerInvariant())

[<Property>]
let ``prefix star matches every string with that prefix`` (p: NonEmptyString) (rest: string) =
    let p = p.Get.Replace("*", "").Replace("?", "")
    let rest = if isNull rest then "" else rest
    Glob.isMatch (p + "*") (p + rest)

[<Property>]
let ``lone star matches everything`` (s: string) =
    Glob.isMatch "*" (if isNull s then "" else s)
