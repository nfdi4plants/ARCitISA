/// Helpers of the sync service.
module Main.Services.Sync.SyncHelpers

open Fable.Core
open Main.Services.Sync.ArcDiskState
open Main.ArcMerge

let internal toFileEvents (changes: ArcDiskChange list) : FileEvent list =
    changes
    |> List.map (fun change ->
        match change with
        | Added path -> {
            EventName = EventName.Add
            Path = path
          }
        | Changed path -> {
            EventName = EventName.Change
            Path = path
          }
        | Removed path -> {
            EventName = EventName.Unlink
            Path = path
          }
    )

let internal changedPath (change: ArcDiskChange) : string =
    match change with
    | Added path
    | Changed path
    | Removed path -> path

[<Literal>]
let private WriteBusyMessage =
    "ARCitISA is still saving another change. Please wait a moment and try again."

[<Literal>]
let private ExternalOperationBusyMessage =
    "Another operation, such as a Git pull or a file download, is still running. Please try again when it has finished."

[<Literal>]
let private LoadingBusyMessage =
    "ARCitISA is still loading external changes. Please wait a moment and try again."

let internal writeBusyError () : exn = VaultBusyError WriteBusyMessage :> exn

let internal externalOperationBusyError () : exn =
    VaultBusyError ExternalOperationBusyMessage :> exn

let internal loadingBusyError () : exn =
    VaultBusyError LoadingBusyMessage :> exn

/// True for the errors that mean the vault is busy with another operation and a retry can succeed.
let isVaultBusyError (error: exn) : bool =
    match error with
    | :? VaultBusyError -> true
    | _ -> false

let internal resolvedUnit () : JS.Promise<unit> = JS.Constructors.Promise.resolve ()
