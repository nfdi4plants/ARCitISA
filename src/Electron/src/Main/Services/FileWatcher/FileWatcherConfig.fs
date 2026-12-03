/// Sets up the chokidar watcher on an ARC: whether it polls, and which paths it watches.
module Main.Services.FileWatcher.FileWatcherConfig

open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.FileIOHelper
open Fable.Core.JsInterop
open Main.Bindings

let shouldUsePollingByDefault (platform: string) =
    System.String.Equals(platform, "win32", System.StringComparison.OrdinalIgnoreCase)

/// Chokidar passes cwd-relative paths without telling files from directories, so the shared rule runs as for a file.
/// Import staging folders stay hidden here only, because they exist for the length of an import.
let isFileWatcherPathIgnored (path: string) =
    let normalizedPath = PathHelpers.normalizeSeparators path
    let temporaryImportPattern = """(^|/)\.arcitisa-import-[0-9a-fA-F]{32}(/|$)"""

    isIgnoredInventoryEntry (PathHelpers.getNameFromPath normalizedPath) normalizedPath false
    || System.Text.RegularExpressions.Regex.IsMatch(normalizedPath, temporaryImportPattern)

/// Environment variable that forces polling for network or FUSE mounts, where native file events do not arrive.
[<Literal>]
let watchPollingEnvironmentVariable = "ARCITISA_WATCH_POLLING"

/// Decides between polling and native events. An explicit choice wins. Otherwise the environment flag
/// forces polling on any platform and the platform default applies without it.
let resolveFileWatcherPolling (platform: string) (environmentFlag: string option) (explicitChoice: bool option) =
    match explicitChoice with
    | Some choice -> choice
    | None -> environmentFlag = Some "1" || shouldUsePollingByDefault platform

/// Timings of the watcher in milliseconds. Tests shorten them. The write values are chokidar's defaults.
type FileWatcherTuning = {
    PollingIntervalMs: int
    BinaryPollingIntervalMs: int
    WriteStabilityMs: int
    WritePollMs: int
}

let defaultFileWatcherTuning = {
    PollingIntervalMs = 200
    BinaryPollingIntervalMs = 400
    WriteStabilityMs = 2000
    WritePollMs = 100
}

/// Keeps the permanent watcher on ARC structure. Chokidar often asks before it has stat data, so the path shape
/// decides first and the stats only separate files from folders where the shape allows both.
let isStructuralWatcherPathOfKind (arcPath: string) (candidatePath: string) (isDirectory: bool option) =
    let absolutePath =
        if Path.isAbsolute candidatePath then
            candidatePath
        else
            Path.resolve [| arcPath; candidatePath |]

    match tryGetRepoRelativePathOrRoot arcPath absolutePath with
    | None -> false
    | Some relativePath ->
        // Import staging folders and git metadata are checked on the relative path, so a parent folder of the ARC
        // with such a name cannot hide the whole ARC.
        (relativePath = "" || not (isFileWatcherPathIgnored relativePath))
        && ArcEntityPathRules.isStructuralWatcherPath relativePath isDirectory

/// The watcher's own decision, where chokidar's stats (when present) tell files from folders.
let isStructuralFileWatcherPath (arcPath: string) (candidatePath: string) (stats: Chokidar.IWatchedStats option) =
    isStructuralWatcherPathOfKind arcPath candidatePath (stats |> Option.map (fun value -> value.isDirectory ()))

let createWatchOptions (path: string) (usePolling: bool) (tuning: FileWatcherTuning) =
    let ignored =
        System.Func<string, Chokidar.IWatchedStats option, bool>(fun candidatePath stats ->
            not (isStructuralFileWatcherPath path candidatePath stats)
        )

    let awaitWriteFinish =
        Chokidar.AwaitWriteFinishOptions(
            stabilityThreshold = tuning.WriteStabilityMs,
            pollInterval = tuning.WritePollMs
        )

    if usePolling then
        Chokidar.WatchOptions(
            cwd = path,
            awaitWriteFinish = !^awaitWriteFinish,
            ignored = !^ignored,
            ignoreInitial = true,
            usePolling = true,
            interval = tuning.PollingIntervalMs,
            binaryInterval = tuning.BinaryPollingIntervalMs
        )
    else
        Chokidar.WatchOptions(
            cwd = path,
            awaitWriteFinish = !^awaitWriteFinish,
            ignored = !^ignored,
            ignoreInitial = true
        )

let createFileWatcherWith (tuning: FileWatcherTuning) (path: string) (usePolling: bool option) =
    // Native Windows file events can keep handles that block app-initiated folder renames.
    let usePolling =
        resolveFileWatcherPolling
            (Main.Bindings.Node.processPlatform ())
            (Main.Bindings.Node.environmentVariable watchPollingEnvironmentVariable)
            usePolling

    Chokidar.Chokidar.watch (path, createWatchOptions path usePolling tuning)

let createFileWatcher (path: string) (usePolling: bool option) =
    createFileWatcherWith defaultFileWatcherTuning path usePolling
