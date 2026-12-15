/// What the file watcher service needs from the vault around it.
module Main.Services.FileWatcher.FileWatcherContracts

/// What the service reads from the vault and calls through it, besides the shared getters of the VaultContext. Each
/// getter runs at call time.
type FileWatcherContext = {
    AdvanceRootToken: unit -> unit
    IsCloseApproved: unit -> bool
    /// False when the vault may not revalidate its file tree (no open ARC, an initialization, a write, a root rename,
    /// a pending or approved close, or a destroyed window). Also false while a close waits for an import or running
    /// operations to end. The service adds its own watcher checks.
    LifecycleAllowsFocusRestart: unit -> bool
}
