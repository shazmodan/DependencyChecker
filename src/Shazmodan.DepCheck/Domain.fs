namespace Shazmodan.DepCheck

type PackageKind =
    | Direct
    | Transitive of broughtInBy: string list

type PackageRef =
    { Id: string
      Version: string
      Kind: PackageKind }

/// Where a project's transitive packages came from.
type TransitiveSource =
    /// obj/project.assets.json, written by a restore: exact.
    | FromAssets
    /// Resolved from NuGet feeds without a restore: may differ from a real restore.
    | FromFeeds

/// A `<ProjectReference>` as written in the project (properties expanded, separators made native).
type ProjectReference =
    { Include: string
      /// `PrivateAssets="all"`: what lies behind the reference does not flow to projects that reference this one.
      PrivateAssets: bool }

type ProjectInfo =
    { Path: string
      TargetFrameworks: string list
      Packages: PackageRef list
      ProjectReferences: ProjectReference list
      /// Lower-cased ids of the packages referenced with `PrivateAssets="all"`: they do not flow to referencing projects.
      PrivatePackages: Set<string>
      Warnings: string list
      /// Central package versions that pin transitive packages (`CentralPackageTransitivePinningEnabled`).
      CentralPins: Map<string, string>
      /// None when transitive packages were not looked for, or could not be found.
      TransitiveFrom: TransitiveSource option }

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
