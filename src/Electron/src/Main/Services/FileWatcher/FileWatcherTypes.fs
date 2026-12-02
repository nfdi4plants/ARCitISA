[<AutoOpen>]
module Main.Services.FileWatcher.FileWatcherTypes

open Arcitisa.Electron.Shared.IPCTypes

type ArcVaultFileSystemEvent = {
    EventName: string
    RelativePath: string
    AbsolutePath: string
}

/// State of the permanent structural file watcher of a vault.
type FileWatcherState =
    | Stopped
    | Starting
    | Running
    /// The watcher is absent after a failed start, a readiness timeout or an error. Focus and the restart backoff bring it back.
    | Degraded of reason: string
    /// Restarts stopped after the last backoff step because the system ran out of watches or file descriptors.
    | Unavailable of reason: string

/// The watcher state as the renderer sees it. Only unavailable asks the user for anything.
let fileWatcherStateToDto (state: FileWatcherState) : FileWatcherStateDto =
    match state with
    | FileWatcherState.Degraded reason -> {|
        state = FileWatcherStatus.Degraded
        reason = reason
      |}
    | FileWatcherState.Unavailable reason -> {|
        state = FileWatcherStatus.Unavailable
        reason = reason
      |}
    | FileWatcherState.Stopped
    | FileWatcherState.Starting
    | FileWatcherState.Running -> {|
        state = FileWatcherStatus.Running
        reason = ""
      |}

type FileWatcherStartOutcome =
    | Ready
    | TimedOut
    | Failed of exn
    /// The watcher was stopped, replaced or retired while the start was running, so the caller owns nothing.
    | Stopped
