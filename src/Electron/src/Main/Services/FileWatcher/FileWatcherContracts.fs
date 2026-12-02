/// What the file watcher service needs from the vault around it.
module Main.Services.FileWatcher.FileWatcherContracts

open Fable.Core
open Arcitisa.Electron.Shared.IPCTypes
open Main.Services.FileWatcher.FileWatcherTypes

/// What the service reads from the vault and sends through it, such as the state notification and the sync.
/// Each getter runs at call time, so the service never holds a stale value.
type FileWatcherContext = {
    GetPath: unit -> string option
    GetCaseInsensitive: unit -> bool
    GetRootToken: unit -> int
    AdvanceRootToken: unit -> unit
    IsInitializingArc: unit -> bool
    IsWindowDestroyed: unit -> bool
    IsCloseApproved: unit -> bool
    /// The lifecycle checks of the focus restart that the context has no getter for.
    LifecycleAllowsFocusRestart: unit -> bool
    PublishStateChanged: FileWatcherStateDto -> unit
    /// Creates the sender of the loading notification when a watcher starts. Returns its callback.
    CreateLoadingReporter: unit -> (bool -> unit)
    Log: string -> unit
    /// Runs a sync of the vault. The flag says whether the renderer is told about it.
    RequestSync: bool -> JS.Promise<unit>
    ReconcileDirectoriesIfCurrent: int -> string[] -> JS.Promise<unit>
    PublishFileContentChanges: ArcVaultFileSystemEvent list -> JS.Promise<unit>
    RevalidateLoadedDirectories: unit -> JS.Promise<unit>
    InvalidateLargeObjectIndex: unit -> unit
}
