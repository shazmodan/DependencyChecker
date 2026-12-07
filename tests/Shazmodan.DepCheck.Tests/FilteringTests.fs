module FilteringTests

open Xunit
open Shazmodan.DepCheck

let private opts = ({ Includes = []; Excludes = []; OnlyRadar = false }: Filtering.FilterOptions)

[<Theory>]
[<InlineData("Microsoft.Extensions.Logging", false)>]
[<InlineData("System.Text.Json", false)>]
[<InlineData("NETStandard.Library", false)>]
[<InlineData("runtime.win-x64.Microsoft.NETCore.App", false)>]
[<InlineData("Azure.Core", false)>]
[<InlineData("Serilog", true)>]
[<InlineData("Newtonsoft.Json", true)>]
let ``default exclusions hide framework-ish packages`` (id: string, shown: bool) =
    Assert.Equal(shown, Filtering.keep opts false id)

[<Fact>]
let ``include glob brings excluded packages back`` () =
    let o = { opts with Includes = [ "Microsoft.*" ] }
    Assert.True(Filtering.keep o false "Microsoft.Extensions.Logging")
    Assert.False(Filtering.keep o false "System.Text.Json")

[<Fact>]
let ``include all disables the default exclusions`` () =
    let o = { opts with Includes = [ "all" ] }
    Assert.True(Filtering.keep o false "System.Text.Json")

[<Fact>]
let ``radar match always wins over the default exclusions`` () =
    Assert.True(Filtering.keep opts true "Microsoft.AspNet.Web.Optimization")

[<Fact>]
let ``exclude hides extra packages`` () =
    let o = { opts with Excludes = [ "Newtonsoft.*" ] }
    Assert.False(Filtering.keep o false "Newtonsoft.Json")

[<Fact>]
let ``only-radar hides unmatched packages`` () =
    let o = { opts with OnlyRadar = true }
    Assert.False(Filtering.keep o false "Newtonsoft.Json")
    Assert.True(Filtering.keep o true "Serilog")
