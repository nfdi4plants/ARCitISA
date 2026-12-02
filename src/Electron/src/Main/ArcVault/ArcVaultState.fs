/// The ArcVault class, its state types and the ARC lifecycle exceptions that the ArcVault modules share.
module Main.ArcVaultState

open System.Collections.Generic
open Fable.Core
open Fable.Core.JsInterop
open Fable.Electron
open Fable.Electron.Main
open Main
open Main.Bindings.PromiseRace
open Main.ARCtrlExtensions
open Main.Bindings
open Main.Bindings.Filesystem
open Main.Bindings.Path
open Main.ArcMerge
open Main.ArcVaultHelper
open Main.Services.FileWatcher
open Main.Services.FileWatcher.FileWatcherContracts
open Main.Services.LargeObjects
open Main.Services.LargeObjects.LargeObjectsContracts
open Main.Services.FileTree
open Main.Services.FileTree.FileTreeContracts
open Main.Services.Sync
open Main.Services.Sync.SyncContracts
open Main.Services.FileImport.FileImportCoordinator
open Main.Services.MarkdownResolverService
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.IPCTypes
open Arcitisa.Electron.Shared.IPCTypes.IPCTypesHelper
open Arcitisa.Electron.Shared.IPCTypes.MainToRendererIpc
open Arcitisa.Electron.Shared.FileIOTypes
open Arcitisa.Electron.Shared.FileIOHelper
open ARCtrl

type ArcLoadCancelledException(targetWindowId: int) =
    inherit exn($"Loading the ARC was cancelled because window {targetWindowId} was closed.")
    member _.targetWindowId = targetWindowId

let (|ArcLoadCancelledException|_|) (error: exn) =
    match error with
    | :? ArcLoadCancelledException as cancellation -> Some cancellation.targetWindowId
    | _ -> None

exception ArcCreatedButClosedException of targetWindowId: int

/// <summary>
/// Represents a vault window in the application, optionally associated with a file path.
/// </summary>
/// <param name="path">Can be None if not opened ARC.</param>
type ArcVault(window: BrowserWindow) as self =

    let mutable arcPath: string option = None

    let defaultCaseInsensitive =
        match Main.VersionControl.ProviderComposition.currentPathCaseSensitivity () with
        | VersionControlService.Abstractions.CaseInsensitive -> true
        | VersionControlService.Abstractions.CaseSensitive -> false

    /// The service reads the vault through these closures. They run after construction, so `self` is set by then.
    let sync =
        SyncService {
            GetPath = fun () -> arcPath
            GetCaseInsensitive = fun () -> self.isCaseInsensitive
            GetRootToken = fun () -> self.RootToken
            GetArc = fun () -> self.arc
            SetArc = fun arc -> self.SetArc arc
            RefreshHasUnsavedArcChangesFlag = fun () -> self.RefreshHasUnsavedArcChangesFlag()
            IsInitializingArc = fun () -> self.isInitializingArc
            IsWindowDestroyed = fun () -> window.isDestroyed ()
            LifecycleAllowsFocusSync =
                fun () ->
                    not self.isRenamingArcRoot
                    && not self.isCloseRequestPending
                    && not self.isCloseApproved
            SendSyncStarted = fun () -> WindowSend.send<IArcSyncRendererApi> window (fun api -> api.arcSyncStarted ())
            SendSyncFinished =
                fun dto -> WindowSend.send<IArcSyncRendererApi> window (fun api -> api.arcSyncFinished dto)
            SendSyncFailed =
                fun message -> WindowSend.send<IArcSyncRendererApi> window (fun api -> api.arcSyncFailed message)
            Log = fun message -> arcitisalogfn window.id "%s" message
        }

    /// The service reads the vault through these closures. They run after construction, so `self` is set by then.
    let fileWatcher =
        FileWatcherService(
            {
                GetPath = fun () -> arcPath
                GetCaseInsensitive = fun () -> self.isCaseInsensitive
                GetRootToken = fun () -> self.RootToken
                AdvanceRootToken = fun () -> self.RootToken <- self.RootToken + 1
                IsInitializingArc = fun () -> self.isInitializingArc
                IsWindowDestroyed = fun () -> window.isDestroyed ()
                IsCloseApproved = fun () -> self.isCloseApproved
                LifecycleAllowsFocusRestart =
                    fun () ->
                        not self.Sync.IsBusyWriting
                        && not self.isRenamingArcRoot
                        && not self.isCloseRequestPending
                        && not self.isWaitingForImportCleanup
                        && not self.isWaitingForOperationsOnClose
                PublishStateChanged =
                    fun state ->
                        if not (window.isDestroyed ()) then
                            WindowSend.send<IFileTreeRendererApi> window (fun api -> api.fileWatcherStateChanged state)
                CreateLoadingReporter =
                    fun () ->
                        let sendWatcherMessage = WindowSend.sender<IArcFileWatcherApi> window
                        fun isLoading -> sendWatcherMessage (fun api -> api.IsLoadingChanges isLoading)
                Log = fun message -> arcitisalogfn window.id "%s" message
                RequestSync = fun announce -> self.Sync.RequestSync announce
                ReconcileDirectoriesIfCurrent =
                    fun rootToken directoryPaths ->
                        self.FileTree.EnqueueFileTreeDirectoriesReconcileIfCurrent(rootToken, directoryPaths)
                PublishFileContentChanges = fun events -> self.FileTree.PublishFileContentChanges events
                RevalidateLoadedDirectories = fun () -> self.FileTree.EnqueueFileTreeRevalidateLoaded()
                InvalidateLargeObjectIndex = fun () -> self.LargeObjects.InvalidateLargeObjectIndex()
            }
        )

    /// The service reads the vault through these closures. They run after construction, so `self` is set by then.
    let largeObjects =
        LargeObjectsService {
            GetPath = fun () -> arcPath
            GetCaseInsensitive = fun () -> self.isCaseInsensitive
            IsWindowDestroyed = fun () -> window.isDestroyed ()
            CanRevalidateFileTree = fun () -> self.CanRevalidateFileTree
            PublishIndexSnapshot =
                fun snapshot ->
                    WindowSend.send<IFileTreeRendererApi> window (fun api -> api.largeObjectIndexUpdate snapshot)
            Log = fun message -> arcitisalogfn window.id "%s" message
        }

    /// The service reads the vault through these closures. They run after construction, so `self` is set by then.
    let fileTree =
        FileTreeService(
            defaultCaseInsensitive,
            {
                GetPath = fun () -> arcPath
                GetCaseInsensitive = fun () -> self.isCaseInsensitive
                GetRootToken = fun () -> self.RootToken
                IsInitializingArc = fun () -> self.isInitializingArc
                LifecycleAllowsDirectoryLoad =
                    fun () ->
                        not self.isRenamingArcRoot
                        && not self.isCloseRequestPending
                        && not self.isCloseApproved
                        && not (window.isDestroyed ())
                CanRevalidateFileTree = fun () -> self.CanRevalidateFileTree
                CheckLfsContentOf = fun directories -> self.LargeObjects.CheckLfsContentOf directories
                GetFileWatcherStateDto = fun () -> fileWatcherStateToDto self.FileWatcher.fileWatcherState
                PublishDirectoryUpdate =
                    fun update ->
                        WindowSend.send<IFileTreeRendererApi> window (fun api -> api.fileTreeDirectoryUpdate update)
                PublishFileContentChanged =
                    fun change ->
                        WindowSend.send<IFileTreeRendererApi>
                            window
                            (fun api ->
                                api.fileContentChanged {|
                                    path = change.path
                                    sizeBytes = change.sizeBytes
                                    mtimeMs = change.mtimeMs
                                |}
                            )
                Log = fun message -> arcitisalogfn window.id "%s" message
            }
        )

    member val window: BrowserWindow = window with get

    /// One per window. Serves images and checks link targets for Markdown.
    member val MarkdownResolver = MarkdownResolverService(window.id, (fun () -> arcPath)) with get

    member this.path
        with get () = arcPath
        and set (value: string option) = arcPath <- value

    /// Whether the file system under the open ARC root ignores case. Starts as the platform default and is
    /// probed when the ARC opens.
    member val isCaseInsensitive: bool = defaultCaseInsensitive with get, set

    member val arc: ARC option = None with get, private set
    // This flag is intentionally coarse and can remain true even if later edits restore the previous logical state.
    //Good workaround, for a missing member 👍 Might even be more performant, than calculating a isDirty flag. On the other hand, it is unable to detect if changes are removed again. For example:
    //Add Assay 1 -> Set hasUnsavedArcChanges <- true
    //Remove Assay 1 -> Still true, even tough changes were removed again and it is in its original state.
    //I am not sure if performance of calculating changes or precision should be more important. Lets see in the future. Maybe you can add this comment as /// comment on this member?
    /// Dirty marker for unsaved in-memory ARC mutations.
    member val hasUnsavedArcChanges: bool = false with get, private set
    member this.Sync: SyncService = sync
    member this.FileTree: FileTreeService = fileTree
    member this.FileWatcher: FileWatcherService = fileWatcher
    member this.LargeObjects: LargeObjectsService = largeObjects

    /// True while RenameOpenArcRoot runs. The focus handler leaves the watcher alone then.
    member val isRenamingArcRoot: bool = false with get, set

    member val activeFileImport: ActiveFileImport option = None with get, set
    member val isWaitingForImportCleanup = false with get, set
    /// True only while an ARC is being opened or initially created in this vault.
    member val isInitializingArc = false with get, set
    member val isWaitingForOperationsOnClose = false with get, set
    member val isOperationCloseApproved = false with get, set

    /// True when the renderer may ask for a revalidation. During a write, a root rename, an initialization or a
    /// pending close the tree is about to change anyway, so the request is skipped.
    /// The large object focus check and content check use it too, so a change here changes them.
    member this.CanRevalidateFileTree =
        this.path.IsSome
        && not this.isInitializingArc
        && not this.Sync.IsBusyWriting
        && not this.isRenamingArcRoot
        && not this.isCloseRequestPending
        && not this.isCloseApproved
        && not (this.window.isDestroyed ())

    /// Moves when the pending watcher state is cleared, which a root rename and a close do. A running check or sync compares it after each await and discards its result if it moved.
    member val internal RootToken = 0 with get, set

    /// The text editor of the window has unsaved edits, as the renderer last reported. A reload resets it.
    member val hasUnsavedTextChanges: bool = false with get, set

    /// Indicates whether a close confirmation dialog is currently open.
    member val isCloseRequestPending: bool = false with get, set
    /// Allows a confirmed close to pass through the onClose handler exactly once.
    member val isCloseApproved: bool = false with get, set

    /// This function mutably sets the active ARC in memory without persisting to disk.
    member this.SetArc(arc: ARC) =
        this.arc <- Some arc

        if not (this.window.isDestroyed ()) then
            this.window.title <- Arcitisa.Electron.Shared.ApplicationVersion.windowTitle (Some arc.Identifier)

    member this.ClearArc() =
        this.arc <- None
        this.hasUnsavedArcChanges <- false

        if not (this.window.isDestroyed ()) then
            this.window.title <- Arcitisa.Electron.Shared.ApplicationVersion.windowTitle None

    /// Sets the dirty marker for unsaved in-memory ARC mutations.
    member this.RefreshHasUnsavedArcChangesFlag() =
        // Use this value to only send updates to the renderer when the dirty state actually changes. This avoids redundant updates.
        if this.arc.IsSome then
            let hasNewChanges = this.arc.Value.hasInMemoryChanges ()
            let valueIsChanging = this.hasUnsavedArcChanges <> hasNewChanges
            this.hasUnsavedArcChanges <- hasNewChanges

            if valueIsChanging then
                sendArcHasUnsavedChangesUpdate hasNewChanges this.window
