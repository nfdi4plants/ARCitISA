/// The check for a busy vault that other modules use.
module Main.Services.Sync.SyncHelpers

/// True for the errors that mean the vault is busy with another operation and a retry can succeed.
let isVaultBusyError (error: exn) : bool =
    match error with
    | :? VaultBusyError -> true
    | _ -> false
