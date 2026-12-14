/// What the sync service needs from the vault around it.
module Main.Services.Sync.SyncContracts

open ARCtrl

/// The vault state the service reads and the calls it makes, besides the shared getters of the VaultContext. Every
/// getter returns the current value.
type SyncContext = {
    GetArc: unit -> ARC option
    SetArc: ARC -> unit
    RefreshHasUnsavedArcChangesFlag: unit -> unit
}
