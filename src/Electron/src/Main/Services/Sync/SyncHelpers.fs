/// Sync helpers that other modules use: the path of a disk change and the check for a busy vault.
module Main.Services.Sync.SyncHelpers

open Main.Services.Sync.ArcDiskState

let internal changedPath (change: ArcDiskChange) : string =
    match change with
    | Added path
    | Changed path
    | Removed path -> path

/// True for the errors that mean the vault is busy with another operation and a retry can succeed.
let isVaultBusyError (error: exn) : bool =
    match error with
    | :? VaultBusyError -> true
    | _ -> false
