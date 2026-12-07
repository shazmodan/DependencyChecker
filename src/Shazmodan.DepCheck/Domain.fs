namespace Shazmodan.DepCheck

type PackageKind =
    | Direct
    | Transitive of broughtInBy: string list

type PackageRef =
    { Id: string
      Version: string
      Kind: PackageKind }

type ProjectInfo =
    { Path: string
      TargetFrameworks: string list
      Packages: PackageRef list
      Warnings: string list }

type SolutionInfo =
    { Path: string
      Name: string
      Projects: ProjectInfo list }

type RadarEntry =
    { Name: string
      Ring: string
      Quadrant: string
      IsNew: bool
      Status: string
      Description: string }
