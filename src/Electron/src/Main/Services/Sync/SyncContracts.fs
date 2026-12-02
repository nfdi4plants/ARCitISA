/// What the sync service needs from the vault around it.
module Main.Services.Sync.SyncContracts

open ARCtrl
open Arcitisa.Electron.Shared.IPCTypes

/// The vault state the service reads and the calls it makes. Every getter returns the current value, so the service
/// never holds a stale one. The Publish callbacks only send to the renderer and never change sync state.
type SyncContext = {
    GetPath: unit -> string option
    GetCaseInsensitive: unit -> bool
    /// The token that a root rename and a close advance. A running check or sync discards its result when it moved.
    GetRootToken: unit -> int
    GetArc: unit -> ARC option
    SetArc: ARC -> unit
    RefreshHasUnsavedArcChangesFlag: unit -> unit
    IsInitializingArc: unit -> bool
    IsWindowDestroyed: unit -> bool
    /// False while a root rename or a close runs. The service checks the rest of the focus condition itself.
    LifecycleAllowsFocusSync: unit -> bool
    PublishSyncStarted: unit -> unit
    PublishSyncFinished: ArcSyncFinishedDto -> unit
    PublishSyncFailed: string -> unit
    Log: string -> unit
}
