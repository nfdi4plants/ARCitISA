/// What the sync service needs from the vault around it.
module Main.Services.Sync.SyncContracts

open ARCtrl

/// The vault state the service reads and the calls it makes, besides the shared getters of the VaultContext. Every
/// getter returns the current value, so the service never holds a stale one.
type SyncContext = {
    GetArc: unit -> ARC option
    SetArc: ARC -> unit
    RefreshHasUnsavedArcChangesFlag: unit -> unit
    /// False while a root rename runs or a close is pending or approved. The service checks the rest of the focus
    /// condition itself.
    LifecycleAllowsFocusSync: unit -> bool
}
