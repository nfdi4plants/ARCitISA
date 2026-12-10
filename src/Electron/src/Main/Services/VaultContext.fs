/// What the Sync, FileWatcher, LargeObjects and FileTree services read from their vault.
module Main.Services.VaultContext

/// Every getter returns the current value.
type VaultContext = {
    GetPath: unit -> string option
    GetCaseInsensitive: unit -> bool
    /// A root rename and a close advance the root token, and so does an ARC open or creation that fails. Each of them
    /// clears the pending watcher state (FileWatcherService.ClearPendingState), with or without a running watcher.
    /// A watcher error and its restart leave the root token alone. Work that compares the root token after an await
    /// discards its result when the root token moved.
    GetRootToken: unit -> int
    IsInitializingArc: unit -> bool
}
