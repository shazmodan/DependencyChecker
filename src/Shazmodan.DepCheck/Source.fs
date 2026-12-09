/// Where scanned files come from: the disk, or one Azure DevOps repository's item listing. Discovery, Scan and
/// ProjectReader read only through a FileSource, so local and remote scans follow the same rules.
module Shazmodan.DepCheck.Source

open System
open System.IO
open System.Xml.Linq

type FileSource =
    { FileExists: string -> bool
      DirectoryExists: string -> bool
      /// Files directly in a folder, as full paths.
      FilesIn: string -> string list
      /// Subfolders that may be entered, as full paths. Symlinks and junctions are never listed.
      FoldersIn: string -> string list
      /// A file's bytes. Throws when the file is missing, unreadable or larger than the limit.
      Read: int64 -> string -> byte[]
      /// True when the files are on this machine: only then may restore run or obj/project.assets.json be read.
      IsLocal: bool }

/// Symlinks and junctions are never followed: they can loop or leave the tree.
let private isLink (dir: string) =
    try
        (DirectoryInfo dir).Attributes.HasFlag FileAttributes.ReparsePoint
    with _ ->
        true

let disk: FileSource =
    { FileExists = File.Exists
      DirectoryExists = Directory.Exists
      FilesIn = fun dir -> Directory.GetFiles dir |> List.ofArray
      FoldersIn = fun dir -> Directory.GetDirectories dir |> Array.filter (isLink >> not) |> List.ofArray
      Read = Safe.readBytes
      IsLocal = true }

/// Text with its encoding detected from a byte order mark, UTF-8 otherwise (as File.ReadAllText does).
let readText (source: FileSource) (limitBytes: int64) (path: string) : string =
    use reader = new StreamReader(new MemoryStream(source.Read limitBytes path), Text.Encoding.UTF8, true)
    reader.ReadToEnd()

/// Untrusted XML: no DTDs, and the size cap of Safe.loadXml.
let loadXml (source: FileSource) (path: string) : XElement =
    use stream = new MemoryStream(source.Read Safe.xmlLimit path)
    Safe.parseXml stream

let private comparer = StringComparer.OrdinalIgnoreCase

/// A read-only source over a list of repository paths (`/src/App/App.csproj`, folders included), mapped under
/// `root`. Listing and existence checks are answered from the list; `fetch` gets a file's bytes by repository path
/// and is called only for the files actually read, once each.
let fromListing (root: string) (files: string list) (folders: string list) (fetch: int64 -> string -> byte[]) : FileSource =
    let root = Path.TrimEndingDirectorySeparator(Path.GetFullPath root)
    // a backslash or a `.`/`..` segment cannot be mapped faithfully onto a local path, so such entries are left out
    let invalid = Path.GetInvalidPathChars()
    let usable (p: string) =
        not (p.Contains(char 92))
        && p.IndexOfAny invalid < 0
        && p.Length < 2048
        && p.Split('/', StringSplitOptions.RemoveEmptyEntries) |> Array.forall (fun s -> s <> "." && s <> "..")
    let toLocal (repoPath: string) =
        Path.GetFullPath(Path.Combine(root, repoPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)))
    let index (paths: string list) =
        paths
        |> List.filter (fun p -> usable p && p.Trim('/') <> "")
        |> List.map (fun p -> toLocal p, "/" + p.Trim('/'))
        |> List.distinctBy (fun (l, _) -> l.ToUpperInvariant())
    let fileIndex = index files
    let folderIndex = index folders
    let fileMap = Collections.Generic.Dictionary<string, string>(comparer)
    for l, r in fileIndex do fileMap[l] <- r
    let folderSet = Collections.Generic.HashSet<string>(folderIndex |> List.map fst, comparer)
    folderSet.Add root |> ignore
    let byParent (entries: (string * string) list) =
        entries
        |> List.groupBy (fun (l, _) -> Path.GetDirectoryName l)
        |> List.map (fun (parent, xs) -> parent, xs |> List.map fst)
        |> fun groups -> Collections.Generic.Dictionary<string, string list>(dict groups, comparer)
    let filesByParent = byParent fileIndex
    let foldersByParent = byParent folderIndex
    let lookup (d: Collections.Generic.Dictionary<string, string list>) (dir: string) =
        match d.TryGetValue(Path.TrimEndingDirectorySeparator(Path.GetFullPath dir)) with
        | true, xs -> xs
        | _ -> []
    let cache = Collections.Concurrent.ConcurrentDictionary<string, Lazy<byte[]>>(comparer)
    { FileExists = fun p -> fileMap.ContainsKey(Path.GetFullPath p)
      DirectoryExists = fun p -> folderSet.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath p))
      FilesIn = lookup filesByParent
      FoldersIn = lookup foldersByParent
      Read =
        fun limit p ->
            match fileMap.TryGetValue(Path.GetFullPath p) with
            | true, repoPath ->
                let bytes = cache.GetOrAdd(repoPath, fun rp -> lazy (fetch limit rp)).Value
                if int64 bytes.Length > limit then
                    failwithf "%s is larger than %d MB" (Path.GetFileName p) (limit / 1048576L)
                bytes
            | _ -> raise (FileNotFoundException($"File not found: {p}"))
      IsLocal = false }
