module DependencyChecker.TargetFrameworks

open System.Text.RegularExpressions

let private modern = Regex(@"^net(\d+)\.(\d+)(?:-.*)?$", RegexOptions.IgnoreCase)
let private core = Regex(@"^netcoreapp(\d+\.\d+)$", RegexOptions.IgnoreCase)
let private standard = Regex(@"^netstandard(\d+\.\d+)$", RegexOptions.IgnoreCase)
let private framework = Regex(@"^net(\d{2,3})$", RegexOptions.IgnoreCase)

/// Maps a target framework moniker to the name the tech radar uses.
let displayName (moniker: string) : string =
    let m = moniker.Trim()
    let r = modern.Match m
    if r.Success && int r.Groups[1].Value >= 5 then
        $".NET{r.Groups[1].Value}"
    else
        let c = core.Match m
        if c.Success then
            $".NET Core {c.Groups[1].Value}"
        else
            let s = standard.Match m
            if s.Success then
                $".NET Standard {s.Groups[1].Value}"
            else
                let f = framework.Match m
                if f.Success then
                    ".NET Framework " + System.String.Join(".", f.Groups[1].Value.ToCharArray())
                else
                    m

/// `v4.7.2` -> `net472`
let fromLegacyVersion (v: string) : string =
    "net" + v.Trim().TrimStart('v', 'V').Replace(".", "")
