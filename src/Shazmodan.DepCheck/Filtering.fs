module Shazmodan.DepCheck.Filtering

type FilterOptions =
    { Includes: string list
      Excludes: string list
      OnlyRadar: bool }

let defaultExclusions =
    [ "Microsoft.*"; "System.*"; "NETStandard.*"; "runtime.*"; "Azure.*" ]

let private any (globs: string list) (id: string) =
    globs |> List.exists (fun g -> Glob.isMatch g id)

/// Whether a package should appear in the report. A radar match overrides the default exclusions;
/// an explicit --exclude always hides.
let keep (o: FilterOptions) (hasRadarMatch: bool) (id: string) : bool =
    if any o.Excludes id then false
    elif o.OnlyRadar && not hasRadarMatch then false
    elif hasRadarMatch then true
    elif o.Includes |> List.exists (fun i -> i.Equals("all", System.StringComparison.OrdinalIgnoreCase)) then true
    elif any o.Includes id then true
    else not (any defaultExclusions id)
