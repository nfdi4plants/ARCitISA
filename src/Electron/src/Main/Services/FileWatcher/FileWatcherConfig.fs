/// Sets up the chokidar watcher on an ARC: whether it polls, and which paths it watches.
module Main.Services.FileWatcher.FileWatcherConfig

open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.FileIOHelper
open Fable.Core.JsInterop
open Main.Bindings

/// isStructuralFileWatcherPath passes the ARC-relative path. Chokidar often asks before it has stat data, so the
/// shared rule always runs as for a file and gives a path the same answer with or without stats.
/// Import staging folders stay hidden here only, because they exist for the length of an import.
let internal isFileWatcherPathIgnored (path: string) =
    let normalizedPath = PathHelpers.normalizeSeparators path
    let temporaryImportPattern = """(^|/)\.arcitisa-import-[0-9a-fA-F]{32}(/|$)"""

    isIgnoredInventoryEntry (PathHelpers.getNameFromPath normalizedPath) normalizedPath false
    || System.Text.RegularExpressions.Regex.IsMatch(normalizedPath, temporaryImportPattern)

/// Environment variable that forces polling for network or FUSE mounts, where native file events do not arrive.
[<Literal>]
let private watchPollingEnvironmentVariable = "ARCITISA_WATCH_POLLING"

/// Decides between polling and native events. An explicit choice wins. Otherwise the environment flag
/// forces polling on any platform and the platform default applies without it.
let internal resolveFileWatcherPolling
    (platform: string)
    (environmentFlag: string option)
    (explicitChoice: bool option)
    =
    match explicitChoice with
    | Some choice -> choice
    | None ->
        environmentFlag = Some "1"
        || System.String.Equals(platform, "win32", System.StringComparison.OrdinalIgnoreCase)

/// Timings of the watcher in milliseconds. Tests shorten them. The write values are chokidar's defaults.
type internal FileWatcherTuning = {
    PollingIntervalMs: int
    BinaryPollingIntervalMs: int
    WriteStabilityMs: int
    WritePollMs: int
}

let internal defaultFileWatcherTuning = {
    PollingIntervalMs = 200
    BinaryPollingIntervalMs = 400
    WriteStabilityMs = 2000
    WritePollMs = 100
}

/// Keeps the permanent watcher on ARC structure. Chokidar often asks before it has stat data, so the path shape
/// decides first, and chokidar's stats (when present) only separate files from folders where the shape allows both.
let internal isStructuralFileWatcherPath
    (arcPath: string)
    (candidatePath: string)
    (stats: Chokidar.IWatchedStats option)
    =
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
        && ArcEntityPathRules.isStructuralWatcherPath
            relativePath
            (stats |> Option.map (fun value -> value.isDirectory ()))

let internal createWatchOptions (path: string) (usePolling: bool) (tuning: FileWatcherTuning) =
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

let internal createFileWatcherWith (tuning: FileWatcherTuning) (path: string) (usePolling: bool option) =
    // Native Windows file events can keep handles that block app-initiated folder renames.
    let usePolling =
        resolveFileWatcherPolling
            (Node.processPlatform ())
            (Node.environmentVariable watchPollingEnvironmentVariable)
            usePolling

    Chokidar.Chokidar.watch (path, createWatchOptions path usePolling tuning)
