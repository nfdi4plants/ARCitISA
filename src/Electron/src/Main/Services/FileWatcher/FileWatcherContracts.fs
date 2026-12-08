/// What the file watcher service needs from the vault around it.
module Main.Services.FileWatcher.FileWatcherContracts

open Fable.Core
open Main.Services.FileWatcher.FileWatcherTypes

/// What the service reads from the vault and calls through it, such as the sync request, besides the shared getters
/// of the VaultContext. Each getter runs at call time, so the service never holds a stale value.
type FileWatcherContext = {
    AdvanceRootToken: unit -> unit
    IsCloseApproved: unit -> bool
    /// False when the vault may not revalidate its file tree (no open ARC, an initialization, a write, a root rename,
    /// a pending or approved close, or a destroyed window). Also false while a close waits for an import or running
    /// operations to end. The service adds its own watcher checks.
    LifecycleAllowsFocusRestart: unit -> bool
    /// Asks the vault to check its files and load changes. While another operation owns the vault, it records the
    /// request and resolves at once. The flag announces the load to the renderer.
    RequestSync: bool -> JS.Promise<unit>
    ReconcileDirectoriesIfCurrent: int -> string[] -> JS.Promise<unit>
    PublishFileContentChanges: ArcVaultFileSystemEvent list -> JS.Promise<unit>
    RevalidateLoadedDirectories: unit -> JS.Promise<unit>
    InvalidateLargeObjectIndex: unit -> unit
}
