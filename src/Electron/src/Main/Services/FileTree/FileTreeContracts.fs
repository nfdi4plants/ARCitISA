/// What the file tree service needs from the vault around it.
module Main.Services.FileTree.FileTreeContracts

open Arcitisa.Electron.Shared.IPCTypes

/// The vault state the service reads, besides the shared getters of the VaultContext. Every getter returns the
/// current value.
type FileTreeContext = {
    /// False while a root rename or a close is under way, or when the window is gone.
    LifecycleAllowsDirectoryLoad: unit -> bool
    /// The vault lifecycle check that RevalidateDirectories reads. The large object checks and the focus watcher
    /// restart use the same check.
    CanRevalidateFileTree: unit -> bool
    GetFileWatcherStateDto: unit -> FileWatcherStateDto
}
