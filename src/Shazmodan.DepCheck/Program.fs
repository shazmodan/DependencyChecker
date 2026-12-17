module Shazmodan.DepCheck.Program

open System

[<EntryPoint>]
let main argv =
    let cache = IO.Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData, "depcheck")
    // The current folder is not trusted (it may be the scanned repository); the user profile is.
    let configDirs = [ Environment.CurrentDirectory ]
    let trustedDirs = [ Environment.GetFolderPath Environment.SpecialFolder.UserProfile ]
    Console.OutputEncoding <- Text.UTF8Encoding(false)
    Cli.run Radar.httpFetch AzureDevOps.httpGet (fun name -> Option.ofObj (Environment.GetEnvironmentVariable name)) trustedDirs configDirs cache Environment.CurrentDirectory Restore.dotnet (not Console.IsOutputRedirected) Console.Out Console.Error argv
