/// What the file watcher service needs from the vault around it.
module Main.Services.FileWatcher.FileWatcherContracts

open Fable.Core
open Arcitisa.Electron.Shared.IPCTypes
open Main.Services.FileWatcher.FileWatcherTypes

/// What the service reads from the vault and calls through it, such as the state notification and the sync request.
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
    /// Asks the vault to check its files and load changes. While another operation owns the vault, it records the
    /// request and resolves at once. The flag announces the load to the renderer.
    RequestSync: bool -> JS.Promise<unit>
    ReconcileDirectoriesIfCurrent: int -> string[] -> JS.Promise<unit>
    PublishFileContentChanges: ArcVaultFileSystemEvent list -> JS.Promise<unit>
    RevalidateLoadedDirectories: unit -> JS.Promise<unit>
    InvalidateLargeObjectIndex: unit -> unit
}
