module CsvTests

open Xunit
open Shazmodan.DepCheck

let private check (expected: string list list) (actual: string list list) =
    Assert.True((expected = actual), sprintf "%A" actual)

[<Fact>]
let ``parses simple rows`` () =
    check [ [ "a"; "b" ]; [ "c"; "d" ] ] (Csv.parse "a,b\nc,d\n")

[<Fact>]
let ``handles quotes, escaped quotes and embedded newlines`` () =
    let rows = Csv.parse "n,d\r\nx,\"he said \"\"hi\"\",\nsecond line\"\r\ny,z"
    check [ [ "n"; "d" ]; [ "x"; "he said \"hi\",\nsecond line" ]; [ "y"; "z" ] ] rows

[<Fact>]
let ``strips BOM and keeps empty fields`` () =
    check [ [ "a"; ""; "c" ] ] (Csv.parse "﻿a,,c")

[<Fact>]
let ``no trailing empty row for trailing newline`` () =
    Assert.Equal(1, (Csv.parse "a,b\n").Length)
