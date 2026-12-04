namespace Main.Services.FileWatcher

open System.Collections.Generic
open Fable.Core
open Fable.Electron.Main
open Main
open Main.Bindings
open Main.Bindings.Filesystem
open Main.Helper.ArcErrors
open Main.Helper.WindowLog
open Main.Services.FileWatcher.FileWatcherConfig
open Main.Services.FileWatcher.FileWatcherContracts
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.IPCTypes
open Arcitisa.Electron.Shared.IPCTypes.MainToRendererIpc

/// Owns the permanent structural file watcher of one vault and all of its state, including the restart backoff and
/// the events buffered while an ARC opens. The vault state comes in through the context. The constructor only stores
/// the window and the context.
type FileWatcherService(window: BrowserWindow, context: FileWatcherContext) =

    let mutable fileWatcherStateValue = FileWatcherState.Stopped

    member val Watcher: Chokidar.IWatcher option = None with get, set

    /// What the watcher is doing. Unavailable is the "file watching unavailable" state.
    member this.FileWatcherState
        with get () = fileWatcherStateValue
        and set (value: FileWatcherState) =
            if value <> fileWatcherStateValue then
                fileWatcherStateValue <- value

                if not (window.isDestroyed ()) then
                    WindowSend.send<IFileTreeRendererApi>
                        window
                        (fun api -> api.fileWatcherStateChanged (fileWatcherStateToDto value))

    /// Identifies the current watcher instance. Listeners capture it and drop events once it has changed.
    member val private FileWatcherToken: int = 0 with get, set
    /// Events that arrive while the ARC is initializing. They run after the initial tree snapshot is installed.
    member val internal BufferedFileWatcherEvents: ResizeArray<unit -> unit> = ResizeArray() with get
    /// True from the end of initialization until the buffered events are flushed. Events keep buffering meanwhile.
    member val private IsFlushingBufferedFileWatcherEvents: bool = false with get, set
    /// Settles the start that still waits for the watcher to become ready. StopFileWatcher calls it.
    member val private PendingFileWatcherStart: (FileWatcherStartOutcome -> unit) option = None with get, set
    /// Permission errors already logged, as code and path. A repeated error stays quiet.
    member val internal ReportedFileWatcherPermissionErrors: HashSet<string> = HashSet() with get
    member val internal FileWatcherReadinessTimeoutMs: int = 10000 with get, set
    member val internal FileWatcherRestartBackoffMs: int[] = [| 1000; 5000; 30000 |] with get, set
    /// A restarted watcher that stays error-free this long starts its backoff over.
    member val private FileWatcherStableAfterMs: int = 60000 with get, set
    member val internal FileWatcherRestartAttempt: int = 0 with get, set
    member val internal FileWatcherRestartTimeout: int option = None with get, set
    member val private FileWatcherStableTimeout: int option = None with get, set

    /// Creates the file watcher. Tests replace it to observe or fake the watcher.
    member val internal FileWatcherFactory: (string -> bool option -> Chokidar.IWatcher) =
        (fun path usePolling -> createFileWatcher path usePolling) with get, set

    member val FileWatcherReloadArcTimeout: int option = None with get, set
    member val FileWatcherPendingEvents: ResizeArray<ArcVaultFileSystemEvent> = ResizeArray() with get

    /// From here on, events keep buffering until FlushBufferedEvents runs, also after the initialization ended.
    member internal this.BeginBufferedEventFlush() =
        this.IsFlushingBufferedFileWatcherEvents <- true

    /// Runs the buffered events in order and lets later events through.
    member internal this.FlushBufferedEvents() =
        let bufferedEvents = this.BufferedFileWatcherEvents.ToArray()
        this.BufferedFileWatcherEvents.Clear()
        this.IsFlushingBufferedFileWatcherEvents <- false
        bufferedEvents |> Array.iter (fun applyEvent -> applyEvent ())

    /// Marks the directories of a watcher batch dirty and reconciles them in one writer job.
    /// A pending-state reset after the call drops the job, so an update queued before it cannot publish the old root.
    member internal this.ApplyWatcherFileTreeEvents(events: ArcVaultFileSystemEvent list) =
        let capturedRootToken = context.GetRootToken()

        let dirtyDirectories =
            WatcherHelpers.dirtyDirectoriesOfEvents (context.GetCaseInsensitive()) events

        // A changed .gitattributes can change which files are LFS pointers.
        let gitAttributesKey =
            PathKey.ofPath (context.GetCaseInsensitive()) ".gitattributes"

        if
            events
            |> List.exists (fun event ->
                PathKey.ofPath (context.GetCaseInsensitive()) event.RelativePath = gitAttributesKey
            )
        then
            context.InvalidateLargeObjectIndex()

        promise {
            do! context.ReconcileDirectoriesIfCurrent capturedRootToken dirtyDirectories

            if capturedRootToken = context.GetRootToken() then
                do! context.PublishFileContentChanges events
        }

    /// An event only starts a quiet timer. The sync decides what changed by comparing the files with the known versions.
    member internal this.FileEventController(reportLoading: bool -> unit) =
        let isLoading = ref false
        let runningFlushes = ref 0

        let finishFlush () =
            runningFlushes.Value <- runningFlushes.Value - 1

            if
                runningFlushes.Value = 0
                && this.FileWatcherReloadArcTimeout.IsNone
                && this.FileWatcherPendingEvents.Count = 0
            then
                isLoading.Value <- false
                reportLoading false

        let flush () =
            this.FileWatcherReloadArcTimeout <- None
            let capturedRootToken = context.GetRootToken()
            let events = this.FileWatcherPendingEvents |> Seq.toList
            this.FileWatcherPendingEvents.Clear()
            runningFlushes.Value <- runningFlushes.Value + 1

            promise {
                try
                    arcitisalogfn window.id "Scheduled ARC sync triggered by file watcher."
                    // Resolves at once while a write runs, so the tree is published immediately then.
                    do! context.RequestSync true

                    // A tree update is renderer-visible and can trigger an immediate openFile call.
                    // After a sync that call reads the state the tree shows. During a write it reads the
                    // disk fallback of openFile, which is better than a tree that hides external changes
                    // for the whole write. A batch from before a root change carries paths of the old root.
                    if capturedRootToken = context.GetRootToken() then
                        do! this.ApplyWatcherFileTreeEvents(events)
                with ex ->
                    arcitisalogfn window.id "Scheduled ARC sync failed: %s" ex.Message

                finishFlush ()
            }
            |> Promise.start

        fun (eventName: string) (path: string) ->
            arcitisalogfn window.id "File change detected: %s on %s" eventName path

            context.GetPath()
            |> Option.iter (fun rootPath ->
                this.FileWatcherPendingEvents.Add(WatcherHelpers.buildWatcherEvent rootPath eventName path)
            )

            this.FileWatcherReloadArcTimeout |> Option.iter Fable.Core.JS.clearTimeout
            this.FileWatcherReloadArcTimeout <- None

            if not isLoading.Value then
                isLoading.Value <- true
                reportLoading true

            this.FileWatcherReloadArcTimeout <- Some(Fable.Core.JS.setTimeout flush 500)

    /// Starts the watcher and resolves when chokidar reports ready, or after FileWatcherReadinessTimeoutMs.
    /// It never raises. A failed start closes the watcher and leaves the vault degraded, so a readable ARC still opens.
    member internal this.StartFileWatcherAsync(?usePolling: bool) : Fable.Core.JS.Promise<FileWatcherStartOutcome> =
        match this.Watcher, context.GetPath() with
        | Some _, _ -> Fable.Core.JS.Constructors.Promise.resolve FileWatcherStartOutcome.Ready
        | None, None -> Fable.Core.JS.Constructors.Promise.resolve (FileWatcherStartOutcome.Failed(arcNotOpenError ()))
        // A rename or restart that outlives its window or a close must not leave a watcher behind.
        | None, Some _ when window.isDestroyed () || context.IsCloseApproved() ->
            Fable.Core.JS.Constructors.Promise.resolve FileWatcherStartOutcome.Stopped
        | None, Some arcPath ->
            let previousState = this.FileWatcherState
            this.FileWatcherToken <- this.FileWatcherToken + 1
            let token = this.FileWatcherToken
            let isRetired = ref false

            let isCurrent () =
                this.FileWatcherToken = token && not isRetired.Value

            let startedWatcher: Chokidar.IWatcher option ref = ref None
            this.FileWatcherState <- FileWatcherState.Starting

            let startup =
                try
                    let watcher = this.FileWatcherFactory arcPath usePolling
                    startedWatcher.Value <- Some watcher
                    this.Watcher <- Some watcher
                    let sendWatcherMessage = WindowSend.sender<IArcFileWatcherApi> window

                    let handler =
                        this.FileEventController(fun isLoading ->
                            sendWatcherMessage (fun api -> api.IsLoadingChanges isLoading)
                        )

                    watcher.on (
                        Chokidar.Events.All,
                        fun (eventName: string) (changedPath: string) ->
                            if isCurrent () then
                                if context.IsInitializingArc() || this.IsFlushingBufferedFileWatcherEvents then
                                    this.BufferedFileWatcherEvents.Add(fun () ->
                                        if isCurrent () then
                                            handler eventName changedPath
                                    )
                                else
                                    handler eventName changedPath
                    )
                    |> ignore

                    Fable.Core.JS.Constructors.Promise.Create(fun resolve _ ->
                        let settled = ref false
                        let timeoutId: int option ref = ref None

                        let finish (outcome: FileWatcherStartOutcome) =
                            if not settled.Value then
                                settled.Value <- true
                                this.PendingFileWatcherStart <- None
                                timeoutId.Value |> Option.iter Fable.Core.JS.clearTimeout

                                match outcome with
                                | FileWatcherStartOutcome.Ready -> ()
                                | _ -> isRetired.Value <- true

                                resolve outcome

                        timeoutId.Value <-
                            Some(
                                Fable.Core.JS.setTimeout
                                    (fun () -> finish FileWatcherStartOutcome.TimedOut)
                                    this.FileWatcherReadinessTimeoutMs
                            )

                        this.PendingFileWatcherStart <- Some finish

                        watcher.on (Chokidar.Events.Ready, (fun () -> finish FileWatcherStartOutcome.Ready))
                        |> ignore

                        watcher.on (
                            Chokidar.Events.Error,
                            fun (error: exn) ->
                                if isCurrent () then
                                    if settled.Value then
                                        match tryGetNodeErrorCode error with
                                        | Some code when code = "EPERM" || code = "EACCES" ->
                                            this.ReportFileWatcherPermissionError(code, error)
                                        | _ -> this.OnFileWatcherError(token, error)
                                    else
                                        finish (FileWatcherStartOutcome.Failed error)
                        )
                        |> ignore
                    )
                with startError ->
                    isRetired.Value <- true
                    Fable.Core.JS.Constructors.Promise.resolve (FileWatcherStartOutcome.Failed startError)

            promise {
                let! outcome = startup
                let mutable result = outcome

                match outcome with
                | FileWatcherStartOutcome.Ready ->
                    if this.FileWatcherToken = token then
                        this.FileWatcherState <- FileWatcherState.Running
                        this.ArmFileWatcherStableReset token
                    else
                        result <- FileWatcherStartOutcome.Stopped
                | FileWatcherStartOutcome.Stopped -> ()
                | failure ->
                    let reason =
                        match failure with
                        | FileWatcherStartOutcome.Failed error -> error.Message
                        | _ -> $"The watcher was not ready after {this.FileWatcherReadinessTimeoutMs} ms."

                    match startedWatcher.Value with
                    | Some watcher ->
                        try
                            do! watcher.close ()
                        with _ ->
                            ()
                    | None -> ()

                    // A stop that ran in the meantime owns the state.
                    if this.FileWatcherToken <> token then
                        result <- FileWatcherStartOutcome.Stopped

                    if this.FileWatcherToken = token then
                        this.FileWatcherToken <- token + 1
                        this.Watcher <- None
                        this.BufferedFileWatcherEvents.Clear()

                        match previousState with
                        | FileWatcherState.Unavailable _ -> this.FileWatcherState <- previousState
                        | _ ->
                            arcitisalogfn window.id "Structural file watcher did not start: %s" reason
                            this.FileWatcherState <- FileWatcherState.Degraded reason

                return result
            }

    /// Logs a per-path permission error once. The watcher keeps running because the other paths still work.
    member private this.ReportFileWatcherPermissionError(code: string, error: exn) =
        let key = code + "|" + (tryGetNodeErrorPath error |> Option.defaultValue "")

        if this.ReportedFileWatcherPermissionErrors.Add key then
            arcitisalogfn window.id "Structural file watcher cannot read a path (%s): %s" code error.Message

    member internal this.CancelFileWatcherRestart() =
        this.FileWatcherRestartTimeout |> Option.iter Fable.Core.JS.clearTimeout
        this.FileWatcherRestartTimeout <- None
        this.FileWatcherStableTimeout |> Option.iter Fable.Core.JS.clearTimeout
        this.FileWatcherStableTimeout <- None

    member private this.ArmFileWatcherStableReset(token: int) =
        this.FileWatcherStableTimeout |> Option.iter Fable.Core.JS.clearTimeout

        this.FileWatcherStableTimeout <-
            Some(
                Fable.Core.JS.setTimeout
                    (fun () ->
                        this.FileWatcherStableTimeout <- None

                        if this.FileWatcherToken = token then
                            this.FileWatcherRestartAttempt <- 0
                    )
                    this.FileWatcherStableAfterMs
            )

    /// Retires the failing watcher and restarts it after the next backoff step. A watcher error that follows an
    /// earlier ready signal arrives here.
    member private this.OnFileWatcherError(token: int, error: exn) =
        if this.FileWatcherToken = token then
            arcitisalogfn window.id "Structural file watcher error: %s" error.Message
            this.FileWatcherToken <- token + 1
            this.CancelFileWatcherRestart()
            let failedWatcher = this.Watcher
            this.Watcher <- None
            this.FileWatcherState <- FileWatcherState.Degraded error.Message

            failedWatcher
            |> Option.iter (fun watcher ->
                try
                    watcher.close () |> Promise.iter ignore
                with _ ->
                    ()
            )

            this.ScheduleFileWatcherRestart(Some error)

    /// Waits 1 s, 5 s and 30 s between restarts, then repeats the last wait. A watch or descriptor limit
    /// (ENOSPC, EMFILE) ends the restarts after the last step.
    member internal this.ScheduleFileWatcherRestart(error: exn option) =
        let steps = this.FileWatcherRestartBackoffMs
        let attempt = this.FileWatcherRestartAttempt

        let isResourceLimit =
            error
            |> Option.bind tryGetNodeErrorCode
            |> Option.exists (fun code -> code = "ENOSPC" || code = "EMFILE")

        let isStopped =
            (context.GetPath()).IsNone
            || window.isDestroyed ()
            || (
                match this.FileWatcherState with
                | FileWatcherState.Stopped -> true
                | _ -> false
            )

        if isStopped || this.FileWatcherRestartTimeout.IsSome then
            ()
        elif isResourceLimit && attempt >= steps.Length then
            let reason = error |> Option.map (fun e -> e.Message) |> Option.defaultValue ""

            match this.FileWatcherState with
            | FileWatcherState.Unavailable _ -> ()
            | _ ->
                arcitisalogfn
                    window.id
                    "File watching is unavailable (%s). On Linux, raise fs.inotify.max_user_watches. On macOS, raise the open file limit."
                    reason

            this.FileWatcherState <- FileWatcherState.Unavailable reason
        else
            this.FileWatcherRestartAttempt <- attempt + 1
            let scheduledToken = this.FileWatcherToken

            this.FileWatcherRestartTimeout <-
                Some(
                    Fable.Core.JS.setTimeout
                        (fun () ->
                            this.FileWatcherRestartTimeout <- None

                            if this.FileWatcherToken <> scheduledToken then
                                ()
                            elif context.IsInitializingArc() then
                                // The initial snapshot is not installed yet. Wait the same step again.
                                this.FileWatcherRestartAttempt <- attempt
                                this.ScheduleFileWatcherRestart(error)
                            else
                                this.RunFileWatcherRestart()
                        )
                        steps.[min attempt (steps.Length - 1)]
                )

    /// One restart attempt: starts the watcher, resyncs on Ready and schedules the next attempt on a timeout or failure.
    /// The backoff timer and a root rename that took over a pending restart both run it.
    member internal this.RunFileWatcherRestart() : unit =
        promise {
            if this.Watcher.IsNone && (context.GetPath()).IsSome && not (window.isDestroyed ()) then
                match! this.StartFileWatcherAsync() with
                | FileWatcherStartOutcome.Ready -> do! this.EnqueueWatcherResync()
                | FileWatcherStartOutcome.TimedOut -> this.ScheduleFileWatcherRestart(None)
                | FileWatcherStartOutcome.Failed startError -> this.ScheduleFileWatcherRestart(Some startError)
                | FileWatcherStartOutcome.Stopped -> ()
        }
        |> Promise.catch (fun restartError ->
            arcitisalogfn window.id "Unable to restart the structural file watcher: %s" restartError.Message
        )
        |> Promise.start

    /// Catches up on changes that the watcher missed while it was down. The files are compared with the known
    /// versions and the loaded directories of the file tree are revalidated.
    member private this.EnqueueWatcherResync() : Fable.Core.JS.Promise<unit> = promise {
        match context.GetPath() with
        | Some _ ->
            do! context.RequestSync true
            do! context.RevalidateLoadedDirectories()
        | None -> ()
    }

    /// True when the window gaining focus should try to bring a missing watcher back.
    member this.CanRestartFileWatcherOnFocus =
        (context.GetPath()).IsSome
        && this.Watcher.IsNone
        && this.FileWatcherRestartTimeout.IsNone
        && not (context.IsInitializingArc())
        && context.LifecycleAllowsFocusRestart()
        && not (context.IsCloseApproved())
        && not (window.isDestroyed ())

    member this.RestartFileWatcherOnFocus() = promise {
        if this.CanRestartFileWatcherOnFocus then
            this.FileWatcherRestartAttempt <- 0

            match! this.StartFileWatcherAsync() with
            | FileWatcherStartOutcome.Ready -> do! this.EnqueueWatcherResync()
            | _ -> ()
    }

    member this.ClearPendingFileWatcherState() =
        context.AdvanceRootToken()
        this.FileWatcherReloadArcTimeout |> Option.iter Fable.Core.JS.clearTimeout
        this.FileWatcherReloadArcTimeout <- None
        this.FileWatcherPendingEvents.Clear()

    member this.StopFileWatcher() = promise {
        // Retire the instance first, so events that arrive while it closes are dropped.
        this.FileWatcherToken <- this.FileWatcherToken + 1
        this.CancelFileWatcherRestart()
        this.FileWatcherRestartAttempt <- 0
        this.BufferedFileWatcherEvents.Clear()
        this.IsFlushingBufferedFileWatcherEvents <- false

        // A start that still waits for the ready signal settles now, so its caller does not wait for the timeout.
        this.PendingFileWatcherStart
        |> Option.iter (fun settle -> settle FileWatcherStartOutcome.Stopped)

        this.PendingFileWatcherStart <- None
        let stoppedWatcher = this.Watcher
        this.Watcher <- None
        this.FileWatcherState <- FileWatcherState.Stopped

        match stoppedWatcher with
        | None -> ()
        | Some watcher ->
            try
                do! watcher.close ()
            with _ ->
                ()

        this.ClearPendingFileWatcherState()
    }
