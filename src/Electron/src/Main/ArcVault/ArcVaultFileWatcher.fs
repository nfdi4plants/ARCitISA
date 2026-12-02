/// The file watcher members of ArcVault. They forward to the FileWatcherService of the vault.
[<AutoOpen>]
module Main.ArcVaultFileWatcher

open Main.Services.FileWatcher
open Arcitisa.Electron.Shared.IPCTypes
open Arcitisa.Electron.Shared.IPCTypes.MainToRendererIpc
open Main.ArcVaultState

/// The vault operations that the service cannot name, because they come later in the compile order.
let internal watcherOperations (vault: ArcVault) : FileWatcherContracts.FileWatcherOperations = {
    RequestSync = fun announce -> vault.RequestSync announce
    ReconcileDirectoriesIfCurrent =
        fun rootToken directoryPaths -> vault.EnqueueFileTreeDirectoriesReconcileIfCurrent(rootToken, directoryPaths)
    PublishFileContentChanges = fun events -> vault.PublishFileContentChanges events
    RevalidateLoadedDirectories = fun () -> vault.EnqueueFileTreeRevalidateLoaded()
    InvalidateLargeObjectIndex = fun () -> vault.InvalidateLargeObjectIndex()
}

type ArcVault with

    member internal this.ApplyWatcherFileTreeEvents(events: ArcVaultFileSystemEvent list) =
        this.FileWatcher.ApplyWatcherFileTreeEvents(watcherOperations this, events)

    member internal this._FileEventController(sendMsgApi: IArcFileWatcherApi) =
        this.FileWatcher.FileEventController(
            watcherOperations this,
            (fun isLoading -> sendMsgApi.IsLoadingChanges isLoading)
        )

    member internal this.StartFileWatcherAsync(?usePolling: bool) : Fable.Core.JS.Promise<FileWatcherStartOutcome> =
        this.FileWatcher.StartFileWatcherAsync(watcherOperations this, ?usePolling = usePolling)

    member internal this.ReportFileWatcherPermissionError(code: string, error: exn) =
        this.FileWatcher.ReportFileWatcherPermissionError(code, error)

    member this.StartFileWatcher(?usePolling: bool) =
        this.FileWatcher.StartFileWatcher(watcherOperations this, ?usePolling = usePolling)

    member internal this.CancelFileWatcherRestart() =
        this.FileWatcher.CancelFileWatcherRestart()

    member internal this.ArmFileWatcherStableReset(token: int) =
        this.FileWatcher.ArmFileWatcherStableReset token

    member internal this.OnFileWatcherError(token: int, error: exn) =
        this.FileWatcher.OnFileWatcherError(watcherOperations this, token, error)

    member internal this.ScheduleFileWatcherRestart(error: exn option) =
        this.FileWatcher.ScheduleFileWatcherRestart(watcherOperations this, error)

    member internal this.RunFileWatcherRestart() : unit =
        this.FileWatcher.RunFileWatcherRestart(watcherOperations this)

    member internal this.EnqueueWatcherResync() : Fable.Core.JS.Promise<unit> =
        this.FileWatcher.EnqueueWatcherResync(watcherOperations this)

    member this.CanRestartFileWatcherOnFocus =
        this.FileWatcher.CanRestartFileWatcherOnFocus

    member this.RestartFileWatcherOnFocus() =
        this.FileWatcher.RestartFileWatcherOnFocus(watcherOperations this)

    member this.ClearPendingFileWatcherState() =
        this.FileWatcher.ClearPendingFileWatcherState()

    member this.StopFileWatcher() = this.FileWatcher.StopFileWatcher()
