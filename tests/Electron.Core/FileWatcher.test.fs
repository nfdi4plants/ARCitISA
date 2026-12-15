module ElectronCore.FileWatcherTests

open System.Collections.Generic
open ARCtrl
open Fable.Core
open Main.ArcVault
open Main.ArcVaultState
open Main.Services.FileWatcher
open Main.Services.FileWatcher.FileWatcherConfig
open Main.Bindings
open Main.Bindings.Filesystem
open Main.Bindings.Path
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.FileIOTypes
open Vitest

/// A chokidar stand-in that tests drive by hand.
[<Emit("(() => { const handlers = {}; const w = { closed: false, on(e, cb) { (handlers[e] = handlers[e] || []).push(cb); return w; }, emit(e, ...a) { for (const cb of handlers[e] || []) cb(...a); }, close() { w.closed = true; return Promise.resolve(); }, add() { return w; }, unwatch() { return w; }, getWatched() { return {}; } }; return w; })()")>]
let private createFakeWatcher () : obj = jsNative

[<Emit("$0.emit($1)")>]
let private emitSignal (fake: obj) (eventName: string) : unit = jsNative

[<Emit("$0.emit('all', $1, $2)")>]
let private emitFileEvent (fake: obj) (eventName: string) (path: string) : unit = jsNative

[<Emit("$0.emit('error', Object.assign(new Error($1), { code: $2 }))")>]
let private emitError (fake: obj) (message: string) (code: string) : unit = jsNative

[<Emit("$0.emit('error', Object.assign(new Error($1), { code: $2, path: $3 }))")>]
let private emitErrorAt (fake: obj) (message: string) (code: string) (path: string) : unit = jsNative

[<Emit("$0.closed")>]
let private isClosed (fake: obj) : bool = jsNative

/// Makes the fake's close fail the way a watcher can fail while it shuts down.
[<Emit("$0.close = () => { $0.closed = true; return Promise.reject(new Error($1)); }")>]
let private failCloseWith (fake: obj) (message: string) : unit = jsNative

/// Returns a factory that hands out the fake and reports it ready a moment later, after the start has attached its listeners.
let private readyShortlyFactory (fake: obj) =
    fun (_: string) (_: bool option) ->
        JS.setTimeout (fun () -> emitSignal fake "ready") 1 |> ignore
        unbox<Chokidar.IWatcher> fake

let private withTempArc =
    TestHelpers.withTempArcWith "arcitisa-structural-watcher-" "StructuralWatcherArc"

let private seedEntities (arc: ARC) =
    arc.AddStudy(ArcStudy("S1", title = "Old title"))
    arc.AddAssay(ArcAssay("A1"))

let private newVault (arcPath: string) =
    let vault = ArcVault(TestHelpers.testWindow ())
    vault.path <- Some arcPath
    vault

let private waitUntil (what: string) (timeoutMs: int) (condition: unit -> bool) = promise {
    let mutable waited = 0

    while not (condition ()) && waited < timeoutMs do
        do! Promise.sleep 20
        waited <- waited + 20

    if not (condition ()) then
        failwith $"Timed out after {timeoutMs} ms waiting for {what}."
}

/// No reload timer is armed and nothing is queued.
let private isWatcherQuiet (vault: ArcVault) =
    vault.FileWatcher.ReloadArcTimeout.IsNone
    && vault.FileWatcher.PendingEvents.Count = 0

let private isUnavailable (state: FileWatcherState) =
    match state with
    | FileWatcherState.Unavailable _ -> true
    | _ -> false

let private fastTuning = {
    PollingIntervalMs = 50
    BinaryPollingIntervalMs = 50
    WriteStabilityMs = 50
    WritePollMs = 20
}

let private readyAsync (watcher: Chokidar.IWatcher) : JS.Promise<unit> =
    JS.Constructors.Promise.Create(fun resolve _ ->
        watcher.on (Chokidar.Events.Ready, (fun () -> resolve ())) |> ignore
    )

let private collectEvents (watcher: Chokidar.IWatcher) =
    let events = ResizeArray<string * string>()

    watcher.on (
        Chokidar.Events.All,
        fun (eventName: string) (path: string) -> events.Add((eventName, PathHelpers.normalizePath path))
    )
    |> ignore

    events

let private writePayloadFile (arcPath: string) (relativePath: string) (content: string) =
    let filePath = join [| arcPath; relativePath |]
    mkdirSync (dirname filePath) (MkdirOptions(recursive = true))
    writeFileSync filePath content TextEncoding.Utf8

let private structuralScopeCase (name: string) (usePolling: bool) =
    Vitest.test (
        $"the structural watcher ignores payload changes and reports entity file changes ({name})",
        fun () ->
            withTempArc
                seedEntities
                (fun arcPath -> promise {
                    for index in 1..20 do
                        writePayloadFile arcPath $"assays/A1/dataset/data{index}.txt" "payload"

                    writePayloadFile arcPath "studies/S1/resources/table.csv" "a,b"
                    writePayloadFile arcPath "extra/deep/file.txt" "deep"

                    let watcher = createFileWatcherWith fastTuning arcPath (Some usePolling)
                    let events = collectEvents watcher
                    do! readyAsync watcher

                    try
                        let watched = watcher.getWatched ()

                        // Chokidar keys the directories relative to the watch root with the native separator.
                        let watchedAt (relativePath: string) =
                            let children = watched.item (join (relativePath.Split('/')))
                            if isNull (box children) then None else Some children

                        Vitest.expect((watchedAt "assays/A1").IsSome).toBe true
                        Vitest.expect((watchedAt "assays/A1/dataset").IsNone).toBe true
                        Vitest.expect((watchedAt "studies/S1/resources").IsNone).toBe true

                        writePayloadFile arcPath "assays/A1/dataset/data1.txt" "changed"
                        writePayloadFile arcPath "assays/A1/dataset/added.txt" "new"
                        writePayloadFile arcPath "studies/S1/resources/table.csv" "c,d"
                        writePayloadFile arcPath "extra/deep/file.txt" "changed"
                        writePayloadFile arcPath "README.md" "readme"
                        writePayloadFile arcPath "assays/A1/.DS_Store" "junk"
                        do! Promise.sleep 1000

                        Vitest.expect(events.Count).toBe 0

                        writePayloadFile arcPath "assays/A1/isa.assay.xlsx" "changed"

                        do!
                            waitUntil
                                "the assay file event"
                                10000
                                (fun () ->
                                    events |> Seq.exists (fun (_, path) -> path.EndsWith "assays/A1/isa.assay.xlsx")
                                )

                        Vitest
                            .expect(
                                events
                                |> Seq.exists (fun (_, path) ->
                                    path.Contains "dataset" || path.Contains "resources" || path.Contains "README"
                                )
                            )
                            .toBe
                            false
                    finally
                        watcher.close () |> Promise.start
                })
    )

Vitest.describe (
    "Structural file watcher",
    fun () ->
        structuralScopeCase "native events" false
        structuralScopeCase "polling" true

        Vitest.test (
            "an atomic save of isa.study.xlsx produces one load",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let vault = newVault arcPath
                        vault.SetArc loadedArc
                        do! vault.FileTree.EnqueueScan()
                        do! TestHelpers.seedKnownDisk vault

                        // The batch has to re-add the entry, so the single reconcile job shows as one publish.
                        let root = Main.FileTreeCreator.normalizeRootPath arcPath

                        vault.FileTree.Writer.Tree.RemoveSubtree(root + "/studies/S1/isa.study.xlsx")
                        |> ignore

                        let publishCount = ref 0
                        vault.FileTree.Writer.Publish <- fun _ -> publishCount.Value <- publishCount.Value + 1

                        // A real atomic save writes new bytes, so the replacement comes from an edited copy of the ARC.
                        let alternatePath = join [| dirname arcPath; "alternate" |]
                        let! alternateArc = TestHelpers.loadArcAsync arcPath
                        alternateArc.GetStudy("S1").Title <- Some "Atomic save"
                        do! alternateArc.WriteAsync alternatePath

                        vault.FileWatcher.WatcherFactory <-
                            fun path polling -> createFileWatcherWith fastTuning path polling

                        let mergeCount = ref 0

                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path ->
                                mergeCount.Value <- mergeCount.Value + 1
                                realLoad path

                        let! outcome = vault.FileWatcher.StartAsync(false)

                        Vitest
                            .expect(
                                match outcome with
                                | FileWatcherStartOutcome.Ready -> true
                                | _ -> false
                            )
                            .toBe
                            true

                        let! settled = promise {
                            try
                                let studyPath = join [| arcPath; "studies/S1/isa.study.xlsx" |]
                                let replacementPath = studyPath + ".tmp"

                                do!
                                    copyFileAsync
                                        (join [| alternatePath; "studies/S1/isa.study.xlsx" |])
                                        replacementPath
                                        0

                                unlinkSync studyPath
                                renameSync replacementPath studyPath

                                do! waitUntil "the load" 10000 (fun () -> mergeCount.Value > 0)
                                do! waitUntil "the reload to settle" 10000 (fun () -> isWatcherQuiet vault)
                                do! Promise.sleep 700
                                return Ok mergeCount.Value
                            with error ->
                                return Error error
                        }

                        do! vault.FileWatcher.Stop()

                        match settled with
                        | Ok count -> Vitest.expect(count).toBe 1
                        | Error error -> raise error

                        Vitest.expect(publishCount.Value).toBe 1
                    })
        )

        Vitest.test (
            "an event during initialization is applied after the snapshot is installed",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let vault = newVault arcPath
                        vault.SetArc loadedArc
                        do! TestHelpers.seedKnownDisk vault
                        vault.isInitializingArc <- true
                        let fake = createFakeWatcher ()
                        vault.FileWatcher.WatcherFactory <- readyShortlyFactory fake

                        let! _ = vault.FileWatcher.StartAsync()

                        let! diskArc = TestHelpers.loadArcAsync arcPath
                        diskArc.GetStudy("S1").Title <- Some "Changed on disk"
                        do! diskArc.UpdateAsync arcPath

                        emitFileEvent fake "change" (join [| arcPath; "studies/S1/isa.study.xlsx" |])

                        Vitest.expect(vault.FileWatcher.BufferedEvents.Count).toBe 1
                        Vitest.expect(vault.FileWatcher.PendingEvents.Count).toBe 0

                        do! vault.FinalizeArcInitialization(Main.IndexedFileTree.IndexedFileTree(false))

                        Vitest.expect(vault.FileWatcher.BufferedEvents.Count).toBe 0
                        Vitest.expect(vault.FileWatcher.PendingEvents.Count).toBe 1

                        do!
                            waitUntil
                                "the study merge"
                                10000
                                (fun () -> vault.arc.Value.GetStudy("S1").Title = Some "Changed on disk")

                        do! waitUntil "the reload to settle" 10000 (fun () -> isWatcherQuiet vault)
                        do! vault.FileWatcher.Stop()
                    })
        )

        Vitest.test (
            "a readiness timeout degrades the watcher and does not fail",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let vault = newVault arcPath
                        vault.FileWatcher.ReadinessTimeoutMs <- 50
                        let fake = createFakeWatcher ()
                        vault.FileWatcher.WatcherFactory <- fun _ _ -> unbox<Chokidar.IWatcher> fake

                        let! outcome = vault.FileWatcher.StartAsync()

                        Vitest
                            .expect(
                                match outcome with
                                | FileWatcherStartOutcome.TimedOut -> true
                                | _ -> false
                            )
                            .toBe
                            true

                        Vitest.expect(isClosed fake).toBe true
                        Vitest.expect(vault.FileWatcher.Watcher.IsNone).toBe true

                        Vitest
                            .expect(
                                match vault.FileWatcher.State with
                                | FileWatcherState.Degraded _ -> true
                                | _ -> false
                            )
                            .toBe
                            true
                    })
        )

        Vitest.test (
            "a post-ready error replaces a watcher whose close fails, syncs the ARC and revalidates the loaded directories",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let vault = newVault arcPath
                        vault.SetArc loadedArc
                        do! vault.FileTree.EnqueueScan()
                        do! TestHelpers.seedKnownDisk vault
                        let root = Main.FileTreeCreator.normalizeRootPath arcPath
                        let dataset = root + "/assays/A1/dataset"

                        // A scan leaves payload folders unloaded. The renderer loads one when the user opens it.
                        match! vault.FileTree.LoadDirectory "assays/A1/dataset" with
                        | Ok _ -> ()
                        | Error error -> raise error

                        vault.FileWatcher.RestartBackoffMs <- [| 20; 40; 60 |]
                        let created = ResizeArray<obj>()

                        // Only the first watcher reports ready by itself. The test reports the replacement ready
                        // after it has changed the ARC.
                        vault.FileWatcher.WatcherFactory <-
                            fun path polling ->
                                let fake = createFakeWatcher ()
                                created.Add fake

                                if created.Count = 1 then
                                    failCloseWith fake "close failed"
                                    readyShortlyFactory fake path polling
                                else
                                    unbox<Chokidar.IWatcher> fake

                        let! _ = vault.FileWatcher.StartAsync()
                        Vitest.expect(vault.FileWatcher.State).toEqual FileWatcherState.Running
                        let versionBefore = vault.FileTree.Writer.TreeVersion

                        // No assertion checks the failed close. Vitest fails the whole run when its rejection goes unhandled.
                        emitError created.[0] "watch failed" "EIO"
                        do! waitUntil "the replacement watcher" 5000 (fun () -> created.Count = 2)
                        Vitest.expect(isClosed created.[0]).toBe true

                        // The replacement has not reported ready yet, so these changes fall between the two watchers.
                        // Only the resync after the ready signal finds them.
                        writePayloadFile arcPath "assays/A1/dataset/missed.txt" "x"
                        let! diskArc = TestHelpers.loadArcAsync arcPath
                        diskArc.GetStudy("S1").Title <- Some "Changed on disk"
                        do! diskArc.UpdateAsync arcPath
                        emitSignal created.[1] "ready"

                        do!
                            waitUntil
                                "the running state"
                                5000
                                (fun () -> vault.FileWatcher.State = FileWatcherState.Running)

                        // The resync finishes the sync before it queues the revalidation, so the version bump
                        // comes after both.
                        do!
                            waitUntil
                                "the revalidated tree"
                                10000
                                (fun () -> vault.FileTree.Writer.TreeVersion > versionBefore)

                        Vitest.expect(vault.FileTree.Writer.TreeVersion).toBe (versionBefore + 1)
                        // A new structural scan would unload the payload folder and miss the new file.
                        Vitest.expect(vault.FileTree.Writer.Tree.IsLoaded dataset).toBe true
                        Vitest.expect((vault.FileTree.Writer.Tree.TryFind(dataset + "/missed.txt")).IsSome).toBe true
                        Vitest.expect(vault.arc.Value.GetStudy("S1").Title).toEqual (Some "Changed on disk")
                        do! waitUntil "the reload to settle" 10000 (fun () -> isWatcherQuiet vault)
                        do! vault.FileWatcher.Stop()
                    })
        )

        Vitest.test (
            "a per-path permission error after ready keeps the watcher and is logged once",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let vault = newVault arcPath
                        let fake = createFakeWatcher ()
                        vault.FileWatcher.WatcherFactory <- readyShortlyFactory fake
                        let! _ = vault.FileWatcher.StartAsync()

                        emitErrorAt fake "denied" "EPERM" "/arc/locked"
                        emitErrorAt fake "denied" "EPERM" "/arc/locked"
                        emitErrorAt fake "denied" "EACCES" "/arc/locked"

                        Vitest.expect(vault.FileWatcher.State).toEqual FileWatcherState.Running
                        Vitest.expect(vault.FileWatcher.Watcher.IsSome).toBe true
                        Vitest.expect(isClosed fake).toBe false
                        Vitest.expect(vault.FileWatcher.RestartTimeout.IsNone).toBe true
                        Vitest.expect(vault.FileWatcher.ReportedPermissionErrors.Count).toBe 2
                        do! vault.FileWatcher.Stop()
                    })
        )

        Vitest.test (
            "a stop settles a start that still waits for ready",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let vault = newVault arcPath
                        vault.FileWatcher.ReadinessTimeoutMs <- 60000
                        let fake = createFakeWatcher ()
                        vault.FileWatcher.WatcherFactory <- fun _ _ -> unbox<Chokidar.IWatcher> fake

                        // The outcome is collected through a callback, so the start has begun before the stop runs.
                        let startOutcome = ref None

                        vault.FileWatcher.StartAsync()
                        |> Promise.iter (fun value -> startOutcome.Value <- Some value)

                        do! vault.FileWatcher.Stop()
                        do! waitUntil "the start to settle" 2000 (fun () -> startOutcome.Value.IsSome)
                        let outcome = startOutcome.Value.Value

                        Vitest
                            .expect(
                                match outcome with
                                | FileWatcherStartOutcome.Stopped -> true
                                | _ -> false
                            )
                            .toBe
                            true

                        Vitest.expect(vault.FileWatcher.State).toEqual FileWatcherState.Stopped
                        Vitest.expect(vault.FileWatcher.Watcher.IsNone).toBe true
                        Vitest.expect(isClosed fake).toBe true
                    })
        )

        Vitest.test (
            "a start failure during initialization schedules a restart that waits for the initial snapshot",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let vault = newVault arcPath
                        vault.isInitializingArc <- true
                        vault.FileWatcher.ReadinessTimeoutMs <- 50
                        vault.FileWatcher.RestartBackoffMs <- [| 20; 20; 20 |]
                        let created = ResizeArray<obj>()

                        vault.FileWatcher.WatcherFactory <-
                            fun _ _ ->
                                let fake = createFakeWatcher ()
                                created.Add fake

                                if created.Count > 1 then
                                    JS.setTimeout (fun () -> emitSignal fake "ready") 1 |> ignore

                                unbox<Chokidar.IWatcher> fake

                        do! vault.Startup()

                        Vitest.expect(vault.FileWatcher.RestartTimeout.IsSome).toBe true

                        // The timer fires several times while initializing and waits at the same backoff step.
                        do! Promise.sleep 200
                        Vitest.expect(created.Count).toBe 1
                        Vitest.expect(vault.FileWatcher.RestartTimeout.IsSome).toBe true
                        Vitest.expect(vault.FileWatcher.RestartAttempt).toBe 1

                        vault.isInitializingArc <- false
                        do! waitUntil "the restarted watcher" 5000 (fun () -> created.Count = 2)

                        do!
                            waitUntil
                                "the running state"
                                5000
                                (fun () -> vault.FileWatcher.State = FileWatcherState.Running)

                        do! vault.FileWatcher.Stop()
                    })
        )

        Vitest.test (
            "a restart never revives a stopped vault",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let vault = newVault arcPath
                        do! vault.FileWatcher.Stop()
                        vault.FileWatcher.ScheduleRestart None
                        Vitest.expect(vault.FileWatcher.RestartTimeout.IsNone).toBe true
                        Vitest.expect(vault.FileWatcher.State).toEqual FileWatcherState.Stopped
                    })
        )

        Vitest.test (
            "a root rename resyncs after the restart it took over reaches ready",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let vault = newVault arcPath
                        vault.SetArc loadedArc
                        do! TestHelpers.seedKnownDisk vault
                        let watchedRoots = ResizeArray<string>()
                        let fake = createFakeWatcher ()

                        vault.FileWatcher.WatcherFactory <-
                            fun root polling ->
                                watchedRoots.Add root
                                readyShortlyFactory fake root polling

                        vault.FileWatcher.RestartTimeout <- Some(JS.setTimeout ignore 60000)

                        let! diskArc = TestHelpers.loadArcAsync arcPath
                        diskArc.GetStudy("S1").Title <- Some "Changed before the rename"
                        do! Promise.sleep 20
                        do! diskArc.UpdateAsync arcPath

                        try
                            match! vault.RenameOpenArcRoot "renamed-pending-restart" with
                            | Error error -> failwith error.Message
                            | Ok renamedPath ->
                                // The resync compares the files with the known versions and loads the change.
                                do!
                                    waitUntil
                                        "the resync"
                                        5000
                                        (fun () ->
                                            vault.arc.Value.GetStudy("S1").Title = Some "Changed before the rename"
                                        )

                                Vitest.expect(watchedRoots.ToArray()).toEqual [| renamedPath |]
                                Vitest.expect(vault.FileWatcher.RestartTimeout.IsNone).toBe true
                                vault.FileWatcher.CancelRestart()
                                do! vault.FileWatcher.Stop()
                        finally
                            vault.FileWatcher.CancelRestart()
                            vault.FileWatcher.ClearPendingState()
                    })
        )

        Vitest.test (
            "a root rename schedules a new restart when the taken-over start times out",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let vault = newVault arcPath
                        vault.FileWatcher.ReadinessTimeoutMs <- 30
                        vault.FileWatcher.RestartBackoffMs <- [| 60000 |]
                        let fake = createFakeWatcher ()
                        vault.FileWatcher.WatcherFactory <- fun _ _ -> unbox<Chokidar.IWatcher> fake
                        vault.FileWatcher.RestartTimeout <- Some(JS.setTimeout ignore 60000)

                        try
                            match! vault.RenameOpenArcRoot "renamed-restart-timeout" with
                            | Error error -> failwith error.Message
                            | Ok _ ->
                                do!
                                    waitUntil
                                        "the next restart"
                                        5000
                                        (fun () -> vault.FileWatcher.RestartTimeout.IsSome)

                                vault.FileWatcher.CancelRestart()
                                do! vault.FileWatcher.Stop()
                        finally
                            vault.FileWatcher.CancelRestart()
                            vault.FileWatcher.ClearPendingState()
                    })
        )

        Vitest.test (
            "a root rename schedules a backoff restart when the restarted running watcher times out",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let vault = newVault arcPath
                        let created = ResizeArray<obj>()

                        vault.FileWatcher.WatcherFactory <-
                            fun root polling ->
                                let fake = createFakeWatcher ()
                                created.Add fake

                                if created.Count = 1 then
                                    readyShortlyFactory fake root polling
                                else
                                    unbox<Chokidar.IWatcher> fake

                        let! _ = vault.FileWatcher.StartAsync()
                        vault.FileWatcher.ReadinessTimeoutMs <- 30
                        vault.FileWatcher.RestartBackoffMs <- [| 60000 |]

                        try
                            match! vault.RenameOpenArcRoot "renamed-running-timeout" with
                            | Error error -> failwith error.Message
                            | Ok _ ->
                                do!
                                    waitUntil
                                        "the backoff restart"
                                        5000
                                        (fun () -> vault.FileWatcher.RestartTimeout.IsSome)

                                Vitest.expect(created.Count).toBe 2
                        finally
                            vault.FileWatcher.CancelRestart()
                            vault.FileWatcher.ClearPendingState()
                    })
        )

        Vitest.test (
            "a failed root rename runs the restart that was pending",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let vault = newVault arcPath
                        let watchedRoots = ResizeArray<string>()
                        let fake = createFakeWatcher ()

                        vault.FileWatcher.WatcherFactory <-
                            fun root polling ->
                                watchedRoots.Add root
                                readyShortlyFactory fake root polling

                        mkdirSync
                            (join [| dirname arcPath; "existing-pending-restart" |])
                            (MkdirOptions(recursive = true))

                        vault.FileWatcher.RestartTimeout <- Some(JS.setTimeout ignore 60000)

                        try
                            match! vault.RenameOpenArcRoot "existing-pending-restart" with
                            | Ok _ -> failwith "Expected the rename to reject an existing destination."
                            | Error _ ->
                                do!
                                    waitUntil
                                        "the watcher on the old root"
                                        5000
                                        (fun () -> vault.FileWatcher.Watcher.IsSome)

                                Vitest.expect(watchedRoots.ToArray()).toEqual [| arcPath |]
                                Vitest.expect(vault.FileWatcher.RestartTimeout.IsNone).toBe true
                                vault.FileWatcher.CancelRestart()
                                do! vault.FileWatcher.Stop()
                        finally
                            vault.FileWatcher.CancelRestart()
                            vault.FileWatcher.ClearPendingState()
                    })
        )

        Vitest.test (
            "no tree snapshot is scanned while the ARC initializes",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let vault = newVault arcPath
                        vault.isInitializingArc <- true
                        let! snapshot = vault.FileTree.GetSnapshot()

                        Vitest.expect(snapshot.entries.Length).toBe 0
                        Vitest.expect(vault.FileTree.Writer.Tree.Count).toBe 0
                    })
        )

        Vitest.test (
            "events that arrive while the snapshot is installed stay buffered until the flush",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let vault = newVault arcPath
                        vault.SetArc loadedArc
                        vault.isInitializingArc <- true
                        let fake = createFakeWatcher ()
                        vault.FileWatcher.WatcherFactory <- readyShortlyFactory fake
                        let! _ = vault.FileWatcher.StartAsync()

                        emitFileEvent fake "change" (join [| arcPath; "studies/S1/isa.study.xlsx" |])

                        let finalized = ref false

                        vault.FinalizeArcInitialization(Main.IndexedFileTree.IndexedFileTree(false))
                        |> Promise.iter (fun () -> finalized.Value <- true)

                        emitFileEvent fake "change" (join [| arcPath; "assays/A1/isa.assay.xlsx" |])

                        Vitest.expect(vault.FileWatcher.BufferedEvents.Count).toBe 2
                        Vitest.expect(vault.FileWatcher.PendingEvents.Count).toBe 0

                        do! waitUntil "the initialization to finish" 5000 (fun () -> finalized.Value)

                        Vitest.expect(vault.FileWatcher.BufferedEvents.Count).toBe 0
                        Vitest.expect(vault.FileWatcher.PendingEvents.Count).toBe 2
                        do! waitUntil "the reload to settle" 10000 (fun () -> isWatcherQuiet vault)
                        do! vault.FileWatcher.Stop()
                    })
        )

        Vitest.test (
            "ENOSPC stops the restarts after the last backoff step and marks file watching unavailable",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let vault = newVault arcPath
                        vault.FileWatcher.RestartBackoffMs <- [| 10; 10; 10 |]
                        let created = ResizeArray<obj>()

                        vault.FileWatcher.WatcherFactory <-
                            fun _ _ ->
                                let fake = createFakeWatcher ()
                                let isFirst = created.Count = 0
                                created.Add fake

                                if isFirst then
                                    JS.setTimeout (fun () -> emitSignal fake "ready") 2 |> ignore
                                    JS.setTimeout (fun () -> emitError fake "no watches left" "ENOSPC") 15 |> ignore
                                else
                                    JS.setTimeout (fun () -> emitError fake "no watches left" "ENOSPC") 5 |> ignore

                                unbox<Chokidar.IWatcher> fake

                        let! _ = vault.FileWatcher.StartAsync()

                        do! waitUntil "the unavailable state" 10000 (fun () -> isUnavailable vault.FileWatcher.State)

                        Vitest.expect(created.Count).toBe 4
                        do! Promise.sleep 200
                        Vitest.expect(created.Count).toBe 4
                        Vitest.expect(vault.FileWatcher.Watcher.IsNone).toBe true
                        do! vault.FileWatcher.Stop()
                    })
        )

        Vitest.test (
            "events from a closed watcher instance are ignored",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let vault = newVault arcPath
                        let fake = createFakeWatcher ()
                        vault.FileWatcher.WatcherFactory <- readyShortlyFactory fake

                        let! _ = vault.FileWatcher.StartAsync()

                        emitFileEvent fake "change" (join [| arcPath; "studies/S1/isa.study.xlsx" |])
                        Vitest.expect(vault.FileWatcher.PendingEvents.Count).toBe 1

                        do! vault.FileWatcher.Stop()
                        Vitest.expect(isClosed fake).toBe true

                        emitFileEvent fake "change" (join [| arcPath; "studies/S1/isa.study.xlsx" |])
                        Vitest.expect(vault.FileWatcher.PendingEvents.Count).toBe 0
                        Vitest.expect(vault.FileWatcher.BufferedEvents.Count).toBe 0
                    })
        )

        Vitest.test (
            "a batch of directory additions does not load the ARC",
            fun () ->
                withTempArc
                    seedEntities
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let vault = newVault arcPath
                        vault.SetArc loadedArc
                        do! TestHelpers.seedKnownDisk vault

                        let loadCalls = ref 0
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path ->
                                loadCalls.Value <- loadCalls.Value + 1
                                realLoad path

                        let scanCalls = ref 0
                        let realScan = vault.Sync.DiskScan

                        vault.Sync.DiskScan <-
                            fun caseInsensitive path ->
                                scanCalls.Value <- scanCalls.Value + 1
                                realScan caseInsensitive path

                        let! _ =
                            mkdirAsync (join [| arcPath; "assays/NewAssay/dataset" |]) (MkdirOptions(recursive = true))

                        let loadingChanges = ResizeArray<bool>()
                        let handleFileEvent = vault.FileWatcher.FileEventController loadingChanges.Add

                        handleFileEvent "addDir" (join [| arcPath; "assays/NewAssay" |])
                        handleFileEvent "addDir" (join [| arcPath; "assays/NewAssay/dataset" |])

                        Vitest.expect(vault.FileWatcher.PendingEvents.Count).toBe 2

                        do!
                            waitUntil
                                "the loading callback to report the end of the batch"
                                10000
                                (fun () -> loadingChanges.Contains false)

                        Vitest.expect(loadCalls.Value).toBe 0
                        Vitest.expect(scanCalls.Value).toBeGreaterThan 0
                    })
        )
)
