/// The file watcher members of ArcVault. They forward to the FileWatcherService of the vault.
[<AutoOpen>]
module Main.ArcVaultFileWatcher

open Main.Services.FileWatcher
open Arcitisa.Electron.Shared.IPCTypes
open Main.ArcVaultState

/// The vault operations that the service cannot name, because they come later in the compile order.
let internal watcherOperations (vault: ArcVault) : FileWatcherContracts.FileWatcherOperations = {
    RequestSync = fun announce -> vault.Sync.RequestSync announce
    ReconcileDirectoriesIfCurrent =
        fun rootToken directoryPaths ->
            vault.FileTree.EnqueueFileTreeDirectoriesReconcileIfCurrent(rootToken, directoryPaths)
    PublishFileContentChanges = fun events -> vault.FileTree.PublishFileContentChanges events
    RevalidateLoadedDirectories = fun () -> vault.FileTree.EnqueueFileTreeRevalidateLoaded()
    InvalidateLargeObjectIndex = fun () -> vault.LargeObjects.InvalidateLargeObjectIndex()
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

    member internal this.ScheduleFileWatcherRestart(error: exn option) =
        this.FileWatcher.ScheduleFileWatcherRestart(watcherOperations this, error)

    member internal this.RunFileWatcherRestart() : unit =
        this.FileWatcher.RunFileWatcherRestart(watcherOperations this)

    member this.RestartFileWatcherOnFocus() =
        this.FileWatcher.RestartFileWatcherOnFocus(watcherOperations this)
