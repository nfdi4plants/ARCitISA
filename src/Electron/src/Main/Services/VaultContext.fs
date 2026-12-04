/// What the Sync, FileWatcher, LargeObjects and FileTree services read from their vault.
module Main.Services.VaultContext

/// Every getter returns the current value, so a service never holds a stale one.
type VaultContext = {
    GetPath: unit -> string option
    GetCaseInsensitive: unit -> bool
    /// The token that a root rename and a close advance. Work that compares it after an await discards its result
    /// when the token moved.
    GetRootToken: unit -> int
    IsInitializingArc: unit -> bool
}
