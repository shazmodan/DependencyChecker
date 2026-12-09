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

/// A solution, or the projects of a scan root that has no solution at all.
type GroupKind =
    | Solution
    | Projects

type SolutionInfo =
    { Path: string
      Name: string
      Projects: ProjectInfo list
      Kind: GroupKind
      /// `project/repo` (or `collection/project/repo`) for groups read from Azure DevOps.
      Repository: string option }

/// A repository that was not scanned, and why.
type NotScanned = { Repository: string; Reason: string }

type RadarEntry =
    { Name: string
      Ring: string
      Quadrant: string
      IsNew: bool
      Status: string
      Description: string }
