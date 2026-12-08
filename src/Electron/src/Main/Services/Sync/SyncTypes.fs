namespace Main.Services.Sync

open Main.ArcMerge
open Main.Services.Sync.ArcDiskState

/// Who owns the files of the vault. Own writes and syncs exclude everything else. External operations can overlap each other.
type ArcSyncMode =
    | Idle
    /// A scan is looking for changes. Edits are accepted and no notice shows.
    | Checking
    | Syncing
    | OwnWrite
    | ExternalOperation of depth: int
    /// The ARC folder moves. Callers that ask meanwhile wait or are refused.
    | RootRename

/// How a sync ended.
type internal ArcSyncOutcome =
    | Synced of finalScan: ArcDiskSnapshot
    /// The root changed or the vault closed while it ran, so nothing was applied.
    | Discarded
    | SyncFailed of exn

/// What Save knows before it writes.
type internal SaveDiskState =
    /// Also covers a write with syncFirst = false, where nothing was compared before the write.
    | NoUnsyncedFiles
    /// The sync before the Save failed, so these changed files are not in memory.
    | UnsyncedFiles of changes: FileEvent list * syncError: exn

/// The error of a vault that is busy with another operation. A retry after a short wait can succeed.
type VaultBusyError(message: string) =
    inherit exn(message)
