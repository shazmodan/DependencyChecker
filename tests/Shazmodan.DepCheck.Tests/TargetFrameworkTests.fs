module TargetFrameworkTests

open Xunit
open Shazmodan.DepCheck

[<Theory>]
[<InlineData("net10.0", ".NET10")>]
[<InlineData("net8.0-windows", ".NET8")>]
[<InlineData("net8.0-windows10.0.19041", ".NET8")>]
[<InlineData("net5.0", ".NET5")>]
[<InlineData("netcoreapp3.1", ".NET Core 3.1")>]
[<InlineData("netstandard2.0", ".NET Standard 2.0")>]
[<InlineData("net472", ".NET Framework 4.7.2")>]
[<InlineData("net461", ".NET Framework 4.6.1")>]
[<InlineData("net48", ".NET Framework 4.8")>]
[<InlineData("net45", ".NET Framework 4.5")>]
[<InlineData("NET8.0", ".NET8")>]
let ``monikers map to radar display names`` (moniker: string, expected: string) =
    Assert.Equal(expected, TargetFrameworks.displayName moniker)

[<Theory>]
[<InlineData("v4.7.2", "net472")>]
[<InlineData("v4.8", "net48")>]
[<InlineData("v4.0", "net40")>]
let ``legacy TargetFrameworkVersion converts to moniker`` (v: string, expected: string) =
    Assert.Equal(expected, TargetFrameworks.fromLegacyVersion v)

[<Fact>]
let ``unknown moniker is returned unchanged`` () =
    Assert.Equal("uap10.0", TargetFrameworks.displayName "uap10.0")
