/// Compares the structural ARC files on disk with the file versions memory was last in sync with.
module Main.Services.Sync.ArcDiskState

open Main.ARCtrlExtensions
open Main.ArcMerge
open Main.Bindings.Filesystem
open Main.Bindings.Path
open Main.Services.FileSystem
open Arcitisa.Components.Shared

/// The stat data that tells two versions of a file apart. Reading it needs no workbook parsing.
type FileFingerprint = { SizeBytes: float; MtimeMs: float }

type ScannedFile = {
    /// The ARC-relative path as found on disk.
    RelativePath: string
    Fingerprint: FileFingerprint
}

/// The structural files of an ARC. The key makes paths that name the same file compare equal.
type ArcDiskSnapshot = Map<PathKey, ScannedFile>

let internal scanWithAsync
    (readEntries: string -> ReaddirOptions -> Fable.Core.JS.Promise<Dirent[]>)
    (statFile: string -> Fable.Core.JS.Promise<Stats>)
    (caseInsensitive: bool)
    (arcPath: string)
    : Fable.Core.JS.Promise<ArcDiskSnapshot> =
    promise {
        // A folder below the root that vanishes during the scan counts as missing. A missing root stays
        // an error, because an empty result would look like every file of the ARC was deleted.
        let readEntriesIfPresent (path: string) (options: ReaddirOptions) = promise {
            try
                return! readEntries path options
            with error ->
                if path <> arcPath && FileSystemIO.isMissingPathError error then
                    return [||]
                else
                    return raise error
        }

        let! relativePaths = discoverStructuralArcFilePathsWithAsync readEntriesIfPresent arcPath

        let! scannedFiles =
            relativePaths
            |> Array.map (fun relativePath -> promise {
                try
                    let! stats = statFile (join [| arcPath; relativePath |])

                    return
                        Some {
                            RelativePath = relativePath
                            Fingerprint = {
                                SizeBytes = stats.size
                                MtimeMs = stats.mtimeMs
                            }
                        }
                with error ->
                    if FileSystemIO.isMissingPathError error then
                        return None
                    else
                        return raise error
            })
            |> Promise.all

        return
            scannedFiles
            |> Array.choose id
            |> Array.map (fun file -> PathKey.ofPath caseInsensitive file.RelativePath, file)
            |> Map.ofArray
    }

/// Lists and stats the structural files of an ARC. It reads no workbook content.
let scan (caseInsensitive: bool) (arcPath: string) =
    scanWithAsync readdirWithTypesAsync statAsync caseInsensitive arcPath

/// The file events that lead from one snapshot to another.
let diff (known: ArcDiskSnapshot) (current: ArcDiskSnapshot) : FileEvent list =
    let event eventName (file: ScannedFile) = {
        EventName = eventName
        Path = file.RelativePath
    }

    [
        for KeyValue(key, file) in current do
            match known |> Map.tryFind key with
            | None -> yield event EventName.Add file
            // A case-only rename keeps the key, so it has to show as a removal and an addition.
            | Some knownFile when knownFile.RelativePath <> file.RelativePath ->
                yield event EventName.Unlink knownFile
                yield event EventName.Add file
            | Some knownFile when knownFile.Fingerprint <> file.Fingerprint -> yield event EventName.Change file
            | Some _ -> ()

        for KeyValue(key, file) in known do
            if not (current |> Map.containsKey key) then
                yield event EventName.Unlink file
    ]

/// The known snapshot after an own write. Only entries that differ between the scans around the write move. A file that
/// already differed before the write loads in the next sync only if the write left it alone, so writers that rewrite files sync first.
let acknowledge (known: ArcDiskSnapshot) (pre: ArcDiskSnapshot) (post: ArcDiskSnapshot) : ArcDiskSnapshot =
    let withWritten =
        post
        |> Map.fold
            (fun state key file ->
                match pre |> Map.tryFind key with
                | Some preFile when
                    preFile.Fingerprint = file.Fingerprint
                    && preFile.RelativePath = file.RelativePath
                    ->
                    state
                | _ -> state |> Map.add key file
            )
            known

    pre
    |> Map.fold
        (fun state key _ ->
            if post |> Map.containsKey key then
                state
            else
                state |> Map.remove key
        )
        withWritten
