/// Helpers for handling untrusted input: size caps, XML without DTDs, path containment, terminal-safe text.
module Shazmodan.DepCheck.Safe

open System
open System.IO
open System.Xml
open System.Xml.Linq

/// Control characters, bidi overrides/isolates and line/paragraph separators can reorder or hide text.
let private isDangerous (ch: char) =
    let c = int ch
    Char.IsControl ch
    || (c >= 0x202A && c <= 0x202E)
    || (c >= 0x2066 && c <= 0x2069)
    || c = 0x200E || c = 0x200F || c = 0x2028 || c = 0x2029

/// Replaces dangerous characters (ESC, BEL, C1, bidi overrides ...) so untrusted text cannot drive the terminal.
let clean (s: string) : string =
    if isNull s then "" else String.map (fun c -> if isDangerous c then '?' else c) s

let private checkSize (limit: int64) (path: string) =
    let len = FileInfo(path).Length
    if len > limit then
        failwithf "%s is larger than %d MB" (Path.GetFileName path) (limit / 1048576L)

let readText (limitBytes: int64) (path: string) : string =
    checkSize limitBytes path
    File.ReadAllText path

let xmlLimit = 5L * 1024L * 1024L

/// Parses XML with DTD processing prohibited. The caller has already capped the size of the stream.
let parseXml (stream: Stream) : XElement =
    let settings =
        XmlReaderSettings(
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 20000000L
        )
    use reader = XmlReader.Create(stream, settings)
    (XDocument.Load reader).Root

/// Loads XML with DTD processing prohibited and a size cap.
let loadXml (path: string) : XElement =
    checkSize xmlLimit path
    use stream = File.OpenRead path
    parseXml stream

/// Reads a file's bytes, refusing files over the limit.
let readBytes (limitBytes: int64) (path: string) : byte[] =
    checkSize limitBytes path
    File.ReadAllBytes path

let private comparison =
    if OperatingSystem.IsWindows() then StringComparison.OrdinalIgnoreCase else StringComparison.Ordinal

/// True when `path` is `root` or inside it, after normalisation.
let isUnder (root: string) (path: string) : bool =
    let sep = string Path.DirectorySeparatorChar
    let r = Path.TrimEndingDirectorySeparator(Path.GetFullPath root) + sep
    let p = Path.TrimEndingDirectorySeparator(Path.GetFullPath path) + sep
    p.StartsWith(r, comparison)

/// True when `path`, or a folder between it and `root`, is a symlink or junction (or cannot be checked): following
/// it could leave the tree that `isUnder` approved by name.
let throughLink (root: string) (path: string) : bool =
    let isLink (info: FileSystemInfo) =
        info.Exists && (not (isNull info.LinkTarget) || info.Attributes.HasFlag FileAttributes.ReparsePoint)
    try
        let top = Path.TrimEndingDirectorySeparator(Path.GetFullPath root)
        let rec up (dir: DirectoryInfo) =
            if isNull dir || String.Equals(Path.TrimEndingDirectorySeparator dir.FullName, top, comparison) then false
            elif isLink dir then true
            else up dir.Parent
        isLink (FileInfo path) || up (FileInfo path).Directory
    with _ ->
        true
