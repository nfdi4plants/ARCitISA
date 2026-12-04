/// What the large objects service needs from the vault around it.
module Main.Services.LargeObjects.LargeObjectsContracts

/// The vault state the service reads. Every getter returns the current value, so the service never holds a stale one.
type LargeObjectsContext = {
    GetPath: unit -> string option
    GetCaseInsensitive: unit -> bool
    /// The vault lifecycle check that the content check and the focus check share.
    CanRevalidateFileTree: unit -> bool
}
