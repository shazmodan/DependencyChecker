module Shazmodan.DepCheck.Csv

open System.Text

/// RFC 4180 parser: quoted fields, "" escapes, newlines inside quotes, optional BOM.
let parse (text: string) : string list list =
    let text = if text.Length > 0 && int text[0] = 0xFEFF then text.Substring 1 else text
    let rows = ResizeArray<string list>()
    let row = ResizeArray<string>()
    let field = StringBuilder()
    let mutable inQuotes = false
    let mutable i = 0
    let mutable rowHasContent = false
    let endField () =
        row.Add(field.ToString())
        field.Clear() |> ignore
    let endRow () =
        endField ()
        rows.Add(List.ofSeq row)
        row.Clear()
        rowHasContent <- false
    while i < text.Length do
        let c = text[i]
        if inQuotes then
            if c = '"' then
                if i + 1 < text.Length && text[i + 1] = '"' then
                    field.Append '"' |> ignore
                    i <- i + 1
                else
                    inQuotes <- false
            else
                field.Append c |> ignore
        else
            match c with
            | '"' ->
                inQuotes <- true
                rowHasContent <- true
            | ',' ->
                endField ()
                rowHasContent <- true
            | '\r' -> ()
            | '\n' -> endRow ()
            | _ ->
                field.Append c |> ignore
                rowHasContent <- true
        i <- i + 1
    if rowHasContent || field.Length > 0 || row.Count > 0 then
        endRow ()
    List.ofSeq rows
