module Fixtures

open System.IO

let root =
    Path.Combine(System.AppContext.BaseDirectory, "TestData")

let path (parts: string list) = Path.Combine(root :: parts |> Array.ofList)

let ok r =
    match r with
    | Ok v -> v
    | Error e -> failwithf "expected Ok but got Error: %s" e
