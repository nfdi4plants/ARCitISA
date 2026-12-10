namespace Main.Services.FileWatcher

open System.Collections.Generic
open Fable.Core
open Fable.Electron.Main
open Main
open Main.Bindings
open Main.Bindings.Filesystem
open Main.Helper.ArcErrors
open Main.Helper.WindowLog
open Main.Services.VaultContext
open Main.Services.LargeObjects
open Main.Services.FileTree
open Main.Services.Sync
open Main.Services.FileWatcher.FileWatcherConfig
open Main.Services.FileWatcher.FileWatcherContracts
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.IPCTypes
open Arcitisa.Electron.Shared.IPCTypes.MainToRendererIpc

/// Owns the permanent structural file watcher of one vault and all of its state, including the restart backoff and
/// the events buffered while an ARC opens. The constructor only stores its arguments.
type FileWatcherService
    (
        window: BrowserWindow,
        vault: VaultContext,
        sync: SyncService,
        fileTree: FileTreeService,
        largeObjects: LargeObjectsService,
        context: FileWatcherContext
    ) =

    /// A restarted watcher that stays error-free this long starts its backoff over.
    static let stableAfterMs = 60000

    /// Closes a retired watcher. A close error changes nothing at that point, so the helper drops it.
    static let closeIgnoringErrorsAsync (retired: Chokidar.IWatcher) = promise {
        try
            do! retired.close ()
        with _ ->
            ()
    }

    let mutable stateValue = FileWatcherState.Stopped
    let mutable watcher: Chokidar.IWatcher option = None
    let mutable restartAttempt = 0

    member internal _.Watcher = watcher

    /// What the watcher is doing. Unavailable is the "file watching unavailable" state.
    member internal this.State
        with get () = stateValue
        and set (value: FileWatcherState) =
            if value <> stateValue then
                stateValue <- value

                WindowSend.send<IFileTreeRendererApi>
                    window
                    (fun api -> api.fileWatcherStateChanged (fileWatcherStateToDto value))

    /// Identifies the current watcher instance. Listeners capture it and drop events once it has changed.
    member val private WatcherToken: int = 0 with get, set
    /// Events that arrive while the ARC is initializing. They run after the initial tree snapshot is installed.
    member val internal BufferedEvents: ResizeArray<unit -> unit> = ResizeArray() with get
    /// True from the end of initialization until the buffered events are flushed. Events keep buffering meanwhile.
    member val internal IsFlushingBufferedEvents: bool = false with get, set
    /// Settles the start that still waits for the watcher to become ready. Stop calls it.
    member val private PendingStart: (FileWatcherStartOutcome -> unit) option = None with get, set
    /// Permission errors already logged, as code and path. A repeated error stays quiet.
    member val internal ReportedPermissionErrors: HashSet<string> = HashSet() with get
    member val internal ReadinessTimeoutMs: int = 10000 with get, set
    member val internal RestartBackoffMs: int[] = [| 1000; 5000; 30000 |] with get, set
    member internal _.RestartAttempt = restartAttempt
    member val internal RestartTimeout: int option = None with get, set
    member val private StableTimeout: int option = None with get, set

    /// Creates the file watcher. Tests replace it to observe or fake the watcher.
    member val internal WatcherFactory: (string -> bool option -> Chokidar.IWatcher) =
        createFileWatcherWith defaultFileWatcherTuning with get, set

    member val internal ReloadArcTimeout: int option = None with get, set
    member val internal PendingEvents: ResizeArray<FileWatcherEvent> = ResizeArray() with get

    /// Runs the buffered events in order and lets later events through.
    member internal this.FlushBufferedEvents() =
        let bufferedEvents = this.BufferedEvents.ToArray()
        this.BufferedEvents.Clear()
        this.IsFlushingBufferedEvents <- false
        bufferedEvents |> Array.iter (fun applyEvent -> applyEvent ())

    /// Marks the directories of a watcher batch dirty and reconciles them in one writer job.
    /// A pending-state reset after the call drops the job, so an update queued before it cannot publish the old root.
    member internal this.ApplyWatcherFileTreeEvents(events: FileWatcherEvent list) =
        let capturedRootToken = vault.GetRootToken()
        let caseInsensitive = vault.GetCaseInsensitive()

        let dirtyDirectories =
            WatcherHelpers.dirtyDirectoriesOfEvents caseInsensitive events

        let changedFiles =
            events
            |> List.filter (fun event -> WatcherHelpers.eventNameEquals Chokidar.Events.Change event.EventName)
            |> List.map _.AbsolutePath

        // A changed .gitattributes can change which files are LFS pointers.
        let gitAttributesKey = PathKey.ofPath caseInsensitive ".gitattributes"

        if
            events
            |> List.exists (fun event -> PathKey.ofPath caseInsensitive event.RelativePath = gitAttributesKey)
        then
            largeObjects.InvalidateIndex()

        promise {
            do! fileTree.EnqueueDirectoriesReconcileIfCurrent(capturedRootToken, dirtyDirectories)

            if capturedRootToken = vault.GetRootToken() then
                do! fileTree.PublishFileContentChanges changedFiles
        }

    /// An event only starts a quiet timer. The sync decides what changed by comparing the files with the known versions.
    member internal this.FileEventController(reportLoading: bool -> unit) =
        let isLoading = ref false
        let runningFlushes = ref 0

        let finishFlush () =
            runningFlushes.Value <- runningFlushes.Value - 1

            if
                runningFlushes.Value = 0
                && this.ReloadArcTimeout.IsNone
                && this.PendingEvents.Count = 0
            then
                isLoading.Value <- false
                reportLoading false

        let flush () =
            this.ReloadArcTimeout <- None
            let capturedRootToken = vault.GetRootToken()
            let events = this.PendingEvents |> Seq.toList
            this.PendingEvents.Clear()
            runningFlushes.Value <- runningFlushes.Value + 1

            promise {
                try
                    arcitisalogfn window.id "Scheduled ARC sync triggered by file watcher."
                    // Resolves at once while a write runs, so the tree is published immediately then.
                    do! sync.RequestSync true

                    // A tree update is renderer-visible and can trigger an immediate openFile call.
                    // After a sync that call reads the state the tree shows. During a write it reads the
                    // disk fallback of openFile, which is better than a tree that hides external changes
                    // for the whole write. A batch from before a root change carries paths of the old root.
                    if capturedRootToken = vault.GetRootToken() then
                        do! this.ApplyWatcherFileTreeEvents(events)
                with ex ->
                    arcitisalogfn window.id "Scheduled ARC sync failed: %s" ex.Message

                finishFlush ()
            }
            |> Promise.start

        fun (eventName: string) (path: string) ->
            arcitisalogfn window.id "File change detected: %s on %s" eventName path

            vault.GetPath()
            |> Option.iter (fun rootPath ->
                this.PendingEvents.Add(WatcherHelpers.buildWatcherEvent rootPath eventName path)
            )

            this.ReloadArcTimeout |> Option.iter JS.clearTimeout

            if not isLoading.Value then
                isLoading.Value <- true
                reportLoading true

            this.ReloadArcTimeout <- Some(JS.setTimeout flush 500)

    /// Starts the watcher and resolves when chokidar reports ready, or after ReadinessTimeoutMs.
    /// It never raises. A failed start closes the watcher and leaves the vault degraded, so a readable ARC still opens.
    member internal this.StartAsync(?usePolling: bool) : JS.Promise<FileWatcherStartOutcome> =
        match this.Watcher, vault.GetPath() with
        | Some _, _ -> Promise.lift FileWatcherStartOutcome.Ready
        | None, None -> Promise.lift (FileWatcherStartOutcome.Failed(arcNotOpenError ()))
        // A rename or restart that outlives its window or a close must not leave a watcher behind.
        | None, Some _ when window.isDestroyed () || context.IsCloseApproved() ->
            Promise.lift FileWatcherStartOutcome.Stopped
        | None, Some arcPath ->
            let previousState = this.State
            this.WatcherToken <- this.WatcherToken + 1
            let watcherToken = this.WatcherToken
            let isRetired = ref false

            let isCurrent () =
                this.WatcherToken = watcherToken && not isRetired.Value

            let startedWatcher: Chokidar.IWatcher option ref = ref None
            this.State <- FileWatcherState.Starting

            let startup =
                try
                    let createdWatcher = this.WatcherFactory arcPath usePolling
                    startedWatcher.Value <- Some createdWatcher
                    watcher <- Some createdWatcher
                    let sendWatcherMessage = WindowSend.sender<IArcFileWatcherApi> window

                    let handler =
                        this.FileEventController(fun isLoading ->
                            sendWatcherMessage (fun api -> api.IsLoadingChanges isLoading)
                        )

                    createdWatcher.on (
                        Chokidar.Events.All,
                        fun (eventName: string) (changedPath: string) ->
                            if isCurrent () then
                                if vault.IsInitializingArc() || this.IsFlushingBufferedEvents then
                                    this.BufferedEvents.Add(fun () ->
                                        if isCurrent () then
                                            handler eventName changedPath
                                    )
                                else
                                    handler eventName changedPath
                    )
                    |> ignore

                    JS.Constructors.Promise.Create(fun resolve _ ->
                        let settled = ref false
                        let timeoutId: int option ref = ref None

                        let finish (outcome: FileWatcherStartOutcome) =
                            if not settled.Value then
                                settled.Value <- true
                                this.PendingStart <- None
                                timeoutId.Value |> Option.iter JS.clearTimeout

                                match outcome with
                                | FileWatcherStartOutcome.Ready -> ()
                                | _ -> isRetired.Value <- true

                                resolve outcome

                        timeoutId.Value <-
                            Some(
                                JS.setTimeout
                                    (fun () -> finish FileWatcherStartOutcome.TimedOut)
                                    this.ReadinessTimeoutMs
                            )

                        this.PendingStart <- Some finish

                        createdWatcher.on (Chokidar.Events.Ready, (fun () -> finish FileWatcherStartOutcome.Ready))
                        |> ignore

                        createdWatcher.on (
                            Chokidar.Events.Error,
                            fun (error: exn) ->
                                if isCurrent () then
                                    if settled.Value then
                                        match tryGetNodeErrorCode error with
                                        | Some code when code = "EPERM" || code = "EACCES" ->
                                            this.ReportPermissionError(code, error)
                                        | _ -> this.OnWatcherError(watcherToken, error)
                                    else
                                        finish (FileWatcherStartOutcome.Failed error)
                        )
                        |> ignore
                    )
                with startError ->
                    isRetired.Value <- true
                    Promise.lift (FileWatcherStartOutcome.Failed startError)

            promise {
                let! outcome = startup
                let mutable result = outcome

                match outcome with
                | FileWatcherStartOutcome.Ready ->
                    if this.WatcherToken = watcherToken then
                        this.State <- FileWatcherState.Running
                        this.ArmStableReset watcherToken
                    else
                        result <- FileWatcherStartOutcome.Stopped
                | FileWatcherStartOutcome.Stopped -> ()
                | failure ->
                    let reason =
                        match failure with
                        | FileWatcherStartOutcome.Failed error -> error.Message
                        | _ -> $"The watcher was not ready after {this.ReadinessTimeoutMs} ms."

                    match startedWatcher.Value with
                    | Some notReadyWatcher -> do! closeIgnoringErrorsAsync notReadyWatcher
                    | None -> ()

                    // A stop that ran in the meantime owns the state.
                    if this.WatcherToken <> watcherToken then
                        result <- FileWatcherStartOutcome.Stopped
                    else
                        this.WatcherToken <- watcherToken + 1
                        watcher <- None
                        this.BufferedEvents.Clear()

                        match previousState with
                        | FileWatcherState.Unavailable _ -> this.State <- previousState
                        | _ ->
                            arcitisalogfn window.id "Structural file watcher did not start: %s" reason
                            this.State <- FileWatcherState.Degraded reason

                return result
            }

    /// Logs a per-path permission error once. The watcher keeps running because the other paths still work.
    member private this.ReportPermissionError(code: string, error: exn) =
        let key = code + "|" + (tryGetNodeErrorPath error |> Option.defaultValue "")

        if this.ReportedPermissionErrors.Add key then
            arcitisalogfn window.id "Structural file watcher cannot read a path (%s): %s" code error.Message

    member internal this.CancelRestart() =
        this.RestartTimeout |> Option.iter JS.clearTimeout
        this.RestartTimeout <- None
        this.StableTimeout |> Option.iter JS.clearTimeout
        this.StableTimeout <- None

    member private this.ArmStableReset(watcherToken: int) =
        this.StableTimeout |> Option.iter JS.clearTimeout

        this.StableTimeout <-
            Some(
                JS.setTimeout
                    (fun () ->
                        this.StableTimeout <- None

                        if this.WatcherToken = watcherToken then
                            restartAttempt <- 0
                    )
                    stableAfterMs
            )

    /// Retires the failing watcher and restarts it after the next backoff step. A watcher error that follows an
    /// earlier ready signal arrives here.
    member private this.OnWatcherError(watcherToken: int, error: exn) =
        if this.WatcherToken = watcherToken then
            arcitisalogfn window.id "Structural file watcher error: %s" error.Message
            this.WatcherToken <- watcherToken + 1
            this.CancelRestart()
            let failedWatcher = this.Watcher
            watcher <- None
            this.State <- FileWatcherState.Degraded error.Message

            failedWatcher
            |> Option.iter (fun closingWatcher -> closeIgnoringErrorsAsync closingWatcher |> Promise.start)

            this.ScheduleRestart(Some error)

    /// Waits 1 s, 5 s and 30 s between restarts, then repeats the last wait. A watch or descriptor limit
    /// (ENOSPC, EMFILE) ends the restarts after the last step.
    member internal this.ScheduleRestart(error: exn option) =
        let steps = this.RestartBackoffMs
        let attempt = restartAttempt

        let isResourceLimit =
            error
            |> Option.bind tryGetNodeErrorCode
            |> Option.exists (fun code -> code = "ENOSPC" || code = "EMFILE")

        let isStopped =
            (vault.GetPath()).IsNone
            || window.isDestroyed ()
            || this.State = FileWatcherState.Stopped

        if isStopped || this.RestartTimeout.IsSome then
            ()
        elif isResourceLimit && attempt >= steps.Length then
            let reason = error |> Option.map (fun e -> e.Message) |> Option.defaultValue ""

            match this.State with
            | FileWatcherState.Unavailable _ -> ()
            | _ ->
                arcitisalogfn
                    window.id
                    "File watching is unavailable (%s). On Linux, raise fs.inotify.max_user_watches. On macOS, raise the open file limit."
                    reason

            this.State <- FileWatcherState.Unavailable reason
        else
            restartAttempt <- attempt + 1
            let scheduledWatcherToken = this.WatcherToken

            this.RestartTimeout <-
                Some(
                    JS.setTimeout
                        (fun () ->
                            this.RestartTimeout <- None

                            if this.WatcherToken <> scheduledWatcherToken then
                                ()
                            elif vault.IsInitializingArc() then
                                // The initial snapshot is not installed yet. Wait the same step again.
                                restartAttempt <- attempt
                                this.ScheduleRestart(error)
                            else
                                this.RunRestart()
                        )
                        steps.[min attempt (steps.Length - 1)]
                )

    /// One restart attempt: starts the watcher, resyncs on Ready and schedules the next attempt on a timeout or failure.
    /// The backoff timer and a root rename that took over a pending restart both run it.
    member internal this.RunRestart() : unit =
        promise {
            if this.Watcher.IsNone && (vault.GetPath()).IsSome && not (window.isDestroyed ()) then
                match! this.StartAsync() with
                | FileWatcherStartOutcome.Ready -> do! this.EnqueueWatcherResync()
                | FileWatcherStartOutcome.TimedOut -> this.ScheduleRestart(None)
                | FileWatcherStartOutcome.Failed startError -> this.ScheduleRestart(Some startError)
                | FileWatcherStartOutcome.Stopped -> ()
        }
        |> Promise.catch (fun restartError ->
            arcitisalogfn window.id "Unable to restart the structural file watcher: %s" restartError.Message
        )
        |> Promise.start

    /// Catches up on changes that the watcher missed while it was down. The files are compared with the known
    /// versions and the loaded directories of the file tree are revalidated.
    member private this.EnqueueWatcherResync() : JS.Promise<unit> = promise {
        match vault.GetPath() with
        | Some _ ->
            do! sync.RequestSync true
            do! fileTree.EnqueueRevalidateLoaded()
        | None -> ()
    }

    /// True when the window gaining focus should try to bring a missing watcher back.
    member this.CanRestartOnFocus =
        this.Watcher.IsNone
        && this.RestartTimeout.IsNone
        && context.LifecycleAllowsFocusRestart()

    member this.RestartOnFocus() = promise {
        if this.CanRestartOnFocus then
            restartAttempt <- 0

            match! this.StartAsync() with
            | FileWatcherStartOutcome.Ready -> do! this.EnqueueWatcherResync()
            | _ -> ()
    }

    member this.ClearPendingState() =
        context.AdvanceRootToken()
        this.ReloadArcTimeout |> Option.iter JS.clearTimeout
        this.ReloadArcTimeout <- None
        this.PendingEvents.Clear()

    member this.Stop() = promise {
        // Retire the instance first, so events that arrive while it closes are dropped.
        this.WatcherToken <- this.WatcherToken + 1
        this.CancelRestart()
        restartAttempt <- 0
        this.BufferedEvents.Clear()
        this.IsFlushingBufferedEvents <- false

        // A start that still waits for the ready signal settles now, so its caller does not wait for the timeout.
        this.PendingStart
        |> Option.iter (fun settle -> settle FileWatcherStartOutcome.Stopped)

        this.PendingStart <- None
        let stoppedWatcher = this.Watcher
        watcher <- None
        this.State <- FileWatcherState.Stopped

        match stoppedWatcher with
        | None -> ()
        | Some closingWatcher -> do! closeIgnoringErrorsAsync closingWatcher

        this.ClearPendingState()
    }
