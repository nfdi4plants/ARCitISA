module ElectronCore.ArcVaultTests

open ARCtrl
open ARCtrl.Contract
open FsSpreadsheet
open Fable.Core
open Fable.Core.JsInterop
open Fable.Electron
open Fable.Electron.Main
open Main.ARCtrlExtensions
open Main.ArcMerge
open Main.ArcVault
open Main.ArcVaultState
open Main.Services.Sync
open Main.Services.FileWatcher
open Main.Services.FileImport
open Main.IPC.Delete
open Main.Bindings.Filesystem
open Main.Bindings.Path
open Main.Notes.NoteConstants
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.FileIOHelper
open Arcitisa.Electron.Shared.FileIOTypes
open Arcitisa.Electron.Shared.IPCTypes
open Arcitisa.Electron.Shared.IPCTypes.IPCTypesHelper
open Vitest

module Abort = Main.Bindings.Abort

let private electronMock: obj = import "__electronMock" "electron"

let private resetElectronMock () = electronMock?reset () |> ignore

let private setBrowserWindowFactory (factory: obj -> obj) =
    electronMock?setBrowserWindowFactory (factory) |> ignore

let private setBrowserWindowFromWebContents (handler: obj -> obj) =
    electronMock?setBrowserWindowFromWebContents (handler) |> ignore

let private setShowOpenDialog (handler: obj -> obj -> obj) =
    electronMock?setShowOpenDialog (handler) |> ignore

let private setShowMessageBox (handler: obj -> obj -> obj) =
    electronMock?setShowMessageBox (handler) |> ignore

let private ipcEventWithSenderId senderId : IpcMainInvokeEvent =
    createObj [ "sender" ==> createObj [ "id" ==> senderId ] ]
    |> unbox<IpcMainInvokeEvent>

let private withTempArc =
    TestHelpers.withTempArcWith "arcitisa-watcher-merge-validation-" "WatcherMergeValidationArc"

let private watcherEvent arcPath eventName relativePath : FileWatcherEvent = {
    EventName = eventName
    RelativePath = relativePath
    AbsolutePath = join [| arcPath; relativePath |]
}

let private mkdirWatcherDirectoryAsync (directoryPath: string) = promise {
    let! _ = mkdirAsync directoryPath (MkdirOptions(recursive = true))
    return ()
}

let private writeWatcherTextFileAsync (filePath: string) (content: string) =
    writeFileAsync filePath content TextEncoding.Utf8

let private nowMs () : float = emitJsExpr () "Date.now()"

let private windowWithStates (windowDestroyed: unit -> bool) (webContentsDestroyed: unit -> bool) (send: obj) =
    createObj [
        "id" ==> 1
        "isDestroyed" ==> windowDestroyed
        "webContents"
        ==> createObj [ "send" ==> send; "isDestroyed" ==> webContentsDestroyed ]
    ]
    |> unbox<BrowserWindow>

Vitest.describe (
    "WindowSend",
    fun () ->
        Vitest.test (
            "isAlive is false when web contents are destroyed",
            fun () ->
                let send: obj = emitJsExpr () "((..._args) => {})"

                let window = windowWithStates (fun () -> false) (fun () -> true) send

                Vitest.expect(Main.WindowSend.isAlive window).toBe false
        )

        Vitest.test (
            "sender drops messages after the window is destroyed",
            fun () ->
                let mutable windowDestroyed = false
                let mutable sendCount = 0

                let send: obj =
                    emitJsExpr (fun () -> sendCount <- sendCount + 1) "((..._args) => $0())"

                let window = windowWithStates (fun () -> windowDestroyed) (fun () -> false) send

                let deliver = Main.WindowSend.sender<IArcFileWatcherApi> window
                deliver (fun api -> api.IsLoadingChanges true)
                windowDestroyed <- true
                deliver (fun api -> api.IsLoadingChanges false)

                Vitest.expect(sendCount).toBe 1
        )
)

let private expectWatcherAssayTitle (vault: ArcVault) expectedTitle = promise {
    let titleMatches () =
        vault.arc.Value.GetAssay("DiskAssay").Title = Some expectedTitle

    let mutable attempts = 0

    while attempts < 250 && not (titleMatches ()) do
        do! Promise.sleep 20
        attempts <- attempts + 1

    Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some expectedTitle)
}

let private runFileImport
    (vault: ArcVault)
    (requestId, operation: Main.Bindings.Abort.IAbortSignal -> JS.Promise<Result<ImportExternalFilesResult, exn>>)
    =
    vault.Sync.TryWithExclusiveExternalOperationScope(fun () ->
        FileImportCoordinator.run
            vault.window
            requestId
            (fun () -> Ok())
            (fun () -> vault.activeFileImport)
            (fun value -> vault.activeFileImport <- value)
            operation
    )

Vitest.describe (
    "ArcVault write scopes",
    fun () ->
        Vitest.test (
            "nested external operation scopes release the vault with the outermost scope",
            fun () -> promise {
                let vault = ArcVault(TestHelpers.testWindow ())

                do!
                    vault.Sync.WithExternalOperationScope(
                        false,
                        fun () -> promise {
                            Vitest.expect(vault.Sync.IsBusyWriting).toBe true

                            do!
                                vault.Sync.WithExternalOperationScope(
                                    false,
                                    fun () -> promise { Vitest.expect(vault.Sync.IsBusyWriting).toBe true }
                                )

                            Vitest.expect(vault.Sync.IsBusyWriting).toBe true
                        }
                    )

                Vitest.expect(vault.Sync.IsBusyWriting).toBe false
            }
        )

        Vitest.test (
            "overlapping external operations release the vault with the last one",
            fun () -> promise {
                let vault = ArcVault(TestHelpers.testWindow ())
                let mutable releaseOuter: unit -> unit = ignore
                let mutable releaseInner: unit -> unit = ignore

                let outerGate =
                    JS.Constructors.Promise.Create(fun resolve _ -> releaseOuter <- (fun () -> resolve ()))

                let innerGate =
                    JS.Constructors.Promise.Create(fun resolve _ -> releaseInner <- (fun () -> resolve ()))

                let outer = vault.Sync.WithExternalOperationScope(false, fun () -> outerGate)
                let inner = vault.Sync.WithExternalOperationScope(false, fun () -> innerGate)
                Vitest.expect(vault.Sync.IsBusyWriting).toBe true

                releaseOuter ()
                do! outer
                Vitest.expect(vault.Sync.IsBusyWriting).toBe true

                releaseInner ()
                do! inner
                Vitest.expect(vault.Sync.IsBusyWriting).toBe false
            }
        )

        Vitest.test (
            "active import cancellation waits for import cleanup to finish",
            fun () -> promise {
                let vault = ArcVault(TestHelpers.testWindow ())
                let mutable finishCleanup = ignore
                let mutable waitFinished = false

                let cleanupCompletion =
                    JS.Constructors.Promise.Create(fun resolve _ -> finishCleanup <- fun () -> resolve ())

                let import =
                    runFileImport
                        vault
                        ("import-request",
                         fun abortSignal -> promise {
                             do! cleanupCompletion

                             if abortSignal.aborted then
                                 return Ok ImportExternalFilesResult.Cancelled
                             else
                                 return Ok(ImportExternalFilesResult.Completed [||])
                         })

                let cancellation = promise {
                    let activeImport = vault.activeFileImport.Value
                    activeImport.AbortController.abort ()
                    let! _ = activeImport.Completion
                    waitFinished <- true
                }

                do! Promise.sleep 0
                Vitest.expect(waitFinished).toBe (false)

                finishCleanup ()
                do! cancellation
                let! importResult = import
                Vitest.expect(importResult).toEqual (Ok ImportExternalFilesResult.Cancelled)
                Vitest.expect(waitFinished).toBe (true)
            }
        )

        Vitest.test (
            "file import owns busy-write state and exposes its lifecycle until cleanup completes",
            fun () -> promise {
                let vault = ArcVault(TestHelpers.testWindow ())
                let mutable finishImport = ignore

                let importCompletion =
                    JS.Constructors.Promise.Create(fun resolve _ -> finishImport <- fun () -> resolve ())

                let import =
                    runFileImport
                        vault
                        ("coordinated-import",
                         fun _ -> promise {
                             do! importCompletion
                             return Ok(ImportExternalFilesResult.Completed [||])
                         })

                Vitest.expect(vault.Sync.IsBusyWriting).toBe (true)

                Vitest
                    .expect(vault.activeFileImport |> Option.map _.State)
                    .toEqual (
                        Some {
                            requestId = "coordinated-import"
                            phase = FileImportPhase.Copying
                            progress = {
                                step = FileImportStep.Scanning
                                completedItems = 0
                                totalItems = 0
                            }
                        }
                    )

                let activeImport = vault.activeFileImport.Value

                vault.activeFileImport <-
                    Some {
                        activeImport with
                            State = {
                                activeImport.State with
                                    phase = FileImportPhase.Finalizing
                            }
                    }

                Vitest.expect(vault.activeFileImport.Value.State.phase = FileImportPhase.Copying).toBe (false)

                Vitest.expect(vault.activeFileImport.Value.State.phase).toEqual (FileImportPhase.Finalizing)

                finishImport ()
                let! result = import
                Vitest.expect(result).toEqual (Ok(ImportExternalFilesResult.Completed [||]))
                Vitest.expect(vault.Sync.IsBusyWriting).toBe (false)
                Vitest.expect(vault.activeFileImport |> Option.map _.State).toEqual (None)
            }
        )

        Vitest.test (
            "synchronously rejected file import clears its active and busy-write state",
            fun () -> promise {
                let vault = ArcVault(TestHelpers.testWindow ())
                let mutable failureMessage = None

                try
                    let! _ =
                        runFileImport vault ("rejected-import", fun _ -> raise (exn "Import failed synchronously."))

                    ()
                with error ->
                    failureMessage <- Some error.Message

                Vitest.expect(failureMessage).toEqual (Some "Import failed synchronously.")
                Vitest.expect(vault.activeFileImport).toEqual (None)
                Vitest.expect(vault.Sync.IsBusyWriting).toBe (false)
            }
        )

        Vitest.test (
            "file import does not start while another ARC write owns the vault",
            fun () -> promise {
                let vault = ArcVault(TestHelpers.testWindow ())
                let mutable operationStarted = false

                do!
                    vault.Sync.WithExternalOperationScope(
                        false,
                        fun () -> promise {
                            match!
                                runFileImport
                                    vault
                                    ("blocked-import",
                                     fun _ ->
                                         operationStarted <- true
                                         JS.Constructors.Promise.resolve (Ok(ImportExternalFilesResult.Completed [||])))
                            with
                            | Ok _ -> return failwith "Expected the import to be rejected while the vault is busy."
                            | Error error ->
                                Vitest.expect(error.Message).toContain ("is still running")
                                Vitest.expect(operationStarted).toBe (false)
                                Vitest.expect(vault.Sync.IsBusyWriting).toBe (true)
                        }
                    )

                Vitest.expect(vault.Sync.IsBusyWriting).toBe (false)
            }
        )

        Vitest.test (
            "a Git operation that starts during an entity delete waits until the delete ends",
            fun () -> promise {
                let vault = ArcVault(TestHelpers.testWindow ())
                let events = ResizeArray<string>()
                let mutable releaseDelete = ignore

                let deleteGate =
                    JS.Constructors.Promise.Create(fun resolve _ -> releaseDelete <- (fun () -> resolve ()))

                let deleteScope =
                    vault.Sync.TryWithExclusiveExternalOperationScope(fun () -> promise {
                        do! deleteGate
                        events.Add "delete returned"
                        return Ok()
                    })

                let gitScope =
                    vault.Sync.WithExternalOperationScope(
                        false,
                        fun () -> promise {
                            events.Add "git ran"
                            return ()
                        }
                    )

                do! Promise.sleep 20
                Vitest.expect(events.Count).toBe 0

                releaseDelete ()
                let! _ = deleteScope
                do! gitScope
                Vitest.expect(events.ToArray()).toEqual [| "delete returned"; "git ran" |]
            }
        )

        Vitest.test (
            "a rename that starts during an entity delete waits until the delete ends",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-rename-wait-"
                let vault = ArcVault(TestHelpers.testWindow ())
                // The own write scans this folder before its operation runs.
                vault.path <- Some rootPath
                let events = ResizeArray<string>()
                let mutable releaseDelete = ignore

                let deleteGate =
                    JS.Constructors.Promise.Create(fun resolve _ -> releaseDelete <- (fun () -> resolve ()))

                let deleteScope =
                    vault.Sync.TryWithExclusiveExternalOperationScope(fun () -> promise {
                        do! deleteGate
                        events.Add "delete returned"
                        return Ok()
                    })

                let renameScope =
                    vault.Sync.WithOwnWriteScope(
                        false,
                        fun () -> promise {
                            events.Add "rename ran"
                            return Ok()
                        }
                    )

                do! Promise.sleep 20
                Vitest.expect(events.Count).toBe 0

                releaseDelete ()
                let! _ = deleteScope
                let! _ = renameScope
                do! TestHelpers.removeDirectoryAsync rootPath
                Vitest.expect(events.ToArray()).toEqual [| "delete returned"; "rename ran" |]
            }
        )

        Vitest.test (
            "an entity delete during a Git operation is refused with a message about the running operation",
            fun () -> promise {
                let vault = ArcVault(TestHelpers.testWindow ())
                let mutable releaseGit = ignore

                let gitGate =
                    JS.Constructors.Promise.Create(fun resolve _ -> releaseGit <- (fun () -> resolve ()))

                let gitScope = vault.Sync.WithExternalOperationScope(false, fun () -> gitGate)

                match! vault.Sync.TryWithExclusiveExternalOperationScope(fun () -> promise { return Ok() }) with
                | Ok() -> failwith "Expected the delete to be refused."
                | Error error -> Vitest.expect(error.Message).toContain "Git pull"

                releaseGit ()
                do! gitScope
            }
        )

        Vitest.test (
            "an exclusive scope is refused with a VaultBusyError while another one holds the vault",
            fun () -> promise {
                let vault = ArcVault(TestHelpers.testWindow ())
                let gate, release = TestHelpers.deferred ()

                let hold =
                    vault.Sync.TryWithExclusiveExternalOperationScope(fun () -> promise {
                        do! gate
                        return Ok()
                    })

                do! Promise.sleep 20

                match! vault.Sync.TryWithExclusiveExternalOperationScope(fun () -> promise { return Ok() }) with
                | Ok() -> failwith "Expected the scope to be refused."
                | Error error -> Vitest.expect(error :? VaultBusyError).toBe true

                release ()
                let! _ = hold
                ()
            }
        )

)

type private TestWindowLoadBehavior =
    | LoadImmediately
    | FailLoadWith of exn
    | ControlLoad

type private TestWindowOptions = {
    Id: int
    InitiallyDestroyed: bool
    LoadBehavior: TestWindowLoadBehavior
    OnLoad: unit -> unit
    OnShow: unit -> unit
    OnFocus: unit -> unit
    OnSend: obj array -> unit
    OnTitleWrite: int -> string -> unit
}

type private TestWindowState = {
    Window: BrowserWindow
    LoadStarted: JS.Promise<unit>
    /// Releases a controlled renderer load so concurrency tests can hold initialization at a deterministic boundary.
    ResolveLoad: unit -> unit
    RejectLoad: exn -> unit
    Destroy: unit -> unit
    TriggerClose: unit -> unit
    TriggerFocus: unit -> unit
    IsDestroyed: unit -> bool
    WasShown: unit -> bool
    CloseHandlerAttached: unit -> bool
    ClosedHandlerAttached: unit -> bool
    LifecycleWasAttachedWhenLoadStarted: unit -> bool
    PreventedCloseCount: unit -> int
    SendsAfterDestroy: unit -> int
    TitleWritesAfterDestroy: unit -> int
    SentMessages: ResizeArray<obj array>
}

let private testWindowOptions id = {
    Id = id
    InitiallyDestroyed = false
    LoadBehavior = LoadImmediately
    OnLoad = ignore
    OnShow = ignore
    OnFocus = ignore
    OnSend = ignore
    OnTitleWrite = fun _ _ -> ()
}

let private createTestWindow options =
    let mutable destroyed = options.InitiallyDestroyed
    let mutable shown = false
    let mutable closeHandler: (obj -> unit) option = None
    let mutable closedHandler: (unit -> unit) option = None
    let mutable focusHandler: (unit -> unit) option = None
    let mutable lifecycleWasAttachedWhenLoadStarted = false
    let mutable preventedCloseCount = 0
    let mutable sendsAfterDestroy = 0
    let mutable titleWritesAfterDestroy = 0
    let mutable titleWriteCount = 0
    let mutable title = ""
    let mutable signalLoadStarted = ignore
    let mutable resolveControlledLoad: (unit -> unit) option = None
    let mutable rejectControlledLoad: (exn -> unit) option = None
    let sentMessages = ResizeArray<obj array>()
    let noop: obj = emitJsExpr () "((..._args) => {})"

    let loadStarted =
        JS.Constructors.Promise.Create(fun resolve _ -> signalLoadStarted <- fun () -> resolve ())

    let load (_: string) =
        lifecycleWasAttachedWhenLoadStarted <- closeHandler.IsSome && closedHandler.IsSome
        options.OnLoad()
        signalLoadStarted ()

        match options.LoadBehavior with
        | LoadImmediately -> JS.Constructors.Promise.resolve ()
        | FailLoadWith error -> JS.Constructors.Promise.reject error
        | ControlLoad ->
            JS.Constructors.Promise.Create(fun resolve reject ->
                resolveControlledLoad <- Some(fun () -> resolve ())
                rejectControlledLoad <- Some(fun error -> reject error)
            )

    let triggerClosed () =
        destroyed <- true
        closedHandler |> Option.iter (fun handler -> handler ())

    let triggerClose () =
        let preventedBeforeAttempt = preventedCloseCount

        closeHandler.Value(
            createObj [
                "preventDefault" ==> (fun () -> preventedCloseCount <- preventedCloseCount + 1)
            ]
        )

        if preventedCloseCount = preventedBeforeAttempt then
            triggerClosed ()

    let triggerFocus () =
        focusHandler |> Option.iter (fun handler -> handler ())

    let onEvent (eventName: string) (handler: obj) =
        if eventName = "close" then
            closeHandler <- Some(unbox handler)
        elif eventName = "closed" then
            closedHandler <- Some(unbox handler)
        elif eventName = "focus" then
            focusHandler <- Some(unbox handler)

    let onEventJs: obj =
        emitJsExpr onEvent "((eventName, handler) => $0(eventName, handler))"

    let send: obj =
        emitJsExpr
            (fun (args: obj array) ->
                sentMessages.Add(args)

                if destroyed then
                    sendsAfterDestroy <- sendsAfterDestroy + 1

                options.OnSend args
            )
            "((...args) => $0(args))"

    let windowObject =
        createObj [
            "id" ==> options.Id
            "isDestroyed" ==> (fun () -> destroyed)
            "destroy" ==> (fun () -> destroyed <- true)
            "close" ==> triggerClose
            "focus" ==> options.OnFocus
            "show"
            ==> (fun () ->
                shown <- true
                options.OnShow()
            )
            "loadFile" ==> load
            "loadURL" ==> load
            "on" ==> onEventJs
            "webContents"
            ==> createObj [
                "send" ==> send
                "isDestroyed" ==> (fun () -> destroyed)
                "setWindowOpenHandler" ==> noop
                "on" ==> noop
                "openDevTools" ==> noop
            ]
        ]

    let setTitle (value: string) =
        titleWriteCount <- titleWriteCount + 1

        if destroyed then
            titleWritesAfterDestroy <- titleWritesAfterDestroy + 1
            failwith "Object has been destroyed"

        options.OnTitleWrite titleWriteCount value
        title <- value

    emitJsExpr
        (windowObject, (fun () -> title), setTitle)
        "Object.defineProperty($0, 'title', { configurable: true, get: () => $1(), set: value => $2(value) })"
    |> ignore

    {
        Window = windowObject |> unbox<BrowserWindow>
        LoadStarted = loadStarted
        ResolveLoad = fun () -> resolveControlledLoad.Value()
        RejectLoad = fun error -> rejectControlledLoad.Value(error)
        Destroy = fun () -> destroyed <- true
        TriggerClose = triggerClose
        TriggerFocus = triggerFocus
        IsDestroyed = fun () -> destroyed
        WasShown = fun () -> shown
        CloseHandlerAttached = fun () -> closeHandler.IsSome
        ClosedHandlerAttached = fun () -> closedHandler.IsSome
        LifecycleWasAttachedWhenLoadStarted = fun () -> lifecycleWasAttachedWhenLoadStarted
        PreventedCloseCount = fun () -> preventedCloseCount
        SendsAfterDestroy = fun () -> sendsAfterDestroy
        TitleWritesAfterDestroy = fun () -> titleWritesAfterDestroy
        SentMessages = sentMessages
    }

let private waitUntilAttemptLimit = 250

let rec private waitUntilWithin phase predicate remaining = promise {
    if predicate () then
        return ()
    elif remaining <= 0 then
        return failwithf "Timed out waiting for expected ARC lifecycle phase: %s." phase
    else
        do! Promise.sleep 0
        return! waitUntilWithin phase predicate (remaining - 1)
}

let private waitUntil phase predicate =
    waitUntilWithin phase predicate waitUntilAttemptLimit

let private withAsyncCleanup cleanup operation =
    TestHelpers.withAsyncCleanup cleanup operation

let private expectRegistrationLoadFailure
    (expectedError: exn)
    (vaults: ArcVaults)
    (windowId: int)
    (isDestroyed: unit -> bool)
    (registration: unit -> JS.Promise<'T>)
    =
    promise {
        let mutable capturedError: exn option = None

        try
            let! _ = registration ()
            ()
        with error ->
            capturedError <- Some error

        Vitest.expect(capturedError.Value).toBe (expectedError)
        Vitest.expect(vaults.Vaults.ContainsKey(windowId)).toBe (false)
        Vitest.expect(isDestroyed ()).toBe (true)
    }

/// Waits until the watcher reports that it finished loading the delivered changes.
let private waitForWatcherIdle (loadingChanges: ResizeArray<bool>) = promise {
    let mutable attempts = 0

    while attempts < 250 && not (loadingChanges.Contains false) do
        do! Promise.sleep 20
        attempts <- attempts + 1

    Vitest.expect(loadingChanges.Contains false).toBe (true)
}

/// A temp ARC with a loaded vault whose known disk versions are set, so an external change shows as a difference.
let private withSyncVault (seed: ARC -> unit) (body: ArcVault -> string -> JS.Promise<unit>) =
    withTempArc
        seed
        (fun arcPath -> promise {
            let! loadedArc = TestHelpers.loadArcAsync arcPath
            let vault = ArcVault(TestHelpers.testWindow ())
            vault.path <- Some arcPath
            vault.SetArc loadedArc
            do! TestHelpers.seedKnownDisk vault
            do! body vault arcPath
        })

/// Writes a new title of an assay to its workbook, as a program outside the app does.
let private changeAssayOnDisk (arcPath: string) (identifier: string) (title: string) = promise {
    // The size of the workbook can stay the same, so the modified time has to differ.
    do! Promise.sleep 20
    let! diskArc = TestHelpers.loadArcAsync arcPath
    // ARCtrl creates files whose hash is still 0 and does not overwrite them, so the loaded state is the baseline.
    baselineArcStaticHashes diskArc
    diskArc.GetAssay(identifier).Title <- Some title
    do! diskArc.UpdateAsync arcPath
}

let private readWorkbookTitleAsync (arcPath: string) (identifier: string) = promise {
    let! diskArc = TestHelpers.loadArcAsync arcPath
    return diskArc.GetAssay(identifier).Title
}

let private sentMessageTexts (windowState: TestWindowState) (name: string) : string[] =
    windowState.SentMessages
    |> Seq.map (fun args -> emitJsExpr args "JSON.stringify($0)": string)
    |> Seq.filter (fun text -> text.Contains name)
    |> Seq.toArray

[<Import("utimes", "fs/promises")>]
let private utimesAsync (path: string, atimeSeconds: float, mtimeSeconds: float) : JS.Promise<unit> = jsNative

/// Counts the loads of a sync. The returned counter grows with each call of the vault's snapshot load.
let private countLoads (vault: ArcVault) =
    let loadCalls = ref 0
    let realLoad = vault.Sync.SnapshotLoad

    vault.Sync.SnapshotLoad <-
        fun path ->
            loadCalls.Value <- loadCalls.Value + 1
            realLoad path

    loadCalls

Vitest.describe (
    "ARC file sync",
    fun () ->
        Vitest.test (
            "an edit made after a Save survives the late watcher event of that Save",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddAssay(ArcAssay("SavedAssay", title = "Old title")))
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let windowState = createTestWindow (testWindowOptions 93)
                        let vault = ArcVault(windowState.Window)
                        vault.path <- Some arcPath
                        vault.SetArc loadedArc
                        do! vault.FileTree.EnqueueScan()

                        let loadCalls = ref 0
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path ->
                                loadCalls.Value <- loadCalls.Value + 1
                                realLoad path

                        vault.arc.Value.GetAssay("SavedAssay").Title <- Some "Saved title"

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        vault.arc.Value.GetAssay("SavedAssay").Title <- Some "Typed after the Save"

                        let loadingChanges = ResizeArray<bool>()

                        let handleFileEvent = vault.FileWatcher.FileEventController loadingChanges.Add

                        handleFileEvent "change" (join [| arcPath; "assays/SavedAssay/isa.assay.xlsx" |])
                        do! waitForWatcherIdle loadingChanges

                        Vitest
                            .expect(vault.arc.Value.GetAssay("SavedAssay").Title)
                            .toEqual (Some "Typed after the Save")

                        Vitest.expect(vault.arc.Value.hasInMemoryChanges ()).toBe (true)
                        Vitest.expect(loadCalls.Value).toBe 0
                        Vitest.expect(sentMessageTexts windowState "arcSync").toEqual [||]
                    })
        )

        Vitest.test (
            "adding a file succeeds while another workbook of the ARC is unreadable",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddAssay(ArcAssay("BrokenAssay")))
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath
                        vault.SetArc loadedArc
                        do! vault.FileTree.EnqueueScan()

                        do!
                            writeWatcherTextFileAsync
                                (join [| arcPath; "assays/BrokenAssay/isa.assay.xlsx" |])
                                "This is not a workbook."

                        let request =
                            match FileContentDTO.fromArcFile (ArcFiles.Assay(ArcAssay("AddedAssay"))) with
                            | Some request -> request
                            | None -> failwith "Expected an assay DTO."

                        match! vault.AddArcFile request with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        Vitest.expect(vault.arc.Value.AssayIdentifiers |> Seq.contains "AddedAssay").toBe (true)

                        let addedFolder = join [| arcPath; "assays/AddedAssay" |]

                        Vitest
                            .expect(
                                vault.FileTree.Writer.Tree.Entries
                                |> Seq.exists (fun entry ->
                                    PathHelpers.pathsEqualCaseInsensitive entry.path addedFolder
                                )
                            )
                            .toBe (true)
                    })
        )

        Vitest.test (
            "an added entity shows no unsaved changes and a sync leaves it alone",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay")))
                    (fun vault arcPath -> promise {
                        let request =
                            match FileContentDTO.fromArcFile (ArcFiles.Assay(ArcAssay("AddedAssay"))) with
                            | Some request -> request
                            | None -> failwith "Expected an assay DTO."

                        match! vault.AddArcFile request with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        Vitest.expect(vault.hasUnsavedArcChanges).toBe false

                        let loadCalls = ref 0
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path ->
                                loadCalls.Value <- loadCalls.Value + 1
                                realLoad path

                        let loadingChanges = ResizeArray<bool>()

                        let handleFileEvent = vault.FileWatcher.FileEventController loadingChanges.Add

                        handleFileEvent "add" (join [| arcPath; "assays/AddedAssay/isa.assay.xlsx" |])
                        do! waitForWatcherIdle loadingChanges

                        Vitest.expect(loadCalls.Value).toBe 0
                        Vitest.expect(vault.arc.Value.AssayIdentifiers |> Seq.contains "AddedAssay").toBe true
                        Vitest.expect(vault.hasUnsavedArcChanges).toBe false
                    })
        )

        Vitest.test (
            "a failed add leaves memory and disk in agreement after the sync",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay")))
                    (fun vault arcPath -> promise {
                        // A file where the dataset folder belongs fails the add at a folder contract.
                        let failedAssayFolder = join [| arcPath; "assays"; "FailedAssay" |]
                        do! mkdirWatcherDirectoryAsync failedAssayFolder
                        do! writeWatcherTextFileAsync (join [| failedAssayFolder; "dataset" |]) "not a folder"

                        let request =
                            match FileContentDTO.fromArcFile (ArcFiles.Assay(ArcAssay("FailedAssay"))) with
                            | Some request -> request
                            | None -> failwith "Expected an assay DTO."

                        match! vault.AddArcFile request with
                        | Error _ -> ()
                        | Ok() -> failwith "Expected the add to fail."

                        // The workbook is the last contract and the add stops at the first failure, so it is never written.
                        // The own-write scope starts a sync when it ends.
                        do!
                            TestHelpers.waitForCondition
                                "the vault is idle"
                                (fun () -> vault.Sync.Mode = ArcSyncMode.Idle)

                        let! workbookExists =
                            TestHelpers.pathExistsAsync (join [| failedAssayFolder; "isa.assay.xlsx" |])

                        Vitest.expect(workbookExists).toBe false
                        Vitest.expect(vault.arc.Value.ContainsAssay "FailedAssay").toBe false
                        Vitest.expect(vault.hasUnsavedArcChanges).toBe false

                        let loadCalls = ref 0
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path ->
                                loadCalls.Value <- loadCalls.Value + 1
                                realLoad path

                        do! vault.Sync.RequestSync true

                        Vitest.expect(loadCalls.Value).toBe 0
                    })
        )

        Vitest.test (
            "an external edit whose event arrives during a write loads after the write",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath
                        vault.SetArc loadedArc
                        do! TestHelpers.seedKnownDisk vault

                        do! changeAssayOnDisk arcPath "DiskAssay" "Changed on disk"

                        let mutable releaseWrite = ignore

                        let writeGate =
                            JS.Constructors.Promise.Create(fun resolve _ -> releaseWrite <- fun () -> resolve (Ok()))

                        let writeScope = vault.Sync.WithOwnWriteScope(false, fun () -> writeGate)

                        let loadingChanges = ResizeArray<bool>()

                        let handleFileEvent = vault.FileWatcher.FileEventController loadingChanges.Add

                        handleFileEvent "change" (join [| arcPath; "assays/DiskAssay/isa.assay.xlsx" |])

                        // The event fires after the 500 ms debounce, so it arrives while the write still runs.
                        do! Promise.sleep 700

                        releaseWrite ()
                        let! _ = writeScope
                        do! expectWatcherAssayTitle vault "Changed on disk"
                    })
        )

        Vitest.test (
            "a failed Save stays unsaved and its retry writes the edit",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddAssay(ArcAssay("SavedAssay", title = "Old title")))
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath
                        vault.SetArc loadedArc
                        do! vault.FileTree.EnqueueScan()

                        vault.arc.Value.GetAssay("SavedAssay").Title <- Some "Edited title"

                        // A folder in place of the workbook fails the write on every platform, as a lock by Excel does on Windows.
                        let workbookPath = join [| arcPath; "assays/SavedAssay/isa.assay.xlsx" |]
                        let asidePath = workbookPath + ".aside"
                        do! renameAsync workbookPath asidePath
                        do! mkdirWatcherDirectoryAsync workbookPath

                        match! vault.SaveArc() with
                        | Ok() -> failwith "The Save should fail while the workbook cannot be written."
                        | Error _ -> ()

                        Vitest.expect(vault.arc.Value.hasInMemoryChanges ()).toBe (true)

                        do! TestHelpers.removeDirectoryAsync workbookPath
                        do! renameAsync asidePath workbookPath

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let! savedArc = TestHelpers.loadArcAsync arcPath
                        Vitest.expect(savedArc.GetAssay("SavedAssay").Title).toEqual (Some "Edited title")
                        Vitest.expect(vault.arc.Value.hasInMemoryChanges ()).toBe (false)
                    })
        )

        Vitest.test (
            "an external change to an entity with unsaved edits replaces those edits",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        vault.arc.Value.GetAssay("DiskAssay").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"

                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Disk title")
                        Vitest.expect(vault.arc.Value.hasInMemoryChanges ()).toBe false
                    })
        )

        Vitest.test (
            "an external change to another entity keeps the local edits",
            fun () ->
                withSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("EditedAssay", title = "Old title"))
                        arc.AddAssay(ArcAssay("OtherAssay", title = "Old title"))
                    )
                    (fun vault arcPath -> promise {
                        vault.arc.Value.GetAssay("EditedAssay").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        do! changeAssayOnDisk arcPath "OtherAssay" "Disk title"

                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.arc.Value.GetAssay("OtherAssay").Title).toEqual (Some "Disk title")
                        Vitest.expect(vault.arc.Value.GetAssay("EditedAssay").Title).toEqual (Some "Local edit")
                        Vitest.expect(vault.arc.Value.GetAssay("EditedAssay").hasInMemoryChanges ()).toBe true
                        Vitest.expect(vault.arc.Value.GetAssay("OtherAssay").hasInMemoryChanges ()).toBe false
                    })
        )

        Vitest.test (
            "a touched file with identical content keeps the local edits",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        vault.arc.Value.GetAssay("DiskAssay").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()

                        do! TestHelpers.touchFileAsync (join [| arcPath; "assays/DiskAssay/isa.assay.xlsx" |])

                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Local edit")
                        Vitest.expect(vault.arc.Value.hasInMemoryChanges ()).toBe true
                    })
        )

        Vitest.test (
            "an unreadable workbook leaves memory unchanged and recovers once it is fixed",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        let workbookPath = join [| arcPath; "assays/DiskAssay/isa.assay.xlsx" |]
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        let! changedBytes = readFileBufferAsync workbookPath

                        do! writeWatcherTextFileAsync workbookPath "This is not a workbook."
                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Old title")

                        do! Promise.sleep 20
                        do! TestHelpers.writeBufferAsync workbookPath changedBytes
                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Disk title")
                    })
        )

        Vitest.test (
            "a running check holds back a second request and a Save, and no load overlaps the Save",
            fun () ->
                withSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("DiskAssay", title = "Old title"))
                        arc.AddAssay(ArcAssay("OtherAssay", title = "Old title"))
                    )
                    (fun vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "OtherAssay" "Disk title"
                        let scanCalls = ref 0
                        let scanGate, releaseScan = TestHelpers.deferred ()
                        let realScan = vault.Sync.DiskScan

                        vault.Sync.DiskScan <-
                            fun caseInsensitive path -> promise {
                                scanCalls.Value <- scanCalls.Value + 1

                                if scanCalls.Value = 1 then
                                    do! scanGate

                                return! realScan caseInsensitive path
                            }

                        let saveFinished = ref false
                        let loadCalls = ref 0
                        let modeDuringLoad = ref ArcSyncMode.Idle
                        let saveFinishedDuringLoad = ref false
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path ->
                                loadCalls.Value <- loadCalls.Value + 1
                                modeDuringLoad.Value <- vault.Sync.Mode
                                saveFinishedDuringLoad.Value <- saveFinished.Value
                                realLoad path

                        let firstRequest = vault.Sync.RequestSync true
                        let secondRequest = vault.Sync.RequestSync true
                        vault.arc.Value.GetAssay("DiskAssay").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()

                        let save = promise {
                            let! result = vault.SaveArc()
                            saveFinished.Value <- true
                            return result
                        }

                        do! Promise.sleep 100
                        Vitest.expect(saveFinished.Value).toBe false

                        releaseScan ()
                        do! firstRequest
                        do! secondRequest

                        match! save with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        Vitest.expect(loadCalls.Value).toBe 1
                        Vitest.expect(modeDuringLoad.Value).toEqual ArcSyncMode.Syncing
                        Vitest.expect(saveFinishedDuringLoad.Value).toBe false
                        Vitest.expect(vault.arc.Value.GetAssay("OtherAssay").Title).toEqual (Some "Disk title")

                        let! savedArc = TestHelpers.loadArcAsync arcPath
                        Vitest.expect(savedArc.GetAssay("DiskAssay").Title).toEqual (Some "Local edit")
                    })
        )

        Vitest.test (
            "a failed first scan leaves memory unchanged and the next request runs",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"

                        let realScan = vault.Sync.DiskScan

                        vault.Sync.DiskScan <- fun _ _ -> promise { return raise (exn "Scan failed once.") }

                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.Sync.Mode = ArcSyncMode.Idle).toBe true
                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Old title")

                        vault.Sync.DiskScan <- realScan
                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Disk title")
                    })
        )

        Vitest.test (
            "a Save with an undetected external change to its own file keeps the external version",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        vault.arc.Value.GetAssay("DiskAssay").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        do! changeAssayOnDisk arcPath "DiskAssay" "External title"

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let! savedArc = TestHelpers.loadArcAsync arcPath
                        Vitest.expect(savedArc.GetAssay("DiskAssay").Title).toEqual (Some "External title")
                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "External title")
                        Vitest.expect(vault.arc.Value.hasInMemoryChanges ()).toBe false
                    })
        )

        Vitest.test (
            "a Save is refused when its file changed on disk and the sync fails",
            fun () ->
                withSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("AssayA", title = "Old title"))
                        arc.AddAssay(ArcAssay("AssayB", title = "Old title"))
                    )
                    (fun vault arcPath -> promise {
                        vault.arc.Value.GetAssay("AssayA").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        do! changeAssayOnDisk arcPath "AssayA" "External title"
                        do! Promise.sleep 20
                        let brokenPath = join [| arcPath; "assays/AssayB/isa.assay.xlsx" |]
                        let! brokenBytes = readFileBufferAsync brokenPath
                        do! writeWatcherTextFileAsync brokenPath "This is not a workbook."

                        match! vault.SaveArc() with
                        | Ok() -> failwith "The Save should be refused."
                        | Error error -> Vitest.expect(error.Message).toContain "assays/AssayA/isa.assay.xlsx"

                        Vitest.expect(vault.arc.Value.GetAssay("AssayA").Title).toEqual (Some "Local edit")
                        Vitest.expect(vault.arc.Value.hasInMemoryChanges ()).toBe true

                        do! TestHelpers.writeBufferAsync brokenPath brokenBytes
                        let! diskAssayA = readWorkbookTitleAsync arcPath "AssayA"
                        Vitest.expect(diskAssayA).toEqual (Some "External title")
                    })
        )

        Vitest.test (
            "a Save of unrelated entities still writes when the sync fails",
            fun () ->
                withSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("AssayA", title = "Old title"))
                        arc.AddAssay(ArcAssay("AssayB", title = "Old title"))
                    )
                    (fun vault arcPath -> promise {
                        vault.arc.Value.GetAssay("AssayA").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        let brokenPath = join [| arcPath; "assays/AssayB/isa.assay.xlsx" |]
                        let! brokenBytes = readFileBufferAsync brokenPath
                        do! writeWatcherTextFileAsync brokenPath "This is not a workbook."

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        do! TestHelpers.writeBufferAsync brokenPath brokenBytes
                        let! diskAssayA = readWorkbookTitleAsync arcPath "AssayA"
                        Vitest.expect(diskAssayA).toEqual (Some "Local edit")
                    })
        )

        Vitest.test (
            "a Save during a sync is refused",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        let loadStarted = ref false
                        let mutable releaseLoad = ignore

                        let loadGate =
                            JS.Constructors.Promise.Create(fun resolve _ -> releaseLoad <- fun () -> resolve ())

                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path -> promise {
                                loadStarted.Value <- true
                                do! loadGate
                                return! realLoad path
                            }

                        let sync = vault.Sync.RequestSync true
                        do! TestHelpers.waitForCondition "the load started" (fun () -> loadStarted.Value)

                        match! vault.SaveArc() with
                        | Ok() -> failwith "The Save should be refused while the sync loads."
                        | Error error -> Vitest.expect(error.Message).toContain "loading external changes"

                        releaseLoad ()
                        do! sync
                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Disk title")
                    })
        )

        Vitest.test (
            "a sync discards its result when the vault closes during the load",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        let knownBefore = vault.Sync.KnownDisk
                        let loadStarted = ref false
                        let mutable releaseLoad = ignore

                        let loadGate =
                            JS.Constructors.Promise.Create(fun resolve _ -> releaseLoad <- fun () -> resolve ())

                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path -> promise {
                                loadStarted.Value <- true
                                do! loadGate
                                return! realLoad path
                            }

                        let sync = vault.Sync.RequestSync true
                        do! TestHelpers.waitForCondition "the load started" (fun () -> loadStarted.Value)

                        vault.FileWatcher.ClearPendingState()
                        releaseLoad ()
                        do! sync

                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Old title")
                        Vitest.expect(vault.Sync.KnownDisk = knownBefore).toBe true
                    })
        )

        Vitest.test (
            "an external license change reaches memory and keeps the local edits",
            fun () ->
                withSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("DiskAssay", title = "Old title"))
                        arc.SetLicenseFulltext("old license")
                    )
                    (fun vault arcPath -> promise {
                        vault.arc.Value.GetAssay("DiskAssay").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()

                        do! Promise.sleep 20
                        do! writeWatcherTextFileAsync (join [| arcPath; "LICENSE" |]) "a new license text"

                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.arc.Value.License.Value.Content).toBe "a new license text"
                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Local edit")
                        Vitest.expect(vault.arc.Value.hasInMemoryChanges ()).toBe true
                    })
        )

        Vitest.test (
            "window focus request loads an external change while no watcher runs",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let windowState = createTestWindow (testWindowOptions 96)
                        let vault = ArcVault(windowState.Window)
                        vault.path <- Some arcPath
                        vault.SetArc loadedArc
                        do! TestHelpers.seedKnownDisk vault

                        // A pending restart keeps the focus handler from starting a real watcher.
                        vault.FileWatcher.RestartTimeout <- Some 0
                        ARC_VAULTS.OnCloseWindow(windowState.Window, vault, 96)

                        Vitest.expect(vault.FileWatcher.Watcher.IsNone).toBe true
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"

                        windowState.TriggerFocus()

                        do!
                            TestHelpers.waitForCondition
                                "the focus sync loaded the change"
                                (fun () -> vault.arc.Value.GetAssay("DiskAssay").Title = Some "Disk title")
                    })
        )

        Vitest.test (
            "a Git-like external operation that changes a workbook reaches memory",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath ->
                        vault.Sync.WithExternalOperationScope(
                            true,
                            fun () -> changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        )
                        |> Promise.map (fun () ->
                            Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Disk title")
                        )
                    )
        )

        Vitest.test (
            "a Save waiting for a sync writes the merged state and not the state from before",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        vault.arc.Value.GetAssay("DiskAssay").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        do! changeAssayOnDisk arcPath "DiskAssay" "External title"

                        let scanCalls = ref 0
                        let mutable releaseScan = ignore

                        let scanGate =
                            JS.Constructors.Promise.Create(fun resolve _ -> releaseScan <- fun () -> resolve ())

                        let realScan = vault.Sync.DiskScan

                        vault.Sync.DiskScan <-
                            fun caseInsensitive path -> promise {
                                scanCalls.Value <- scanCalls.Value + 1

                                if scanCalls.Value = 1 then
                                    do! scanGate

                                return! realScan caseInsensitive path
                            }

                        let sync = vault.Sync.RequestSync true
                        let save = vault.SaveArc()
                        releaseScan ()
                        do! sync

                        match! save with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let! diskTitle = readWorkbookTitleAsync arcPath "DiskAssay"
                        Vitest.expect(diskTitle).toEqual (Some "External title")
                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "External title")
                    })
        )

        Vitest.test (
            "a rename after an undetected external edit keeps that edit",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddAssay(ArcAssay("AssayA", title = "Old title")))
                    (fun arcPath -> promise {
                        let windowId = 8800
                        let vault = TestHelpers.registerVault windowId arcPath
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        vault.SetArc loadedArc
                        do! TestHelpers.seedKnownDisk vault
                        do! changeAssayOnDisk arcPath "AssayA" "External title"

                        try
                            let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent windowId)

                            let! renamed =
                                api.renamePath {
                                    relativePath = "assays/AssayA"
                                    newName = "AssayB"
                                }

                            Vitest.expect(renamed.IsOk).toBe true
                            Vitest.expect(vault.arc.Value.GetAssay("AssayB").Title).toEqual (Some "External title")

                            match! vault.SaveArc() with
                            | Error error -> failwith error.Message
                            | Ok() -> ()

                            let! diskTitle = readWorkbookTitleAsync arcPath "AssayB"
                            Vitest.expect(diskTitle).toEqual (Some "External title")
                        finally
                            ARC_VAULTS.Vaults.Remove windowId |> ignore
                            resetElectronMock ()
                    })
        )

        Vitest.test (
            "during a root rename other callers wait or are refused",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault _ -> promise {
                        let renameGate, releaseRename = TestHelpers.deferred ()

                        let rename =
                            vault.Sync.TryRunRootRename(fun () -> promise {
                                do! renameGate
                                return Ok()
                            })

                        Vitest.expect(vault.Sync.Mode).toEqual ArcSyncMode.RootRename
                        Vitest.expect(vault.Sync.IsBusyWriting).toBe true

                        let externalStarted = ref false
                        let ownWriteStarted = ref false

                        let externalScope =
                            vault.Sync.WithExternalOperationScope(
                                announce = false,
                                operation = fun () -> promise { externalStarted.Value <- true }
                            )

                        let ownWrite =
                            vault.Sync.WithOwnWriteScope(
                                exclusive = false,
                                operation =
                                    fun () -> promise {
                                        ownWriteStarted.Value <- true
                                        return Ok()
                                    }
                            )

                        let! exclusiveWrite =
                            vault.Sync.WithOwnWriteScope(
                                exclusive = true,
                                operation = (fun () -> promise { return Ok() })
                            )

                        Vitest.expect(exclusiveWrite.IsError).toBe true
                        do! vault.Sync.RequestSync true
                        do! Promise.sleep 50

                        Vitest.expect(externalStarted.Value).toBe false
                        Vitest.expect(ownWriteStarted.Value).toBe false

                        releaseRename ()
                        let! _ = rename
                        do! externalScope
                        let! _ = ownWrite

                        do!
                            TestHelpers.waitForCondition
                                "the vault is idle"
                                (fun () -> vault.Sync.Mode = ArcSyncMode.Idle)

                        Vitest.expect(externalStarted.Value).toBe true
                        Vitest.expect(ownWriteStarted.Value).toBe true
                    })
        )

        Vitest.test (
            "a root rename during a sync is refused and the sync finishes",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        let loadGate, releaseLoad = TestHelpers.deferred ()
                        let loadStarted = ref false
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path -> promise {
                                loadStarted.Value <- true
                                do! loadGate
                                return! realLoad path
                            }

                        let sync = vault.Sync.RequestSync true
                        do! TestHelpers.waitForCondition "the load started" (fun () -> loadStarted.Value)

                        match! vault.RenameOpenArcRoot "renamed-during-sync" with
                        | Ok _ -> failwith "The rename should be refused while the sync loads."
                        | Error error -> Vitest.expect(error.Message).toContain "still writing"

                        Vitest.expect(vault.path).toEqual (Some arcPath)

                        releaseLoad ()
                        do! sync

                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Disk title")
                    })
        )

        Vitest.test (
            "a root rename during a check discards the check and renames",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-rename-during-check-"
                    "RenameDuringCheckArc"
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun arcPath -> promise {
                        let targetPath =
                            join [| dirname arcPath; "renamed-during-check" |] |> PathHelpers.normalizePath

                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath
                        vault.SetArc loadedArc
                        do! TestHelpers.seedKnownDisk vault
                        do! changeAssayOnDisk arcPath "DiskAssay" "External title"

                        let loadedPaths = ResizeArray<string>()
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path ->
                                loadedPaths.Add path
                                realLoad path

                        let scanGate, releaseScan = TestHelpers.deferred ()
                        let scanCalls = ref 0
                        let realScan = vault.Sync.DiskScan

                        vault.Sync.DiskScan <-
                            fun caseInsensitive path -> promise {
                                scanCalls.Value <- scanCalls.Value + 1

                                if scanCalls.Value = 1 then
                                    do! scanGate

                                return! realScan caseInsensitive path
                            }

                        let check = vault.Sync.RequestSync true
                        let rename = vault.RenameOpenArcRoot "renamed-during-check"
                        do! Promise.sleep 100

                        releaseScan ()
                        do! check

                        match! rename with
                        | Error error -> failwith error.Message
                        | Ok renamedPath -> Vitest.expect(renamedPath).toBe targetPath

                        do!
                            TestHelpers.waitForCondition
                                "the external change loads from the renamed folder"
                                (fun () -> vault.arc.Value.GetAssay("DiskAssay").Title = Some "External title")

                        do!
                            TestHelpers.waitForCondition
                                "the vault is idle"
                                (fun () -> vault.Sync.Mode = ArcSyncMode.Idle)

                        Vitest.expect(vault.path).toEqual (Some targetPath)
                        // The check saw the change, but its root moved. Only the sync after the rename loads it.
                        Vitest.expect(loadedPaths.ToArray()).toEqual [| targetPath |]
                    })
        )

        Vitest.test (
            "a file that changes during a failed sync is not overwritten by the Save",
            fun () ->
                withSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("AssayB", title = "Old title"))
                        arc.AddAssay(ArcAssay("AssayC", title = "Old title"))
                    )
                    (fun vault arcPath -> promise {
                        let workbookC = join [| arcPath; "assays/AssayC/isa.assay.xlsx" |]
                        let brokenPath = join [| arcPath; "assays/AssayB/isa.assay.xlsx" |]
                        let! originalC = readFileBufferAsync workbookC
                        let! originalB = readFileBufferAsync brokenPath

                        // The external version of C is prepared first, because a broken B stops the helpers from loading the ARC.
                        do! changeAssayOnDisk arcPath "AssayC" "External title"
                        let! externalC = readFileBufferAsync workbookC
                        do! TestHelpers.writeBufferAsync workbookC originalC
                        do! TestHelpers.seedKnownDisk vault

                        vault.arc.Value.GetAssay("AssayC").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        do! Promise.sleep 20
                        do! writeWatcherTextFileAsync brokenPath "This is not a workbook."

                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path -> promise {
                                do! Promise.sleep 20
                                do! TestHelpers.writeBufferAsync workbookC externalC
                                return! realLoad path
                            }

                        match! vault.SaveArc() with
                        | Ok() -> failwith "The Save should be refused."
                        | Error error -> Vitest.expect(error.Message).toContain "assays/AssayC/isa.assay.xlsx"

                        do! TestHelpers.writeBufferAsync brokenPath originalB
                        let! diskTitle = readWorkbookTitleAsync arcPath "AssayC"
                        Vitest.expect(diskTitle).toEqual (Some "External title")
                    })
        )

        Vitest.test (
            "a refused Save requests no new sync",
            fun () ->
                withSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("AssayA", title = "Old title"))
                        arc.AddAssay(ArcAssay("AssayB", title = "Old title"))
                    )
                    (fun vault arcPath -> promise {
                        vault.arc.Value.GetAssay("AssayA").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        do! changeAssayOnDisk arcPath "AssayA" "External title"
                        do! Promise.sleep 20
                        let brokenPath = join [| arcPath; "assays/AssayB/isa.assay.xlsx" |]
                        do! writeWatcherTextFileAsync brokenPath "This is not a workbook."
                        let loadCalls = countLoads vault

                        match! vault.SaveArc() with
                        | Ok() -> failwith "The Save should be refused."
                        | Error _ -> ()

                        do! Promise.sleep 100
                        Vitest.expect(loadCalls.Value).toBe 1
                    })
        )

        Vitest.test (
            "a case-only rename on disk leaves one entity under the new name after a merge",
            fun () ->
                let arcLocal = ARC("CaseRenameArc")
                arcLocal.AddAssay(ArcAssay("AssayOne"))
                arcLocal.AddAssay(ArcAssay("Other", title = "Old title"))
                arcLocal.GetUpdateContracts() |> ignore
                arcLocal.GetAssay("Other").Title <- Some "Local edit"

                let arcRemote = ARC("CaseRenameArc")
                arcRemote.AddAssay(ArcAssay("assayone"))
                arcRemote.AddAssay(ArcAssay("Other", title = "Old title"))
                arcRemote.GetUpdateContracts() |> ignore

                let events: FileEvent list = [
                    {
                        EventName = EventName.Unlink
                        Path = "assays/AssayOne/isa.assay.xlsx"
                    }
                    {
                        EventName = EventName.Add
                        Path = "assays/assayone/isa.assay.xlsx"
                    }
                ]

                let merged = ARC.merge arcLocal arcRemote events

                Vitest.expect(merged.ContainsAssay("assayone")).toBe true
                Vitest.expect(merged.ContainsAssay("AssayOne")).toBe false
                Vitest.expect(merged.AssayCount).toBe 2
                Vitest.expect(merged.GetAssay("Other").Title).toEqual (Some "Local edit")
        )

        Vitest.test (
            "an external removal keeps the registrations of the removed assay in the dirty branch",
            fun () ->
                withSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("AssayA", title = "Old title"))
                        arc.AddAssay(ArcAssay("AssayB"))
                        let study = ArcStudy("StudyS")
                        study.RegisterAssay "AssayB"
                        arc.AddStudy study
                    )
                    (fun vault arcPath -> promise {
                        vault.arc.Value.GetAssay("AssayA").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        do! Promise.sleep 20

                        do!
                            rmAsync
                                (join [| arcPath; "assays"; "AssayB" |])
                                (RmOptions(recursive = true, force = true))

                        do! vault.Sync.RequestSync true

                        let study = vault.arc.Value.GetStudy "StudyS"
                        Vitest.expect(vault.arc.Value.ContainsAssay("AssayB")).toBe false
                        Vitest.expect(study.RegisteredAssayIdentifiers |> Seq.contains "AssayB").toBe true
                        Vitest.expect(study.hasInMemoryChanges ()).toBe false
                        Vitest.expect(vault.arc.Value.GetAssay("AssayA").hasInMemoryChanges ()).toBe true
                    })
        )

        // LoadArc scans before it loads, so the known versions are never newer than memory. A change after the scan
        // shows as a difference in the first sync. A change as the scan starts is in the initial load. A load that ran
        // before the scan would miss that change, and the first sync would find no difference.
        for name, changeBeforeScan in
            [
                "a change between the scan and the initial load still loads in the first sync", false
                "a change as the initial scan starts is in the initial load and the first sync loads nothing", true
            ] do
            Vitest.test (
                name,
                fun () ->
                    withTempArc
                        (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                        (fun arcPath -> promise {
                            let vault = ArcVault(TestHelpers.testWindow ())
                            vault.path <- Some arcPath
                            let scanCalls = ref 0
                            let realScan = vault.Sync.DiskScan

                            vault.Sync.DiskScan <-
                                fun caseInsensitive path -> promise {
                                    scanCalls.Value <- scanCalls.Value + 1

                                    if scanCalls.Value = 1 && changeBeforeScan then
                                        do! changeAssayOnDisk arcPath "DiskAssay" "Changed on disk"

                                    let! snapshot = realScan caseInsensitive path

                                    if scanCalls.Value = 1 && not changeBeforeScan then
                                        do! changeAssayOnDisk arcPath "DiskAssay" "Changed on disk"

                                    return snapshot
                                }

                            do! vault.LoadArc()
                            let loadCalls = countLoads vault

                            do! vault.Sync.RequestSync true

                            Vitest.expect(loadCalls.Value).toBe (if changeBeforeScan then 0 else 1)

                            Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Changed on disk")
                        })
            )

        Vitest.test (
            "a change after the initial load loads in the next sync",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun arcPath -> promise {
                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath
                        do! vault.LoadArc()
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"

                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Disk title")
                    })
        )

        Vitest.test (
            "a failed Save leaves the known files unchanged and a retry writes the edit",
            TestOptions(skip = TestHelpers.runsAsRoot ()),
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("SavedAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        let workbookPath = join [| arcPath; "assays/SavedAssay/isa.assay.xlsx" |]
                        vault.arc.Value.GetAssay("SavedAssay").Title <- Some "Edited title"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        let knownBefore = vault.Sync.KnownDisk

                        do! TestHelpers.chmodAsync (workbookPath, 0o444)

                        do!
                            withAsyncCleanup
                                (fun () -> TestHelpers.chmodAsync (workbookPath, 0o666))
                                (fun () -> promise {
                                    match! vault.SaveArc() with
                                    | Ok() -> failwith "The Save should fail while the workbook is read-only."
                                    | Error _ -> ()

                                    Vitest.expect(vault.Sync.KnownDisk = knownBefore).toBe true
                                    Vitest.expect(vault.arc.Value.hasInMemoryChanges ()).toBe true
                                })

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let! diskTitle = readWorkbookTitleAsync arcPath "SavedAssay"
                        Vitest.expect(diskTitle).toEqual (Some "Edited title")
                    })
        )

        Vitest.test (
            "a partly failed Save loads what it wrote and keeps the rest unsaved",
            TestOptions(skip = TestHelpers.runsAsRoot ()),
            fun () ->
                withSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("AssayA", title = "Old title"))
                        arc.AddAssay(ArcAssay("AssayB", title = "Old title"))
                    )
                    (fun vault arcPath -> promise {
                        let lockedPath = join [| arcPath; "assays/AssayB/isa.assay.xlsx" |]
                        vault.arc.Value.GetAssay("AssayA").Title <- Some "Edit A"
                        vault.arc.Value.GetAssay("AssayB").Title <- Some "Edit B"
                        vault.RefreshHasUnsavedArcChangesFlag()

                        do! TestHelpers.chmodAsync (lockedPath, 0o444)

                        do!
                            withAsyncCleanup
                                (fun () -> TestHelpers.chmodAsync (lockedPath, 0o666))
                                (fun () -> promise {
                                    match! vault.SaveArc() with
                                    | Ok() -> failwith "The Save should fail while one workbook is read-only."
                                    | Error _ -> ()

                                    do!
                                        TestHelpers.waitForCondition
                                            "the sync loaded the written workbook"
                                            (fun () ->
                                                vault.Sync.Mode = ArcSyncMode.Idle
                                                && not (vault.arc.Value.GetAssay("AssayA").hasInMemoryChanges ())
                                            )

                                    Vitest.expect(vault.arc.Value.GetAssay("AssayA").Title).toEqual (Some "Edit A")
                                    Vitest.expect(vault.arc.Value.GetAssay("AssayB").Title).toEqual (Some "Edit B")
                                    Vitest.expect(vault.arc.Value.GetAssay("AssayB").hasInMemoryChanges ()).toBe true
                                })

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let! diskTitle = readWorkbookTitleAsync arcPath "AssayB"
                        Vitest.expect(diskTitle).toEqual (Some "Edit B")
                    })
        )

        Vitest.test (
            "external operations wait during a sync and during an own write",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        let loadGate, releaseLoad = TestHelpers.deferred ()
                        let loadStarted = ref false
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path -> promise {
                                loadStarted.Value <- true
                                do! loadGate
                                return! realLoad path
                            }

                        let sync = vault.Sync.RequestSync true
                        do! TestHelpers.waitForCondition "the load started" (fun () -> loadStarted.Value)

                        let titleWhenStarted = ref None
                        let started = ref false

                        let duringSync =
                            vault.Sync.WithExternalOperationScope(
                                announce = false,
                                operation =
                                    fun () -> promise {
                                        started.Value <- true
                                        titleWhenStarted.Value <- vault.arc.Value.GetAssay("DiskAssay").Title
                                    }
                            )

                        do! Promise.sleep 50
                        Vitest.expect(started.Value).toBe false

                        releaseLoad ()
                        do! sync
                        do! duringSync

                        Vitest.expect(titleWhenStarted.Value).toEqual (Some "Disk title")

                        let writeGate, releaseWrite = TestHelpers.deferred ()
                        let writeFinished = ref false

                        let write =
                            vault.Sync.WithOwnWriteScope(
                                exclusive = false,
                                operation =
                                    fun () -> promise {
                                        do! writeGate
                                        writeFinished.Value <- true
                                        return Ok()
                                    }
                            )

                        let writeFinishedWhenStarted = ref false
                        let startedDuringWrite = ref false

                        let duringWrite =
                            vault.Sync.WithExternalOperationScope(
                                announce = false,
                                operation =
                                    fun () -> promise {
                                        startedDuringWrite.Value <- true
                                        writeFinishedWhenStarted.Value <- writeFinished.Value
                                    }
                            )

                        do! Promise.sleep 50
                        Vitest.expect(startedDuringWrite.Value).toBe false

                        releaseWrite ()
                        let! _ = write
                        do! duringWrite

                        Vitest.expect(writeFinishedWhenStarted.Value).toBe true
                    })
        )

        Vitest.test (
            "a rename that starts during a Git operation waits until it ends and its write counts as own",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        let loadCalls = countLoads vault
                        let gate, releaseGate = TestHelpers.deferred ()
                        let writeRan = ref false

                        let external =
                            vault.Sync.WithExternalOperationScope(announce = false, operation = (fun () -> gate))

                        let write =
                            vault.Sync.WithOwnWriteScope(
                                exclusive = false,
                                operation =
                                    fun () -> promise {
                                        writeRan.Value <- true
                                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                                        return Ok()
                                    }
                            )

                        do! Promise.sleep 50
                        Vitest.expect(writeRan.Value).toBe false

                        releaseGate ()
                        do! external
                        let! written = write
                        Vitest.expect(written.IsOk).toBe true

                        do!
                            TestHelpers.waitForCondition
                                "the vault is idle"
                                (fun () -> vault.Sync.Mode = ArcSyncMode.Idle)

                        Vitest.expect(loadCalls.Value).toBe 0
                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Old title")
                    })
        )

        Vitest.test (
            "a DataMap delete that waits for a Git operation loads the operation's change to its workbook first",
            fun () ->
                withSyncVault
                    (fun arc ->
                        let assay = ArcAssay("A", title = "Old title")
                        let dataMap = Datamap.init ()
                        dataMap.DataContexts.Add(DataContext(name = "row.csv"))
                        assay.Datamap <- Some dataMap
                        arc.AddAssay assay
                    )
                    (fun vault arcPath -> promise {
                        let gate, releaseGate = TestHelpers.deferred ()
                        let changed, markChanged = TestHelpers.deferred ()

                        let external =
                            vault.Sync.WithExternalOperationScope(
                                announce = false,
                                operation =
                                    fun () -> promise {
                                        do! changeAssayOnDisk arcPath "A" "Pulled title"
                                        markChanged ()
                                        do! gate
                                    }
                            )

                        do! changed

                        let dataMapPath = "assays/A/isa.datamap.xlsx"

                        let parentInfo =
                            match DatamapParentInfo.tryFromPath dataMapPath with
                            | Some info -> info
                            | None -> failwith "Expected parent info."

                        let deletion = ArcDeleteHelper.deleteDataMapInVault vault dataMapPath parentInfo

                        releaseGate ()
                        do! external
                        let! deleted = deletion

                        do!
                            TestHelpers.waitForCondition
                                "the vault is idle"
                                (fun () -> vault.Sync.Mode = ArcSyncMode.Idle)

                        Vitest.expect(deleted.IsOk).toBe true
                        Vitest.expect(vault.arc.Value.GetAssay("A").Title).toEqual (Some "Pulled title")
                        Vitest.expect(vault.arc.Value.GetAssay("A").Datamap.IsNone).toBe true

                        let! dataMapExists = TestHelpers.pathExistsAsync (join [| arcPath; dataMapPath |])
                        Vitest.expect(dataMapExists).toBe false

                        let! diskTitle = readWorkbookTitleAsync arcPath "A"
                        Vitest.expect(diskTitle).toEqual (Some "Pulled title")
                    })
        )
)

Vitest.describe (
    "watcher merge validation",
    fun () ->
        Vitest.test (
            "an external folder delete removes the entity and a restored file keeps the other",
            fun () ->
                withSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("A1"))
                        arc.AddAssay(ArcAssay("A2"))
                    )
                    (fun vault arcPath -> promise {
                        let a1Folder = join [| arcPath; "assays"; "A1" |]
                        let a2Folder = join [| arcPath; "assays"; "A2" |]
                        do! rmAsync a1Folder (RmOptions(recursive = true, force = true))
                        do! rmAsync a2Folder (RmOptions(recursive = true, force = true))
                        do! Promise.sleep 20

                        let persistedArc = ARC("WatcherMergeValidationArc")
                        persistedArc.AddAssay(ArcAssay("A1"))

                        match! persistedArc.TryWriteAsyncArcitisa arcPath with
                        | Error _ -> return failwith "Could not recreate the canonical A1 file."
                        | Ok _ -> ()

                        do! mkdirWatcherDirectoryAsync a2Folder

                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.arc.Value.ContainsAssay("A1")).toBe (true)
                        Vitest.expect(vault.arc.Value.ContainsAssay("A2")).toBe (false)
                    })
        )

        Vitest.test (
            "overlapping tree updates keep both entries",
            fun () ->
                withTempArc
                    ignore
                    (fun arcPath -> promise {
                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath

                        do! vault.FileTree.EnqueueScan()

                        let firstPath = join [| arcPath; "tree-first.txt" |]
                        let secondPath = join [| arcPath; "tree-second.txt" |]
                        do! writeWatcherTextFileAsync firstPath "first"
                        do! writeWatcherTextFileAsync secondPath "second"

                        let firstUpdate =
                            vault.FileWatcher.ApplyWatcherFileTreeEvents [
                                watcherEvent arcPath "add" "tree-first.txt"
                            ]

                        let secondUpdate =
                            vault.FileWatcher.ApplyWatcherFileTreeEvents [
                                watcherEvent arcPath "add" "tree-second.txt"
                            ]

                        do! firstUpdate
                        do! secondUpdate

                        Vitest.expect((vault.FileTree.Writer.Tree.TryFind(firstPath)).IsSome).toBe (true)
                        Vitest.expect((vault.FileTree.Writer.Tree.TryFind(secondPath)).IsSome).toBe (true)
                    })
        )

        Vitest.test (
            "the reload waits for an open write scope and loads the change after it",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Changed on disk"

                        let loadCalls = ref 0
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path ->
                                loadCalls.Value <- loadCalls.Value + 1
                                realLoad path

                        let loadingChanges = ResizeArray<bool>()

                        let handleFileEvent = vault.FileWatcher.FileEventController loadingChanges.Add

                        handleFileEvent "change" (join [| arcPath; "assays/DiskAssay/isa.assay.xlsx" |])

                        let mutable releaseWrite = ignore

                        let writeGate =
                            JS.Constructors.Promise.Create(fun resolve _ -> releaseWrite <- fun () -> resolve (Ok()))

                        let writeScope = vault.Sync.WithOwnWriteScope(false, fun () -> writeGate)

                        do! Promise.sleep 700
                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Old title")
                        Vitest.expect(loadCalls.Value).toBe 0

                        releaseWrite ()
                        let! _ = writeScope
                        do! expectWatcherAssayTitle vault "Changed on disk"

                        do! waitForWatcherIdle loadingChanges
                        Vitest.expect(vault.FileWatcher.PendingEvents.Count).toBe (0)
                        Vitest.expect(loadingChanges.[loadingChanges.Count - 1]).toBe (false)
                    })
        )

        Vitest.test (
            "an event during an open write scope publishes the tree at once and loads the ARC after the write",
            fun () ->
                withSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun vault arcPath -> promise {
                        do! vault.FileTree.EnqueueScan()
                        do! changeAssayOnDisk arcPath "DiskAssay" "Changed on disk"

                        let treeEntryPath = join [| arcPath; "watcher-deferred-tree.txt" |]
                        do! writeWatcherTextFileAsync treeEntryPath "tree entry"

                        let loadingChanges = ResizeArray<bool>()

                        let handleFileEvent = vault.FileWatcher.FileEventController loadingChanges.Add

                        handleFileEvent "change" (join [| arcPath; "assays/DiskAssay/isa.assay.xlsx" |])
                        handleFileEvent "add" treeEntryPath

                        let mutable releaseWrite = ignore

                        let writeGate =
                            JS.Constructors.Promise.Create(fun resolve _ -> releaseWrite <- fun () -> resolve (Ok()))

                        let writeScope = vault.Sync.WithOwnWriteScope(false, fun () -> writeGate)

                        try
                            // Watcher events carry normalized paths, so the tree key uses forward slashes.
                            let treeHasEntry () =
                                let expectedKey = PathHelpers.normalizePath treeEntryPath

                                vault.FileTree.Writer.Tree.Entries
                                |> Seq.exists (fun entry -> PathHelpers.normalizePath entry.path = expectedKey)

                            do! TestHelpers.waitForCondition "the tree shows the new file" treeHasEntry
                            Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Old title")
                        finally
                            releaseWrite ()

                        let! _ = writeScope
                        do! expectWatcherAssayTitle vault "Changed on disk"
                    })
        )

        Vitest.test (
            "a tree unlink for a path that exists again keeps the entry",
            fun () ->
                withTempArc
                    ignore
                    (fun arcPath -> promise {
                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath

                        do! vault.FileTree.EnqueueScan()

                        let filePath = join [| arcPath; "tree-kept.txt" |]
                        do! writeWatcherTextFileAsync filePath "kept"

                        do! vault.FileWatcher.ApplyWatcherFileTreeEvents [ watcherEvent arcPath "add" "tree-kept.txt" ]
                        Vitest.expect((vault.FileTree.Writer.Tree.TryFind(filePath)).IsSome).toBe (true)

                        do!
                            vault.FileWatcher.ApplyWatcherFileTreeEvents [
                                watcherEvent arcPath "unlink" "tree-kept.txt"
                            ]

                        Vitest.expect((vault.FileTree.Writer.Tree.TryFind(filePath)).IsSome).toBe (true)

                        do! rmAsync filePath (RmOptions(force = true))

                        do!
                            vault.FileWatcher.ApplyWatcherFileTreeEvents [
                                watcherEvent arcPath "unlink" "tree-kept.txt"
                            ]

                        Vitest.expect((vault.FileTree.Writer.Tree.TryFind(filePath)).IsSome).toBe (false)
                    })
        )

        Vitest.test (
            "a watcher change event of a structural file pushes its size and time",
            fun () ->
                withTempArc
                    ignore
                    (fun arcPath -> promise {
                        let windowState = createTestWindow (testWindowOptions 90)
                        let vault = ArcVault(windowState.Window)
                        vault.path <- Some arcPath
                        do! vault.FileTree.EnqueueScan()

                        do!
                            vault.FileWatcher.ApplyWatcherFileTreeEvents [
                                watcherEvent arcPath "change" "isa.investigation.xlsx"
                                watcherEvent arcPath "add" "isa.investigation.xlsx"
                            ]

                        let contentMessages =
                            windowState.SentMessages
                            |> Seq.map (fun args -> emitJsExpr args "JSON.stringify($0)": string)
                            |> Seq.filter (fun text -> text.Contains "fileContentChanged")
                            |> Seq.toArray

                        Vitest.expect(contentMessages.Length).toBe 1
                        Vitest.expect(contentMessages.[0].Contains "isa.investigation.xlsx").toBe true
                        Vitest.expect(contentMessages.[0].Contains "sizeBytes").toBe true
                        Vitest.expect(contentMessages.[0].Contains "mtimeMs").toBe true
                    })
        )

        Vitest.test (
            "a watcher add event pushes no content change",
            fun () ->
                withTempArc
                    ignore
                    (fun arcPath -> promise {
                        let windowState = createTestWindow (testWindowOptions 144)
                        let vault = ArcVault(windowState.Window)
                        vault.path <- Some arcPath
                        do! vault.FileTree.EnqueueScan()
                        do! writeWatcherTextFileAsync (join [| arcPath; "tree-added.txt" |]) "added"

                        do!
                            vault.FileWatcher.ApplyWatcherFileTreeEvents [
                                watcherEvent arcPath "add" "tree-added.txt"
                            ]

                        Vitest.expect(sentMessageTexts windowState "fileContentChanged").toEqual [||]
                    })
        )

        Vitest.test (
            "a job that changes a zone and a new entity folder pushes one update with the zone first",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddAssay(ArcAssay("A1")))
                    (fun arcPath -> promise {
                        let windowState = createTestWindow (testWindowOptions 91)
                        let vault = ArcVault(windowState.Window)
                        vault.path <- Some arcPath
                        do! vault.FileTree.EnqueueScan()

                        do! mkdirWatcherDirectoryAsync (join [| arcPath; "assays"; "A9"; "dataset" |])
                        do! writeWatcherTextFileAsync (join [| arcPath; "assays"; "A9"; "isa.assay.xlsx" |]) "x"

                        // The entity folder is listed before its zone.
                        do!
                            vault.FileTree.EnqueueDirectoriesReconcile [|
                                join [| arcPath; "assays"; "A9" |]
                                join [| arcPath; "assays" |]
                            |]

                        let updates =
                            windowState.SentMessages
                            |> Seq.map (fun args -> emitJsExpr args "JSON.stringify($0)": string)
                            |> Seq.filter (fun text -> text.Contains "fileTreeDirectoryUpdate")
                            |> Seq.toArray

                        Vitest.expect(updates.Length).toBe 1
                        let zone = updates.[0].IndexOf "\"directoryPath\":\"assays\""
                        let entity = updates.[0].IndexOf "\"directoryPath\":\"assays/A9\""
                        Vitest.expect(zone >= 0).toBe true
                        Vitest.expect(entity > zone).toBe true
                        Vitest.expect(updates.[0].Contains "assays/A9/isa.assay.xlsx").toBe true
                    })
        )

        Vitest.test (
            "a file watcher start after the window is gone leaves no watcher behind",
            fun () ->
                withTempArc
                    ignore
                    (fun arcPath -> promise {
                        let windowState =
                            createTestWindow {
                                testWindowOptions 92 with
                                    InitiallyDestroyed = true
                            }

                        let vault = ArcVault(windowState.Window)
                        vault.path <- Some arcPath

                        let! outcome = vault.FileWatcher.StartAsync()

                        Vitest.expect(outcome).toEqual FileWatcherStartOutcome.Stopped
                        Vitest.expect(vault.FileWatcher.Watcher.IsNone).toBe true
                    })
        )

        Vitest.test (
            "a change of the watcher state is pushed to the renderer",
            fun () ->
                withTempArc
                    ignore
                    (fun arcPath -> promise {
                        let windowState = createTestWindow (testWindowOptions 95)
                        let vault = ArcVault(windowState.Window)
                        vault.path <- Some arcPath

                        vault.FileWatcher.State <- FileWatcherState.Unavailable "ENOSPC: no watches left"
                        vault.FileWatcher.State <- FileWatcherState.Running

                        let pushes =
                            windowState.SentMessages
                            |> Seq.map (fun args -> emitJsExpr args "JSON.stringify($0)": string)
                            |> Seq.filter (fun text -> text.Contains "fileWatcherStateChanged")
                            |> Seq.toArray

                        Vitest.expect(pushes.Length).toBe 2
                        Vitest.expect(pushes.[0].Contains "unavailable").toBe true
                        Vitest.expect(pushes.[0].Contains "ENOSPC").toBe true
                        Vitest.expect(pushes.[1].Contains "running").toBe true
                    })
        )

        Vitest.test (
            "a tree update queued before a state reset does not publish",
            fun () ->
                withTempArc
                    ignore
                    (fun arcPath -> promise {
                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath

                        do! vault.FileTree.EnqueueScan()

                        let filePath = join [| arcPath; "tree-reset.txt" |]
                        do! writeWatcherTextFileAsync filePath "reset"

                        let mutable releaseTail = ignore

                        let tailGate =
                            JS.Constructors.Promise.Create(fun resolve _ -> releaseTail <- fun () -> resolve ())

                        // The update waits behind the tail while the pending state is reset.
                        vault.FileTree.Writer.Enqueue(fun _ -> promise {
                            do! tailGate
                            return [||]
                        })
                        |> ignore

                        let update =
                            vault.FileWatcher.ApplyWatcherFileTreeEvents [
                                watcherEvent arcPath "add" "tree-reset.txt"
                            ]

                        vault.FileWatcher.ClearPendingState()
                        releaseTail ()
                        do! update

                        Vitest.expect((vault.FileTree.Writer.Tree.TryFind(filePath)).IsSome).toBe (false)
                    })
        )
)

let private lifecycleTestWindow id isDestroyed onSend =
    // The remoting proxy calls webContents.send with channel and payload arguments.
    // Discard those transport details so lifecycle tests only observe whether a send occurred.
    let send: obj = emitJsExpr onSend "((..._args) => $0())"

    // ArcVault only needs this subset of BrowserWindow for lifecycle broadcasts. Keeping the
    // fixture minimal avoids constructing a real Electron window in the Vitest environment.
    createObj [
        "id" ==> id
        "isDestroyed" ==> (fun () -> isDestroyed)
        "webContents"
        ==> createObj [
            "send" ==> send
            "isDestroyed" ==> (fun () -> isDestroyed)
        ]
    ]
    |> unbox<BrowserWindow>

let private mkdirRecursiveAsync (directoryPath: string) = promise {
    let! _ = mkdirAsync directoryPath (MkdirOptions(recursive = true))
    return ()
}

let private writeTextFileAsync (filePath: string) (content: string) =
    writeFileAsync filePath content TextEncoding.Utf8

let private arctrlDefaultGitignoreContent () =
    match ARCtrl.Contract.Git.gitignoreContract.DTO with
    | Some(ARCtrl.Contract.DTO.Text content) -> content
    | _ -> failwith "ARCtrl default .gitignore contract does not contain text content."

let private addDataMapToAllEntityTypes (arc: ARC) =
    let study = ArcStudy("Study With DataMap")
    study.Datamap <- Some(Datamap.init ())
    arc.AddStudy(study)

    let assay = ArcAssay("Assay With DataMap")
    assay.Datamap <- Some(Datamap.init ())
    arc.AddAssay(assay)

    let workflow = ArcWorkflow("Workflow With DataMap")
    workflow.Datamap <- Some(Datamap.init ())
    arc.AddWorkflow(workflow)

    let run = ArcRun("Run With DataMap")
    run.Datamap <- Some(Datamap.init ())
    arc.AddRun(run)

let private tryGetDirtyStateMessage (args: obj array) =
    if args.Length = 2 && (string args.[0]).Contains("arcUnsavedChangesUpdate") then
        Some(unbox<bool> args.[1])
    else
        None

let private isPathChangeMessage (args: obj array) =
    args.Length > 0 && (string args.[0]).Contains("pathChange")

let private isFileTreeMessage (args: obj array) =
    args.Length > 0 && (string args.[0]).Contains("fileTreeDirectoryUpdate")

Vitest.describe (
    "ArcVault",
    fun () ->
        Vitest.afterEach (fun () -> resetElectronMock ())

        Vitest.test (
            "BrowserWindow factory preserves title property descriptors",
            fun () ->
                let mutable writtenTitle = ""
                let factoryWindow = createObj []

                emitJsExpr
                    (factoryWindow, fun (value: string) -> writtenTitle <- value)
                    "Object.defineProperty($0, 'title', { configurable: true, get: () => '', set: value => $1(value) })"
                |> ignore

                setBrowserWindowFactory (fun _ -> factoryWindow)

                let window = BrowserWindow()
                window.title <- "Descriptor-preserving title"

                Vitest.expect(writtenTitle).toBe ("Descriptor-preserving title")
        )

        Vitest.test (
            "recent ARC broadcasts skip windows destroyed during simultaneous shutdown",
            fun () ->
                let mutable aliveWindowSendCount = 0

                let aliveWindow =
                    (createTestWindow {
                        testWindowOptions 1 with
                            OnSend = fun _ -> aliveWindowSendCount <- aliveWindowSendCount + 1
                    })
                        .Window

                let destroyedWindow =
                    (createTestWindow {
                        testWindowOptions 2 with
                            InitiallyDestroyed = true
                            OnSend = fun _ -> failwith "Destroyed window received an IPC message."
                    })
                        .Window

                let vaults = ArcVaults()
                vaults.Vaults.Add(aliveWindow.id, ArcVault(aliveWindow))
                vaults.Vaults.Add(destroyedWindow.id, ArcVault(destroyedWindow))

                vaults.BroadcastRecentARCs()

                Vitest.expect(aliveWindowSendCount).toBe (1)
        )

        Vitest.test (
            "RegisterVault cleans up when renderer loading fails",
            fun () -> promise {
                let windowId = 11
                let loadError = exn "Expected renderer load failure"

                let windowState =
                    createTestWindow {
                        testWindowOptions windowId with
                            LoadBehavior = FailLoadWith loadError
                    }

                setBrowserWindowFactory (fun _ -> windowState.Window :> obj)

                let vaults = ArcVaults()
                let mutable windowWasAliveWhenFailureWasReported = false

                do!
                    expectRegistrationLoadFailure
                        loadError
                        vaults
                        windowId
                        windowState.IsDestroyed
                        (fun () ->
                            vaults.RegisterVault(
                                onFailureBeforeCleanup =
                                    fun _ -> windowWasAliveWhenFailureWasReported <- not (windowState.IsDestroyed())
                            )
                        )

                Vitest.expect(windowWasAliveWhenFailureWasReported).toBe (true)
            }
        )

        Vitest.test (
            "RegisterVault shows a successfully loaded renderer and keeps its vault registered",
            fun () -> promise {
                let windowId = 14
                let mutable constructorOptions: obj option = None

                let windowState = createTestWindow (testWindowOptions windowId)

                setBrowserWindowFactory (fun options ->
                    constructorOptions <- Some options
                    windowState.Window :> obj
                )

                let vaults = ArcVaults()
                let! registeredWindowId = vaults.RegisterVault()

                Vitest.expect(registeredWindowId).toBe (windowId)
                Vitest.expect(constructorOptions.IsSome).toBe (true)
                Vitest.expect(constructorOptions.Value?show).toBe (false)
                Vitest.expect(windowState.WasShown()).toBe (true)
                Vitest.expect(vaults.Vaults.ContainsKey(windowId)).toBe (true)
                Vitest.expect(windowState.IsDestroyed()).toBe (false)
            }
        )

        Vitest.test (
            "OpenOrFocusArc rejects an invalid target before creating a window for an occupied caller",
            fun () -> promise {
                let! invalidTargetPath = TestHelpers.createTempDirectoryAsync "arcitisa-open-invalid-occupied-"
                let callingWindowId = 42
                let targetWindowId = 43
                let existingArcPath = "C:/already-open-validation-guard"
                let callingWindow = (createTestWindow (testWindowOptions callingWindowId)).Window
                let callingVault = ArcVault(callingWindow)
                let existingArc = ARC("Existing ARC")
                let seededEntry = FileEntry.create ("existing.txt", "existing.txt", false)
                let mutable createdWindowCount = 0

                callingVault.path <- Some existingArcPath
                callingVault.SetArc(existingArc)
                callingVault.FileTree.Writer.Tree.SetRoot seededEntry

                let targetWindow = (createTestWindow (testWindowOptions targetWindowId)).Window

                setBrowserWindowFactory (fun _ ->
                    createdWindowCount <- createdWindowCount + 1
                    targetWindow :> obj
                )

                let vaults = ArcVaults()
                vaults.Vaults.Add(callingWindowId, callingVault)
                let mutable openError: exn option = None

                try
                    try
                        let! _ = vaults.OpenOrFocusArc(callingWindowId, invalidTargetPath)
                        ()
                    with error ->
                        openError <- Some error

                    Vitest.expect(openError.IsSome).toBe (true)
                    Vitest.expect(openError.Value.Message).toContain (ARCtrl.ArcPathHelper.InvestigationFileName)
                    Vitest.expect(createdWindowCount).toBe (0)
                    Vitest.expect(vaults.TryGetVault(callingWindowId)).toEqual (Some callingVault)
                    Vitest.expect(callingVault.path).toEqual (Some existingArcPath)
                    Vitest.expect(callingVault.arc.IsSome).toBe (true)
                    Vitest.expect(callingVault.arc.Value).toBe (existingArc)
                    Vitest.expect(callingVault.FileWatcher.Watcher).toEqual (None)
                    Vitest.expect(callingVault.FileTree.Writer.Tree.Count).toBe (1)
                    Vitest.expect((callingVault.FileTree.Writer.Tree.TryFind(seededEntry.path)).IsSome).toBe (true)

                    vaults.Vaults.Remove(callingWindowId) |> ignore
                    do! TestHelpers.removeDirectoryAsync invalidTargetPath
                with error ->
                    vaults.Vaults.Remove(callingWindowId) |> ignore
                    vaults.Vaults.Remove(targetWindowId) |> ignore
                    do! TestHelpers.removeDirectoryAsync invalidTargetPath
                    return raise error
            }
        )

        Vitest.test (
            "OpenOrFocusArc rejects a missing folder before creating a window",
            fun () ->
                TestHelpers.withTempDirectory
                    "arcitisa-open-missing-"
                    (fun rootPath -> promise {
                        let missingArcPath = join [| rootPath; "missing-arc" |] |> PathHelpers.normalizePath
                        let mutable createdWindowCount = 0

                        setBrowserWindowFactory (fun _ ->
                            createdWindowCount <- createdWindowCount + 1
                            (createTestWindow (testWindowOptions 44)).Window :> obj
                        )

                        let vaults = ArcVaults()
                        let! result = vaults.OpenOrFocusArc(44, missingArcPath) |> Promise.result

                        match result with
                        | Error error ->
                            Vitest
                                .expect(error.Message)
                                .toBe ($"The ARC cannot be found at location: '{missingArcPath}'.")
                        | Ok disposition ->
                            failwithf "Expected a missing folder to be rejected, received %A." disposition

                        Vitest.expect(createdWindowCount).toBe (0)
                        Vitest.expect(vaults.Vaults.Count).toBe (0)
                    })
        )

        Vitest.test (
            "concurrent OpenOrFocusArc requests create exactly one owner for the same ARC",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-open-concurrent-"
                    "Concurrent Open ARC"
                    ignore
                    (fun arcPath -> promise {
                        let callingWindowId = 49
                        let normalizedArcPath = PathHelpers.normalizePath arcPath
                        let mutable createdWindowCount = 0

                        let callingWindow = (createTestWindow (testWindowOptions callingWindowId)).Window

                        let callingVault = ArcVault(callingWindow)
                        let vaults = ArcVaults()
                        vaults.Vaults.Add(callingWindowId, callingVault)

                        setBrowserWindowFactory (fun _ ->
                            createdWindowCount <- createdWindowCount + 1
                            failwith "Concurrent opens of one ARC must not create a second BrowserWindow."
                        )

                        let cleanup () = promise {
                            do! callingVault.FileWatcher.Stop()
                            vaults.Vaults.Remove(callingWindowId) |> ignore
                        }

                        let operation () = promise {
                            // Both promises begin validation before either filesystem validation has completed.
                            let firstOpen = vaults.OpenOrFocusArc(callingWindowId, normalizedArcPath)
                            let secondOpen = vaults.OpenOrFocusArc(callingWindowId, normalizedArcPath)
                            let! firstDisposition = firstOpen
                            let! secondDisposition = secondOpen

                            let dispositions = [| firstDisposition; secondDisposition |]

                            let openedCount =
                                dispositions
                                |> Array.filter (
                                    function
                                    | ArcOpenDisposition.OpenedInCurrent path when path = normalizedArcPath -> true
                                    | _ -> false
                                )
                                |> Array.length

                            let focusedCount =
                                dispositions
                                |> Array.filter (
                                    function
                                    | ArcOpenDisposition.FocusedExisting path when path = normalizedArcPath -> true
                                    | _ -> false
                                )
                                |> Array.length

                            let ownerCount =
                                vaults.Vaults.Values
                                |> Seq.filter (fun vault ->
                                    vault.path
                                    |> Option.exists (fun path ->
                                        PathHelpers.pathsEqualCaseInsensitive path normalizedArcPath
                                    )
                                )
                                |> Seq.length

                            Vitest.expect(openedCount).toBe (1)
                            Vitest.expect(focusedCount).toBe (1)
                            Vitest.expect(ownerCount).toBe (1)
                            Vitest.expect(createdWindowCount).toBe (0)

                        }

                        return! withAsyncCleanup cleanup operation
                    })
        )

        Vitest.test (
            "concurrent OpenOrFocusArc requests use one new-window owner for an occupied caller",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-open-concurrent-window-"
                    "Concurrent Window ARC"
                    ignore
                    (fun arcPath -> promise {
                        let callingWindowId = 50
                        let targetWindowId = 51
                        let normalizedArcPath = PathHelpers.normalizePath arcPath

                        let callingVault =
                            ArcVault((createTestWindow (testWindowOptions callingWindowId)).Window)

                        callingVault.path <- Some "C:/occupied-concurrent-open"
                        callingVault.SetArc(ARC("Occupied"))

                        let targetWindow =
                            createTestWindow {
                                testWindowOptions targetWindowId with
                                    LoadBehavior = ControlLoad
                            }

                        let mutable createdWindowCount = 0

                        setBrowserWindowFactory (fun _ ->
                            createdWindowCount <- createdWindowCount + 1
                            targetWindow.Window :> obj
                        )

                        let vaults = ArcVaults()
                        vaults.Vaults.Add(callingWindowId, callingVault)

                        let cleanup () = promise {
                            match vaults.TryGetVault(targetWindowId) with
                            | Some vault -> do! vault.FileWatcher.Stop()
                            | None -> ()

                            vaults.Vaults.Clear()
                        }

                        let operation () = promise {
                            let firstOpen = vaults.OpenOrFocusArc(callingWindowId, normalizedArcPath)
                            let secondOpen = vaults.OpenOrFocusArc(callingWindowId, normalizedArcPath)
                            do! targetWindow.LoadStarted
                            Vitest.expect(createdWindowCount).toBe (1)
                            targetWindow.ResolveLoad()

                            let! firstDisposition = firstOpen
                            let! secondDisposition = secondOpen
                            let dispositions = [| firstDisposition; secondDisposition |]

                            let openedInNewWindow =
                                dispositions
                                |> Array.exists (
                                    function
                                    | ArcOpenDisposition.OpenedInNewWindow path ->
                                        PathHelpers.pathsEqualCaseInsensitive path normalizedArcPath
                                    | _ -> false
                                )

                            let focusedExisting =
                                dispositions
                                |> Array.exists (
                                    function
                                    | ArcOpenDisposition.FocusedExisting path ->
                                        PathHelpers.pathsEqualCaseInsensitive path normalizedArcPath
                                    | _ -> false
                                )

                            Vitest.expect(openedInNewWindow).toBe (true)
                            Vitest.expect(focusedExisting).toBe (true)
                            Vitest.expect(createdWindowCount).toBe (1)
                        }

                        return! withAsyncCleanup cleanup operation
                    })
        )

        Vitest.test (
            "concurrent CreateOrFocusArc requests write once and use one new-window owner",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-create-concurrent-window-"
                let callingWindowId = 52
                let targetWindowId = 53
                let identifier = "Concurrent Created ARC"

                let arcPath =
                    ARCtrl.ArcPathHelper.combine rootPath identifier |> PathHelpers.normalizePath

                let callingVault =
                    ArcVault((createTestWindow (testWindowOptions callingWindowId)).Window)

                callingVault.path <- Some "C:/occupied-concurrent-create"
                callingVault.SetArc(ARC("Occupied"))

                let targetWindow =
                    createTestWindow {
                        testWindowOptions targetWindowId with
                            LoadBehavior = ControlLoad
                    }

                let mutable createdWindowCount = 0

                setBrowserWindowFactory (fun _ ->
                    createdWindowCount <- createdWindowCount + 1
                    targetWindow.Window :> obj
                )

                let vaults = ArcVaults()
                vaults.Vaults.Add(callingWindowId, callingVault)

                let cleanup () = promise {
                    match vaults.TryGetVault(targetWindowId) with
                    | Some vault -> do! vault.FileWatcher.Stop()
                    | None -> ()

                    vaults.Vaults.Clear()
                    do! TestHelpers.removeDirectoryAsync rootPath
                }

                let operation () = promise {
                    let firstCreate = vaults.CreateOrFocusArc(callingWindowId, arcPath, identifier)
                    let secondCreate = vaults.CreateOrFocusArc(callingWindowId, arcPath, identifier)
                    do! targetWindow.LoadStarted
                    Vitest.expect(createdWindowCount).toBe (1)
                    targetWindow.ResolveLoad()

                    let! firstDisposition = firstCreate
                    let! secondDisposition = secondCreate
                    let dispositions = [| firstDisposition; secondDisposition |]

                    let createdInNewWindow =
                        dispositions
                        |> Array.exists (
                            function
                            | ArcOpenDisposition.CreatedInNewWindow path ->
                                PathHelpers.pathsEqualCaseInsensitive path arcPath
                            | _ -> false
                        )

                    let focusedExisting =
                        dispositions
                        |> Array.exists (
                            function
                            | ArcOpenDisposition.FocusedExisting path ->
                                PathHelpers.pathsEqualCaseInsensitive path arcPath
                            | _ -> false
                        )

                    Vitest.expect(createdInNewWindow).toBe (true)
                    Vitest.expect(focusedExisting).toBe (true)
                    Vitest.expect(createdWindowCount).toBe (1)
                }

                return! withAsyncCleanup cleanup operation
            }
        )

        Vitest.test (
            "OpenOrFocusArc does not publish renderer state when the initial file-tree scan fails",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-open-tree-transaction-current-"
                    "Open Tree Transaction"
                    ignore
                    (fun arcPath -> promise {
                        let movedPath = arcPath + "-during-tree-scan"
                        let mutable movedForTreeFailure = false

                        let windowState =
                            createTestWindow {
                                testWindowOptions 54 with
                                    OnTitleWrite =
                                        fun _ _ ->
                                            if not movedForTreeFailure && existsSync arcPath then
                                                movedForTreeFailure <- true
                                                renameSync arcPath movedPath
                            }

                        let vault = ArcVault(windowState.Window)
                        let vaults = ArcVaults()
                        vaults.Vaults.Add(54, vault)

                        let cleanup () = promise {
                            do! vault.FileWatcher.Stop()
                            vaults.Vaults.Clear()

                            if existsSync movedPath then
                                renameSync movedPath arcPath
                        }

                        let operation () = promise {
                            let! result = vaults.OpenOrFocusArc(54, arcPath) |> Promise.result

                            match result with
                            | Error error -> Vitest.expect(error.Message).toContain ("ENOENT")
                            | Ok disposition -> failwithf "Expected file-tree failure, received %A." disposition

                            Vitest.expect(vault.path).toEqual (None)
                            Vitest.expect(vault.arc).toEqual (None)
                            Vitest.expect(vault.FileTree.Writer.Tree.Count).toBe (0)
                            Vitest.expect(vault.FileWatcher.Watcher).toEqual (None)
                            Vitest.expect(windowState.SentMessages |> Seq.exists isPathChangeMessage).toBe (false)
                            Vitest.expect(windowState.SentMessages |> Seq.exists isFileTreeMessage).toBe (false)
                        }

                        return! withAsyncCleanup cleanup operation
                    })
        )

        Vitest.test (
            "CreateOrFocusArc keeps the written ARC but does not publish renderer state when the initial tree fails",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-create-tree-transaction-current-"
                let arcPath = join [| rootPath; "created-arc" |] |> PathHelpers.normalizePath
                let movedPath = arcPath + "-during-tree-scan"
                let mutable movedForTreeFailure = false

                let windowState =
                    createTestWindow {
                        testWindowOptions 55 with
                            OnTitleWrite =
                                fun _ _ ->
                                    if not movedForTreeFailure && existsSync arcPath then
                                        movedForTreeFailure <- true
                                        renameSync arcPath movedPath
                    }

                let vault = ArcVault(windowState.Window)
                let vaults = ArcVaults()
                vaults.Vaults.Add(55, vault)

                let cleanup () = promise {
                    do! vault.FileWatcher.Stop()
                    vaults.Vaults.Clear()
                    do! TestHelpers.removeDirectoryAsync rootPath
                }

                let operation () = promise {
                    let! result = vaults.CreateOrFocusArc(55, arcPath, "Created ARC") |> Promise.result

                    match result with
                    | Error error -> Vitest.expect(error.Message).toContain ("ENOENT")
                    | Ok disposition -> failwithf "Expected file-tree failure, received %A." disposition

                    Vitest.expect(vault.path).toEqual (None)
                    Vitest.expect(vault.arc).toEqual (None)
                    Vitest.expect(vault.FileTree.Writer.Tree.Count).toBe (0)
                    Vitest.expect(vault.FileWatcher.Watcher).toEqual (None)
                    Vitest.expect(windowState.SentMessages |> Seq.exists isPathChangeMessage).toBe (false)
                    Vitest.expect(windowState.SentMessages |> Seq.exists isFileTreeMessage).toBe (false)

                    renameSync movedPath arcPath

                    let investigationPath =
                        ARCtrl.ArcPathHelper.combine arcPath ARCtrl.ArcPathHelper.InvestigationFileName

                    let! investigationExists = TestHelpers.pathExistsAsync investigationPath
                    Vitest.expect(investigationExists).toBe (true)
                }

                return! withAsyncCleanup cleanup operation
            }
        )

        Vitest.test (
            "new-window open preserves the initial file-tree error and cleans up without late IPC",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-open-tree-transaction-window-"
                    "Open Tree Window Transaction"
                    ignore
                    (fun arcPath -> promise {
                        let movedPath = arcPath + "-during-tree-scan"
                        let mutable movedForTreeFailure = false
                        let callingVault = ArcVault((createTestWindow (testWindowOptions 56)).Window)
                        callingVault.path <- Some "C:/occupied-open-tree-transaction"
                        callingVault.SetArc(ARC("Occupied"))

                        let targetWindow =
                            createTestWindow {
                                testWindowOptions 57 with
                                    OnTitleWrite =
                                        fun _ _ ->
                                            if not movedForTreeFailure && existsSync arcPath then
                                                movedForTreeFailure <- true
                                                renameSync arcPath movedPath
                            }

                        setBrowserWindowFactory (fun _ -> targetWindow.Window :> obj)
                        let vaults = ArcVaults()
                        vaults.Vaults.Add(56, callingVault)

                        let cleanup () = promise {
                            vaults.Vaults.Clear()

                            if existsSync movedPath then
                                renameSync movedPath arcPath
                        }

                        let operation () = promise {
                            let! result = vaults.OpenOrFocusArc(56, arcPath) |> Promise.result

                            match result with
                            | Error error -> Vitest.expect(error.Message).toContain ("ENOENT")
                            | Ok disposition -> failwithf "Expected file-tree failure, received %A." disposition

                            Vitest.expect(targetWindow.IsDestroyed()).toBe (true)
                            Vitest.expect(vaults.TryGetVault(57)).toEqual (None)
                            Vitest.expect(targetWindow.SendsAfterDestroy()).toBe (0)
                            Vitest.expect(targetWindow.SentMessages |> Seq.exists isPathChangeMessage).toBe (false)
                        }

                        return! withAsyncCleanup cleanup operation
                    })
        )

        Vitest.test (
            "new-window create keeps the written ARC and cleans up without late IPC when the initial tree fails",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-create-tree-transaction-window-"
                let arcPath = join [| rootPath; "created-window-arc" |] |> PathHelpers.normalizePath
                let movedPath = arcPath + "-during-tree-scan"
                let mutable movedForTreeFailure = false
                let callingVault = ArcVault((createTestWindow (testWindowOptions 58)).Window)
                callingVault.path <- Some "C:/occupied-create-tree-transaction"
                callingVault.SetArc(ARC("Occupied"))

                let targetWindow =
                    createTestWindow {
                        testWindowOptions 59 with
                            OnTitleWrite =
                                fun _ _ ->
                                    if not movedForTreeFailure && existsSync arcPath then
                                        movedForTreeFailure <- true
                                        renameSync arcPath movedPath
                    }

                setBrowserWindowFactory (fun _ -> targetWindow.Window :> obj)
                let vaults = ArcVaults()
                vaults.Vaults.Add(58, callingVault)

                let cleanup () = promise {
                    vaults.Vaults.Clear()
                    do! TestHelpers.removeDirectoryAsync rootPath
                }

                let operation () = promise {
                    let! result = vaults.CreateOrFocusArc(58, arcPath, "Created Window ARC") |> Promise.result

                    match result with
                    | Error error -> Vitest.expect(error.Message).toContain ("ENOENT")
                    | Ok disposition -> failwithf "Expected file-tree failure, received %A." disposition

                    Vitest.expect(targetWindow.IsDestroyed()).toBe (true)
                    Vitest.expect(vaults.TryGetVault(59)).toEqual (None)
                    Vitest.expect(targetWindow.SendsAfterDestroy()).toBe (0)
                    Vitest.expect(targetWindow.SentMessages |> Seq.exists isPathChangeMessage).toBe (false)

                    renameSync movedPath arcPath

                    let investigationPath =
                        ARCtrl.ArcPathHelper.combine arcPath ARCtrl.ArcPathHelper.InvestigationFileName

                    let! investigationExists = TestHelpers.pathExistsAsync investigationPath
                    Vitest.expect(investigationExists).toBe (true)
                }

                return! withAsyncCleanup cleanup operation
            }
        )

        Vitest.test (
            "successful initialization publishes the path once after ARC and initial tree readiness",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-open-transaction-commit-"
                    "Finalized Initialization ARC"
                    ignore
                    (fun arcPath -> promise {
                        let mutable vaultAtPathPublication: ArcVault option = None
                        let mutable wasReadyAtPathPublication = false

                        let windowState =
                            createTestWindow {
                                testWindowOptions 60 with
                                    OnSend =
                                        fun args ->
                                            if isPathChangeMessage args then
                                                wasReadyAtPathPublication <-
                                                    vaultAtPathPublication
                                                    |> Option.exists (fun vault ->
                                                        vault.arc.IsSome
                                                        && vault.path.IsSome
                                                        && vault.FileTree.Writer.Tree.Count > 0
                                                        && vault.FileWatcher.Watcher.IsSome
                                                        && not vault.isInitializingArc
                                                    )
                            }

                        let vault = ArcVault(windowState.Window)
                        vaultAtPathPublication <- Some vault
                        let vaults = ArcVaults()
                        vaults.Vaults.Add(60, vault)

                        let cleanup () = promise {
                            do! vault.FileWatcher.Stop()
                            vaults.Vaults.Clear()
                        }

                        let operation () = promise {
                            let! _ = vaults.OpenOrFocusArc(60, arcPath)

                            let messages = windowState.SentMessages |> Seq.toArray

                            let pathMessageIndexes =
                                messages
                                |> Array.indexed
                                |> Array.choose (fun (index, args) ->
                                    if isPathChangeMessage args then Some index else None
                                )


                            // The renderer pulls the snapshot after pathChange, so no tree push follows.
                            Vitest.expect(pathMessageIndexes.Length).toBe (1)
                            Vitest.expect(wasReadyAtPathPublication).toBe (true)
                            Vitest.expect(messages |> Array.exists isFileTreeMessage).toBe (false)
                        }

                        return! withAsyncCleanup cleanup operation
                    })
        )

        Vitest.test (
            "OpenOrFocusArc shows the new renderer before loading an existing ARC",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-open-or-focus-order-"
                    "Renderer First ARC"
                    ignore
                    (fun arcPath -> promise {
                        let callingWindowId = 26
                        let targetWindowId = 27
                        let vaults = ArcVaults()
                        let mutable createdWindowCount = 0
                        let mutable registeredVault: ArcVault option = None
                        let mutable vaultWasRegisteredWhenLoadStarted = false
                        let mutable vaultWasEmptyWhenShown = false

                        let windowState =
                            createTestWindow {
                                testWindowOptions targetWindowId with
                                    OnLoad =
                                        fun () ->
                                            registeredVault <- vaults.TryGetVault(targetWindowId)
                                            vaultWasRegisteredWhenLoadStarted <- registeredVault.IsSome
                                    OnShow =
                                        fun () ->
                                            vaultWasEmptyWhenShown <-
                                                registeredVault
                                                |> Option.exists (fun vault -> vault.path.IsNone && vault.arc.IsNone)
                            }

                        setBrowserWindowFactory (fun _ ->
                            createdWindowCount <- createdWindowCount + 1
                            windowState.Window :> obj
                        )

                        let cleanup () = promise {
                            match registeredVault with
                            | Some vault -> do! vault.FileWatcher.Stop()
                            | None -> ()
                        }

                        let operation () = promise {
                            Vitest.expect(vaults.Vaults.ContainsKey(callingWindowId)).toBe (false)

                            let! disposition = vaults.OpenOrFocusArc(callingWindowId, arcPath)
                            let normalizedArcPath = PathHelpers.normalizePath arcPath

                            match disposition with
                            | ArcOpenDisposition.OpenedInNewWindow openedPath ->
                                Vitest.expect(openedPath).toBe (normalizedArcPath)
                            | _ -> failwith "Expected the existing ARC to open in a new window."

                            Vitest.expect(createdWindowCount).toBe (1)
                            Vitest.expect(vaultWasRegisteredWhenLoadStarted).toBe (true)
                            Vitest.expect(windowState.LifecycleWasAttachedWhenLoadStarted()).toBe (true)
                            Vitest.expect(windowState.WasShown()).toBe (true)
                            Vitest.expect(vaultWasEmptyWhenShown).toBe (true)
                            Vitest.expect(windowState.IsDestroyed()).toBe (false)
                            Vitest.expect(registeredVault.IsSome).toBe (true)
                            Vitest.expect(vaults.Vaults.ContainsKey(targetWindowId)).toBe (true)
                            Vitest.expect(registeredVault.Value.path).toEqual (Some normalizedArcPath)
                            Vitest.expect(registeredVault.Value.arc.IsSome).toBe (true)

                        }

                        return! withAsyncCleanup cleanup operation
                    })
        )

        Vitest.test (
            "OpenOrFocusArc cleans up when the target window closes during ARC loading",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-open-or-focus-close-during-load-"
                    "Closing ARC"
                    ignore
                    (fun arcPath -> promise {
                        let callingWindowId = 28
                        let targetWindowId = 29
                        let vaults = ArcVaults()
                        let mutable createdWindowCount = 0
                        let mutable loadingVault: ArcVault option = None
                        let mutable arcWasOpeningWhenClosed = false

                        let isArcOpening () =
                            loadingVault <- vaults.TryGetVault(targetWindowId)

                            loadingVault
                            |> Option.exists (fun vault -> vault.path.IsSome && vault.arc.IsNone)

                        let windowState = createTestWindow (testWindowOptions targetWindowId)

                        setBrowserWindowFactory (fun _ ->
                            createdWindowCount <- createdWindowCount + 1
                            windowState.Window :> obj
                        )

                        let mutable capturedError: exn option = None

                        try
                            Vitest.expect(vaults.Vaults.ContainsKey(callingWindowId)).toBe (false)

                            let openOperation = vaults.OpenOrFocusArc(callingWindowId, arcPath)
                            do! waitUntil "ARC parse pending in a newly opened vault" isArcOpening
                            arcWasOpeningWhenClosed <- isArcOpening ()
                            windowState.TriggerClose()

                            try
                                let! _ = openOperation
                                ()
                            with error ->
                                capturedError <- Some error

                            match capturedError with
                            | Some(ArcLoadCancelledException cancelledWindowId) ->
                                Vitest.expect(cancelledWindowId).toBe (targetWindowId)
                            | _ -> failwith "Expected an explicit ARC-load cancellation marker."

                            Vitest.expect(createdWindowCount).toBe (1)
                            Vitest.expect(windowState.WasShown()).toBe (true)
                            Vitest.expect(windowState.CloseHandlerAttached()).toBe (true)
                            Vitest.expect(windowState.ClosedHandlerAttached()).toBe (true)
                            Vitest.expect(arcWasOpeningWhenClosed).toBe (true)
                            Vitest.expect(windowState.IsDestroyed()).toBe (true)
                            Vitest.expect(loadingVault.IsSome).toBe (true)
                            Vitest.expect(loadingVault.Value.FileWatcher.Watcher.IsNone).toBe (true)
                            Vitest.expect(vaults.Vaults.ContainsKey(targetWindowId)).toBe (false)
                            Vitest.expect(windowState.SendsAfterDestroy()).toBe (0)
                            Vitest.expect(windowState.TitleWritesAfterDestroy()).toBe (0)
                        with error ->
                            match loadingVault with
                            | Some vault -> do! vault.FileWatcher.Stop()
                            | None -> ()

                            return raise error
                    })
        )

        Vitest.test (
            "OpenOrFocusArc cleans up when renderer loading fails",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-open-or-focus-renderer-failure-"
                    "Renderer Failure ARC"
                    ignore
                    (fun arcPath -> promise {
                        let callingWindowId = 30
                        let targetWindowId = 31
                        let loadError = exn "Expected renderer load failure"
                        let vaults = ArcVaults()
                        let mutable createdWindowCount = 0
                        let mutable vaultAtLoad: ArcVault option = None

                        let windowState =
                            createTestWindow {
                                testWindowOptions targetWindowId with
                                    LoadBehavior = FailLoadWith loadError
                                    OnLoad = fun () -> vaultAtLoad <- vaults.TryGetVault(targetWindowId)
                            }

                        setBrowserWindowFactory (fun _ ->
                            createdWindowCount <- createdWindowCount + 1
                            windowState.Window :> obj
                        )

                        let mutable capturedError: exn option = None

                        try
                            Vitest.expect(vaults.Vaults.ContainsKey(callingWindowId)).toBe (false)

                            try
                                let! _ = vaults.OpenOrFocusArc(callingWindowId, arcPath)
                                ()
                            with error ->
                                capturedError <- Some error

                            Vitest.expect(capturedError).toEqual (Some loadError)
                            Vitest.expect(createdWindowCount).toBe (1)
                            Vitest.expect(vaultAtLoad.IsSome).toBe (true)
                            Vitest.expect(windowState.LifecycleWasAttachedWhenLoadStarted()).toBe (true)
                            Vitest.expect(vaultAtLoad.Value.path).toEqual (None)
                            Vitest.expect(vaultAtLoad.Value.arc).toEqual (None)
                            Vitest.expect(vaultAtLoad.Value.FileWatcher.Watcher.IsNone).toBe (true)
                            Vitest.expect(windowState.IsDestroyed()).toBe (true)
                            Vitest.expect(vaults.Vaults.ContainsKey(targetWindowId)).toBe (false)
                        with error ->
                            match vaultAtLoad with
                            | Some vault -> do! vault.FileWatcher.Stop()
                            | None -> ()

                            return raise error
                    })
        )

        Vitest.test (
            "openARCByPath treats a destroyed target during pending renderer load as cancellation",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-open-destroyed-renderer-load-"
                    "Destroyed During Renderer Load"
                    ignore
                    (fun arcPath -> promise {
                        let originatingWindowId = 50
                        let targetWindowId = 51
                        let loadError = exn "ERR_FAILED"

                        let originatingWindow =
                            (createTestWindow (testWindowOptions originatingWindowId)).Window

                        let originatingVault = ArcVault(originatingWindow)
                        originatingVault.path <- Some "C:/already-open-renderer-load-cancellation"
                        originatingVault.SetArc(ARC("Originating ARC"))

                        let targetWindowState =
                            createTestWindow {
                                testWindowOptions targetWindowId with
                                    LoadBehavior = ControlLoad
                            }

                        let mutable dialogCount = 0

                        setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)
                        setBrowserWindowFactory (fun _ -> targetWindowState.Window :> obj)

                        setShowMessageBox (fun _ _ ->
                            dialogCount <- dialogCount + 1
                            createObj [ "response" ==> 0; "checkboxChecked" ==> false ]
                        )

                        ARC_VAULTS.Vaults.Add(originatingWindowId, originatingVault)

                        try
                            let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)
                            let openOperation = api.openARCByPath arcPath

                            do! targetWindowState.LoadStarted
                            Vitest.expect(targetWindowState.CloseHandlerAttached()).toBe (true)
                            Vitest.expect(targetWindowState.ClosedHandlerAttached()).toBe (true)
                            targetWindowState.Destroy()
                            targetWindowState.RejectLoad(loadError)

                            match! openOperation with
                            | Ok _ -> failwith "Expected renderer-load destruction to cancel ARC opening."
                            | Error(ArcLoadCancelledException cancelledWindowId) ->
                                Vitest.expect(cancelledWindowId).toBe (targetWindowId)
                            | Error error -> failwithf "Expected cancellation, received %s." error.Message

                            Vitest.expect(targetWindowState.IsDestroyed()).toBe (true)
                            Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(targetWindowId)).toBe (false)
                            Vitest.expect(dialogCount).toBe (0)

                        finally
                            ARC_VAULTS.Vaults.Remove(originatingWindowId) |> ignore
                            ARC_VAULTS.Vaults.Remove(targetWindowId) |> ignore
                    })
        )

        Vitest.test (
            "openARCByPath preserves the open error when the native error dialog throws",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-ipc-dialog-failure-"
                    "Dialog Failure ARC"
                    ignore
                    (fun arcPath -> promise {
                        let originatingWindowId = 21
                        let targetWindowId = 22

                        let originatingWindow =
                            (createTestWindow (testWindowOptions originatingWindowId)).Window

                        let originatingVault = ArcVault(originatingWindow)
                        originatingVault.path <- Some "C:/already-open-dialog-failure"
                        originatingVault.SetArc(ARC("Originating ARC"))

                        let openError = exn "Expected renderer load failure"
                        let dialogError = exn "Expected native dialog failure"

                        let targetWindowState =
                            createTestWindow {
                                testWindowOptions targetWindowId with
                                    LoadBehavior = FailLoadWith openError
                            }

                        let mutable dialogCount = 0

                        setBrowserWindowFactory (fun _ -> targetWindowState.Window :> obj)
                        setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)

                        setShowMessageBox (fun _ _ ->
                            dialogCount <- dialogCount + 1
                            raise dialogError
                        )

                        ARC_VAULTS.Vaults.Add(originatingWindowId, originatingVault)

                        try
                            let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)

                            match! api.openARCByPath arcPath with
                            | Ok _ -> failwith "Expected ARC opening to fail."
                            | Error returnedError ->
                                Vitest.expect(returnedError).toBe (openError)
                                Vitest.expect(returnedError).not.toBe (dialogError)
                                Vitest.expect(dialogCount).toBe (1)
                                Vitest.expect(targetWindowState.IsDestroyed()).toBe (true)
                                Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(targetWindowId)).toBe (false)

                        finally
                            ARC_VAULTS.Vaults.Remove(originatingWindowId) |> ignore
                            ARC_VAULTS.Vaults.Remove(targetWindowId) |> ignore
                    })
        )

        Vitest.test (
            "openARCByPath treats closing a newly opened window during ARC loading as cancellation",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-ipc-close-during-load-"
                    "Closing ARC"
                    ignore
                    (fun arcPath -> promise {
                        let originatingWindowId = 18
                        let targetWindowId = 20

                        let originatingWindow =
                            (createTestWindow (testWindowOptions originatingWindowId)).Window

                        let originatingVault = ArcVault(originatingWindow)
                        originatingVault.path <- Some "C:/already-open-arc"
                        originatingVault.SetArc(ARC("Originating ARC"))

                        let mutable loadingVault: ArcVault option = None

                        let isArcOpening () =
                            loadingVault <- ARC_VAULTS.TryGetVault(targetWindowId)

                            loadingVault
                            |> Option.exists (fun vault -> vault.path.IsSome && vault.arc.IsNone)

                        let targetWindowState = createTestWindow (testWindowOptions targetWindowId)
                        let mutable arcWasOpeningWhenClosed = false

                        let mutable dialogCount = 0

                        setBrowserWindowFactory (fun _ -> targetWindowState.Window :> obj)
                        setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)

                        setShowMessageBox (fun _ _ ->
                            dialogCount <- dialogCount + 1
                            createObj [ "response" ==> 0; "checkboxChecked" ==> false ]
                        )

                        ARC_VAULTS.Vaults.Add(originatingWindowId, originatingVault)

                        try
                            let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)

                            let openOperation = api.openARCByPath arcPath
                            do! waitUntil "ARC parse pending in the IPC-opened vault" isArcOpening
                            arcWasOpeningWhenClosed <- isArcOpening ()
                            targetWindowState.TriggerClose()

                            match! openOperation with
                            | Ok _ -> failwith "Expected closing the loading ARC window to cancel the operation."
                            | Error cancellation ->
                                match cancellation with
                                | ArcLoadCancelledException cancelledWindowId ->
                                    Vitest.expect(cancelledWindowId).toBe (targetWindowId)
                                | _ -> failwith "Expected an explicit ARC-load cancellation marker."

                                Vitest.expect(targetWindowState.WasShown()).toBe (true)
                                Vitest.expect(targetWindowState.CloseHandlerAttached()).toBe (true)
                                Vitest.expect(targetWindowState.ClosedHandlerAttached()).toBe (true)
                                Vitest.expect(arcWasOpeningWhenClosed).toBe (true)
                                Vitest.expect(targetWindowState.IsDestroyed()).toBe (true)
                                Vitest.expect(loadingVault.IsSome).toBe (true)
                                Vitest.expect(loadingVault.Value.FileWatcher.Watcher.IsNone).toBe (true)
                                Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(targetWindowId)).toBe (false)
                                Vitest.expect(targetWindowState.SendsAfterDestroy()).toBe (0)
                                Vitest.expect(targetWindowState.TitleWritesAfterDestroy()).toBe (0)
                                Vitest.expect(dialogCount).toBe (0)
                                Vitest.expect(originatingWindow.isDestroyed ()).toBe (false)

                            ARC_VAULTS.Vaults.Remove(originatingWindowId) |> ignore
                        with error ->
                            ARC_VAULTS.Vaults.Remove(originatingWindowId) |> ignore
                            ARC_VAULTS.Vaults.Remove(targetWindowId) |> ignore
                            return raise error
                    })
        )

        Vitest.test (
            "openARCByPath treats closing a new window after startup but before file-tree publication as cancellation",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-ipc-close-during-open-tree-"
                    "Closing During Open Tree Scan"
                    ignore
                    (fun arcPath -> promise {
                        let originatingWindowId = 44
                        let targetWindowId = 45
                        let expectedPath = PathHelpers.normalizePath arcPath

                        let originatingWindow =
                            (createTestWindow (testWindowOptions originatingWindowId)).Window

                        let originatingVault = ArcVault(originatingWindow)
                        originatingVault.path <- Some "C:/already-open-tree-race"
                        originatingVault.SetArc(ARC("Originating ARC"))
                        let mutable createdWindowCount = 0
                        let mutable targetVault: ArcVault option = None
                        let mutable targetWasRegistered = false
                        let mutable pathWasAssigned = false
                        let mutable arcWasLoaded = false
                        let mutable watcherWasStarted = false
                        let mutable fileTreeWasEmpty = false

                        let isArcStartedBeforeFileTreePublication () =
                            targetVault <- ARC_VAULTS.TryGetVault(targetWindowId)

                            match targetVault with
                            | Some vault ->
                                targetWasRegistered <- true
                                pathWasAssigned <- vault.path = Some expectedPath
                                arcWasLoaded <- vault.arc.IsSome
                                watcherWasStarted <- vault.FileWatcher.Watcher.IsSome
                                fileTreeWasEmpty <- vault.FileTree.Writer.Tree.Count = 0

                                pathWasAssigned
                                && arcWasLoaded
                                && watcherWasStarted
                                && fileTreeWasEmpty
                                && vault.isInitializingArc
                            | None -> false

                        let targetWindowState = createTestWindow (testWindowOptions targetWindowId)
                        let mutable startupWasCompleteWhenClosed = false

                        let mutable dialogCount = 0

                        setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)

                        setBrowserWindowFactory (fun _ ->
                            createdWindowCount <- createdWindowCount + 1
                            targetWindowState.Window :> obj
                        )

                        setShowMessageBox (fun _ _ ->
                            dialogCount <- dialogCount + 1
                            createObj [ "response" ==> 0; "checkboxChecked" ==> false ]
                        )

                        ARC_VAULTS.Vaults.Add(originatingWindowId, originatingVault)

                        let cleanup () = promise {
                            match targetVault with
                            | Some vault -> do! vault.FileWatcher.Stop()
                            | None -> ()

                            ARC_VAULTS.Vaults.Remove(originatingWindowId) |> ignore
                            ARC_VAULTS.Vaults.Remove(targetWindowId) |> ignore
                        }

                        let operation () = promise {
                            let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)
                            let openOperation = api.openARCByPath arcPath

                            do!
                                waitUntil
                                    "file-tree initialization pending in a newly opened vault"
                                    isArcStartedBeforeFileTreePublication

                            startupWasCompleteWhenClosed <- isArcStartedBeforeFileTreePublication ()
                            targetWindowState.TriggerClose()
                            let! openResult = openOperation

                            Vitest.expect(createdWindowCount).toBe (1)
                            Vitest.expect(targetWasRegistered).toBe (true)
                            Vitest.expect(targetWindowState.CloseHandlerAttached()).toBe (true)
                            Vitest.expect(targetWindowState.ClosedHandlerAttached()).toBe (true)
                            Vitest.expect(targetWindowState.WasShown()).toBe (true)
                            Vitest.expect(pathWasAssigned).toBe (true)
                            Vitest.expect(arcWasLoaded).toBe (true)
                            Vitest.expect(watcherWasStarted).toBe (true)
                            Vitest.expect(fileTreeWasEmpty).toBe (true)
                            Vitest.expect(startupWasCompleteWhenClosed).toBe (true)
                            Vitest.expect(targetWindowState.IsDestroyed()).toBe (true)
                            Vitest.expect(targetVault.IsSome).toBe (true)
                            Vitest.expect(targetVault.Value.FileTree.Writer.Tree.Count).toBe (0)
                            Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(targetWindowId)).toBe (false)
                            Vitest.expect(targetWindowState.SendsAfterDestroy()).toBe (0)
                            Vitest.expect(targetWindowState.TitleWritesAfterDestroy()).toBe (0)
                            Vitest.expect(dialogCount).toBe (0)

                            do!
                                waitUntil
                                    "closed vault watcher cleanup"
                                    (fun () -> targetVault.Value.FileWatcher.Watcher.IsNone)

                            Vitest.expect(targetVault.Value.FileWatcher.Watcher.IsNone).toBe (true)

                            match openResult with
                            | Ok _ -> failwith "Expected closing during the file-tree scan to cancel ARC opening."
                            | Error cancellation ->
                                match cancellation with
                                | ArcLoadCancelledException cancelledWindowId ->
                                    Vitest.expect(cancelledWindowId).toBe (targetWindowId)
                                | _ -> failwith "Expected an explicit ARC-load cancellation marker."

                        }

                        return! withAsyncCleanup cleanup operation
                    })
        )

        Vitest.test (
            "openARCByPath treats closing the current window during ARC loading as cancellation",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-ipc-current-close-during-load-"
                    "Closing Current ARC"
                    ignore
                    (fun arcPath -> promise {
                        let windowId = 32
                        let mutable loadingVault: ArcVault option = None
                        let mutable vaultExistedWhenClosed = false
                        let mutable pathWasAssignedWhenClosed = false
                        let mutable arcWasNoneWhenClosed = false
                        let mutable watcherWasStartedWhenClosed = false

                        let isArcOpening () =
                            loadingVault <- ARC_VAULTS.TryGetVault(windowId)

                            match loadingVault with
                            | Some vault ->
                                vaultExistedWhenClosed <- true
                                pathWasAssignedWhenClosed <- vault.path = Some(PathHelpers.normalizePath arcPath)

                                arcWasNoneWhenClosed <- vault.arc.IsNone
                                watcherWasStartedWhenClosed <- vault.FileWatcher.Watcher.IsSome
                            | None -> ()

                            vaultExistedWhenClosed
                            && pathWasAssignedWhenClosed
                            && arcWasNoneWhenClosed
                            && watcherWasStartedWhenClosed

                        let windowState = createTestWindow (testWindowOptions windowId)
                        let mutable arcWasOpeningWhenClosed = false
                        let vault = ArcVault(windowState.Window)
                        let mutable dialogCount = 0
                        let mutable createdWindowCount = 0

                        ARC_VAULTS.Vaults.Add(windowId, vault)
                        ARC_VAULTS.OnCloseWindow(windowState.Window, vault, windowId)
                        setBrowserWindowFromWebContents (fun _ -> windowState.Window :> obj)

                        setBrowserWindowFactory (fun _ ->
                            createdWindowCount <- createdWindowCount + 1
                            failwith "Same-window ARC opening must not create a BrowserWindow."
                        )

                        setShowMessageBox (fun _ _ ->
                            dialogCount <- dialogCount + 1
                            createObj [ "response" ==> 0; "checkboxChecked" ==> false ]
                        )

                        try
                            let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId windowId)

                            let openOperation = api.openARCByPath arcPath
                            do! waitUntil "ARC parse pending in the current vault" isArcOpening
                            arcWasOpeningWhenClosed <- isArcOpening ()
                            windowState.TriggerClose()

                            match! openOperation with
                            | Ok _ -> failwith "Expected closing the current ARC window to cancel the operation."
                            | Error cancellation ->
                                match cancellation with
                                | ArcLoadCancelledException cancelledWindowId ->
                                    Vitest.expect(cancelledWindowId).toBe (windowId)
                                | _ -> failwith "Expected an explicit ARC-load cancellation marker."

                                Vitest.expect(createdWindowCount).toBe (0)
                                Vitest.expect(arcWasOpeningWhenClosed).toBe (true)
                                Vitest.expect(vaultExistedWhenClosed).toBe (true)
                                Vitest.expect(pathWasAssignedWhenClosed).toBe (true)
                                Vitest.expect(arcWasNoneWhenClosed).toBe (true)
                                Vitest.expect(watcherWasStartedWhenClosed).toBe (true)
                                Vitest.expect(windowState.IsDestroyed()).toBe (true)
                                Vitest.expect(vault.FileWatcher.Watcher.IsNone).toBe (true)
                                Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(windowId)).toBe (false)
                                Vitest.expect(windowState.SendsAfterDestroy()).toBe (0)
                                Vitest.expect(windowState.TitleWritesAfterDestroy()).toBe (0)
                                Vitest.expect(dialogCount).toBe (0)
                        with error ->
                            ARC_VAULTS.Vaults.Remove(windowId) |> ignore
                            do! vault.FileWatcher.Stop()
                            return raise error
                    })
        )

        Vitest.test (
            "openARCByPath treats closing the current window after startup but before file-tree publication as cancellation",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-ipc-current-close-during-tree-"
                    "Closing Current ARC During Tree Scan"
                    ignore
                    (fun arcPath -> promise {
                        let windowId = 48
                        let expectedPath = PathHelpers.normalizePath arcPath
                        let mutable currentVault: ArcVault option = None
                        let mutable pathWasAssigned = false
                        let mutable arcWasLoaded = false
                        let mutable watcherWasStarted = false
                        let mutable fileTreeWasEmpty = false

                        let isArcStartedBeforeFileTreePublication () =
                            currentVault <- ARC_VAULTS.TryGetVault(windowId)

                            match currentVault with
                            | Some vault ->
                                pathWasAssigned <- vault.path = Some expectedPath
                                arcWasLoaded <- vault.arc.IsSome
                                watcherWasStarted <- vault.FileWatcher.Watcher.IsSome
                                fileTreeWasEmpty <- vault.FileTree.Writer.Tree.Count = 0

                                pathWasAssigned
                                && arcWasLoaded
                                && watcherWasStarted
                                && fileTreeWasEmpty
                                && vault.isInitializingArc
                            | None -> false

                        let windowState = createTestWindow (testWindowOptions windowId)
                        let mutable startupWasCompleteWhenClosed = false
                        let vault = ArcVault(windowState.Window)
                        let mutable dialogCount = 0
                        let mutable createdWindowCount = 0

                        ARC_VAULTS.Vaults.Add(windowId, vault)
                        ARC_VAULTS.OnCloseWindow(windowState.Window, vault, windowId)
                        setBrowserWindowFromWebContents (fun _ -> windowState.Window :> obj)

                        setBrowserWindowFactory (fun _ ->
                            createdWindowCount <- createdWindowCount + 1
                            failwith "Same-window ARC opening must not create a BrowserWindow."
                        )

                        setShowMessageBox (fun _ _ ->
                            dialogCount <- dialogCount + 1
                            createObj [ "response" ==> 0; "checkboxChecked" ==> false ]
                        )

                        try
                            let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId windowId)

                            let openOperation = api.openARCByPath arcPath

                            do!
                                waitUntil
                                    "file-tree initialization pending in the current vault"
                                    isArcStartedBeforeFileTreePublication

                            startupWasCompleteWhenClosed <- isArcStartedBeforeFileTreePublication ()
                            windowState.TriggerClose()

                            match! openOperation with
                            | Ok _ -> failwith "Expected closing during the file-tree scan to cancel ARC opening."
                            | Error cancellation ->
                                match cancellation with
                                | ArcLoadCancelledException cancelledWindowId ->
                                    Vitest.expect(cancelledWindowId).toBe (windowId)
                                | _ -> failwith "Expected an explicit ARC-load cancellation marker."

                            Vitest.expect(createdWindowCount).toBe (0)
                            Vitest.expect(pathWasAssigned).toBe (true)
                            Vitest.expect(arcWasLoaded).toBe (true)
                            Vitest.expect(watcherWasStarted).toBe (true)
                            Vitest.expect(fileTreeWasEmpty).toBe (true)
                            Vitest.expect(startupWasCompleteWhenClosed).toBe (true)
                            Vitest.expect(windowState.IsDestroyed()).toBe (true)
                            Vitest.expect(currentVault.IsSome).toBe (true)
                            Vitest.expect(currentVault.Value.FileTree.Writer.Tree.Count).toBe (0)
                            Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(windowId)).toBe (false)
                            Vitest.expect(windowState.SendsAfterDestroy()).toBe (0)
                            Vitest.expect(windowState.TitleWritesAfterDestroy()).toBe (0)
                            Vitest.expect(dialogCount).toBe (0)
                        with error ->
                            ARC_VAULTS.Vaults.Remove(windowId) |> ignore
                            do! vault.FileWatcher.Stop()
                            return raise error
                    })
        )

        Vitest.test (
            "openARCByPath rejects an invalid ARC and shows one native error with folder context",
            fun () -> promise {
                let! folderPath = TestHelpers.createTempDirectoryAsync "arcitisa-ipc-invalid-arc-"
                let windowId = 16
                let window = (createTestWindow (testWindowOptions windowId)).Window
                let vault = ArcVault(window)
                let mutable dialogCount = 0
                let mutable dialogOptions: obj option = None

                ARC_VAULTS.Vaults.Add(windowId, vault)
                setBrowserWindowFromWebContents (fun _ -> window :> obj)

                setShowMessageBox (fun _ options ->
                    dialogCount <- dialogCount + 1
                    dialogOptions <- Some options
                    createObj [ "response" ==> 0; "checkboxChecked" ==> false ]
                )

                try
                    let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId windowId)

                    match! api.openARCByPath folderPath with
                    | Ok _ -> failwith "Expected a folder without an investigation file to be rejected."
                    | Error error ->
                        Vitest.expect(error :? ArcLoadCancelledException).toBe (false)
                        Vitest.expect(error.Message).toContain (ARCtrl.ArcPathHelper.InvestigationFileName)
                        Vitest.expect(vault.path).toEqual (None)
                        Vitest.expect(vault.arc).toEqual (None)
                        Vitest.expect(dialogCount).toBe (1)
                        Vitest.expect(dialogOptions.IsSome).toBe (true)
                        Vitest.expect(dialogOptions.Value?message).toBe ("The ARC could not be opened.")

                        Vitest
                            .expect(dialogOptions.Value?detail)
                            .toContain ($"Folder: {PathHelpers.normalizePath folderPath}")

                        Vitest.expect(dialogOptions.Value?detail).toContain (ARCtrl.ArcPathHelper.InvestigationFileName)

                    ARC_VAULTS.Vaults.Remove(windowId) |> ignore
                    do! TestHelpers.removeDirectoryAsync folderPath
                with error ->
                    ARC_VAULTS.Vaults.Remove(windowId) |> ignore
                    do! TestHelpers.removeDirectoryAsync folderPath
                    return raise error
            }
        )

        Vitest.test (
            "openARC omits folder context when the dialog returns multiple paths",
            fun () -> promise {
                let windowId = 17
                let window = (createTestWindow (testWindowOptions windowId)).Window
                let mutable dialogOptions: obj option = None

                setBrowserWindowFromWebContents (fun _ -> window :> obj)

                setShowOpenDialog (fun _ _ ->
                    createObj [
                        "canceled" ==> false
                        "filePaths" ==> [| "C:/first"; "C:/second" |]
                    ]
                )

                setShowMessageBox (fun _ options ->
                    dialogOptions <- Some options
                    createObj [ "response" ==> 0; "checkboxChecked" ==> false ]
                )

                let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId windowId)

                match! api.openARC () with
                | Ok _ -> failwith "Expected multiple dialog paths to be rejected."
                | Error error ->
                    Vitest.expect(error.Message).toContain ("Not exactly one path")
                    Vitest.expect(dialogOptions.IsSome).toBe (true)
                    Vitest.expect(dialogOptions.Value?detail).toContain ("Not exactly one path")
                    Vitest.expect(dialogOptions.Value?detail).not.toContain ("Folder:")
            }
        )

        Vitest.test (
            "openARC preserves the multi-selection error when the native error dialog throws",
            fun () -> promise {
                let windowId = 33
                let window = (createTestWindow (testWindowOptions windowId)).Window
                let dialogError = exn "Expected native dialog failure"
                let mutable dialogCount = 0

                setBrowserWindowFromWebContents (fun _ -> window :> obj)

                setShowOpenDialog (fun _ _ ->
                    createObj [
                        "canceled" ==> false
                        "filePaths" ==> [| "C:/first"; "C:/second" |]
                    ]
                )

                setShowMessageBox (fun _ _ ->
                    dialogCount <- dialogCount + 1
                    raise dialogError
                )

                let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId windowId)

                match! api.openARC () with
                | Ok _ -> return failwith "Expected multiple dialog paths to be rejected."
                | Error returnedError ->
                    Vitest.expect(returnedError.Message).toBe ("Not exactly one path")
                    Vitest.expect(returnedError).not.toBe (dialogError)
                    Vitest.expect(dialogCount).toBe (1)
            }
        )

        Vitest.test (
            "openARC preserves the folder-picker error when the native error dialog throws",
            fun () -> promise {
                let windowId = 34
                let window = (createTestWindow (testWindowOptions windowId)).Window
                let openDialogError = exn "Expected folder-picker failure"
                let messageDialogError = exn "Expected native dialog failure"
                let mutable dialogCount = 0

                setBrowserWindowFromWebContents (fun _ -> window :> obj)
                setShowOpenDialog (fun _ _ -> raise openDialogError)

                setShowMessageBox (fun _ _ ->
                    dialogCount <- dialogCount + 1
                    raise messageDialogError
                )

                let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId windowId)

                match! api.openARC () with
                | Ok _ -> return failwith "Expected the throwing folder picker to fail ARC opening."
                | Error returnedError ->
                    Vitest.expect(returnedError).toBe (openDialogError)
                    Vitest.expect(returnedError).not.toBe (messageDialogError)
                    Vitest.expect(dialogCount).toBe (1)
            }
        )

        Vitest.test (
            "createARC resolves Cancelled when the folder picker is cancelled",
            fun () -> promise {
                let originatingWindowId = 35

                let originatingWindow =
                    (createTestWindow (testWindowOptions originatingWindowId)).Window

                let mutable createdWindowCount = 0

                setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)

                setBrowserWindowFactory (fun _ ->
                    createdWindowCount <- createdWindowCount + 1
                    failwith "Folder-picker cancellation must not create a BrowserWindow."
                )

                setShowOpenDialog (fun _ _ -> createObj [ "canceled" ==> true; "filePaths" ==> [||] ])

                let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)

                let request: CreateArcRequest = {
                    identifier = "Cancelled ARC"
                    initGit = false
                }

                match! api.createARC request with
                | Ok CreateArcOutcome.Cancelled -> Vitest.expect(createdWindowCount).toBe (0)
                | Ok outcome -> return failwithf "Expected Cancelled, received %A." outcome
                | Error error -> return failwithf "Expected cancellation to be non-error, received %s." error.Message
            }
        )

        Vitest.test (
            "createARC resolves FocusedExisting without creating or writing another ARC",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-ipc-create-focus-existing-"
                let originatingWindowId = 40
                let existingWindowId = 41
                let identifier = "Already Open ARC"

                let originatingWindow =
                    (createTestWindow (testWindowOptions originatingWindowId)).Window

                let mutable focusCount = 0
                let mutable createdWindowCount = 0

                let existingWindow =
                    (createTestWindow {
                        testWindowOptions existingWindowId with
                            OnFocus = fun () -> focusCount <- focusCount + 1
                    })
                        .Window

                let expectedPath =
                    ARCtrl.ArcPathHelper.combine rootPath identifier |> PathHelpers.normalizePath

                let existingVault = ArcVault(existingWindow)
                existingVault.path <- Some expectedPath
                existingVault.SetArc(ARC(identifier))

                setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)

                setBrowserWindowFactory (fun _ ->
                    createdWindowCount <- createdWindowCount + 1
                    failwith "Focusing an existing ARC must not create a BrowserWindow."
                )

                setShowOpenDialog (fun _ _ -> createObj [ "canceled" ==> false; "filePaths" ==> [| rootPath |] ])
                ARC_VAULTS.Vaults.Add(existingWindowId, existingVault)

                let cleanup () = promise {
                    ARC_VAULTS.Vaults.Remove(existingWindowId) |> ignore
                    do! TestHelpers.removeDirectoryAsync rootPath
                }

                let operation () = promise {
                    let! existedBeforeCreate = TestHelpers.pathExistsAsync expectedPath
                    Vitest.expect(existedBeforeCreate).toBe (false)

                    let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)

                    let request: CreateArcRequest = {
                        identifier = identifier
                        initGit = false
                    }

                    match! api.createARC request with
                    | Ok(CreateArcOutcome.FocusedExisting focusedPath) -> Vitest.expect(focusedPath).toBe (expectedPath)
                    | Ok outcome -> failwithf "Expected FocusedExisting, received %A." outcome
                    | Error error -> failwithf "Expected focusing to be non-error, received %s." error.Message

                    Vitest.expect(focusCount).toBe (1)
                    Vitest.expect(createdWindowCount).toBe (0)
                    Vitest.expect(ARC_VAULTS.TryGetVault(existingWindowId)).toEqual (Some existingVault)

                    let! existsAfterCreate = TestHelpers.pathExistsAsync expectedPath
                    Vitest.expect(existsAfterCreate).toBe (false)

                }

                return! withAsyncCleanup cleanup operation
            }
        )

        Vitest.test (
            "createARC resolves Created with the normalized path after successful creation",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-ipc-create-success-"
                let originatingWindowId = 36
                let targetWindowId = 37
                let identifier = "Successful ARC"

                let originatingWindow =
                    (createTestWindow (testWindowOptions originatingWindowId)).Window

                let originatingVault = ArcVault(originatingWindow)
                originatingVault.path <- Some "C:/already-open-create-success"
                originatingVault.SetArc(ARC("Originating ARC"))
                let mutable createdWindowCount = 0
                let mutable targetVault: ArcVault option = None

                let targetWindowState =
                    createTestWindow {
                        testWindowOptions targetWindowId with
                            OnLoad = fun () -> targetVault <- ARC_VAULTS.TryGetVault(targetWindowId)
                    }

                setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)

                setBrowserWindowFactory (fun _ ->
                    createdWindowCount <- createdWindowCount + 1
                    targetWindowState.Window :> obj
                )

                setShowOpenDialog (fun _ _ -> createObj [ "canceled" ==> false; "filePaths" ==> [| rootPath |] ])
                ARC_VAULTS.Vaults.Add(originatingWindowId, originatingVault)

                let cleanup () = promise {
                    match targetVault with
                    | Some vault -> do! vault.FileWatcher.Stop()
                    | None -> ()

                    ARC_VAULTS.Vaults.Remove(originatingWindowId) |> ignore
                    ARC_VAULTS.Vaults.Remove(targetWindowId) |> ignore
                    do! TestHelpers.removeDirectoryAsync rootPath
                }

                let operation () = promise {
                    let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)

                    let request: CreateArcRequest = {
                        identifier = identifier
                        initGit = false
                    }

                    let expectedPath =
                        ARCtrl.ArcPathHelper.combine rootPath identifier |> PathHelpers.normalizePath

                    match! api.createARC request with
                    | Ok(CreateArcOutcome.Created createdPath) -> Vitest.expect(createdPath).toBe (expectedPath)
                    | Ok outcome -> failwithf "Expected Created, received %A." outcome
                    | Error error -> failwithf "Expected successful creation, received %s." error.Message

                    Vitest.expect(createdWindowCount).toBe (1)
                    Vitest.expect(targetWindowState.WasShown()).toBe (true)
                    Vitest.expect(targetWindowState.LifecycleWasAttachedWhenLoadStarted()).toBe (true)
                    Vitest.expect(targetWindowState.IsDestroyed()).toBe (false)
                    Vitest.expect(targetVault.IsSome).toBe (true)
                    Vitest.expect(targetVault.Value.path).toEqual (Some expectedPath)
                    Vitest.expect(targetVault.Value.FileWatcher.Watcher.IsSome).toBe (true)

                    let! arcExists = TestHelpers.pathExistsAsync expectedPath
                    Vitest.expect(arcExists).toBe (true)

                }

                return! withAsyncCleanup cleanup operation
            }
        )

        Vitest.test (
            "createARC closes without a save prompt while the initial disk baseline is being established",
            fun () -> promise {
                let windowId = 53
                let expectedPath = PathHelpers.normalizePath "C:/create-close-initial-write"
                let mutable initializationWasActiveWhenClosed = false
                let mutable writeWasBusyWhenClosed = false
                let windowState = createTestWindow (testWindowOptions windowId)
                let vault = ArcVault(windowState.Window)
                ARC_VAULTS.Vaults.Add(windowId, vault)
                ARC_VAULTS.OnCloseWindow(windowState.Window, vault, windowId)

                try
                    vault.isInitializingArc <- true
                    vault.path <- Some expectedPath
                    vault.SetArc(ARC("Close During Initial Write ARC"))
                    vault.RefreshHasUnsavedArcChangesFlag()

                    let mutable releaseWrite = ignore

                    let writeGate =
                        JS.Constructors.Promise.Create(fun resolve _ -> releaseWrite <- fun () -> resolve ())

                    let writeScope = vault.Sync.WithExternalOperationScope(false, fun () -> writeGate)

                    // This is the exact lifecycle point guarded by the initialization close bypass.
                    Vitest.expect(vault.isInitializingArc).toBe (true)
                    Vitest.expect(vault.Sync.IsBusyWriting).toBe (true)
                    Vitest.expect(vault.path).toEqual (Some expectedPath)
                    Vitest.expect(vault.arc.IsSome).toBe (true)

                    initializationWasActiveWhenClosed <- vault.isInitializingArc
                    writeWasBusyWhenClosed <- vault.Sync.IsBusyWriting
                    windowState.TriggerClose()

                    Vitest.expect(initializationWasActiveWhenClosed).toBe (true)
                    Vitest.expect(writeWasBusyWhenClosed).toBe (true)
                    Vitest.expect(windowState.PreventedCloseCount()).toBe (0)
                    // The dirty-state notification is the only send; no save-before-close request follows it.
                    Vitest.expect(windowState.SentMessages.Count).toBe (1)
                    Vitest.expect(windowState.IsDestroyed()).toBe (true)
                    Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(windowId)).toBe (false)

                    releaseWrite ()
                    do! writeScope
                finally
                    ARC_VAULTS.Vaults.Remove(windowId) |> ignore
            }
        )

        Vitest.test (
            "createARC treats a destroyed target during pending renderer load as pre-write cancellation",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-create-destroyed-renderer-load-"
                let originatingWindowId = 54
                let targetWindowId = 55
                let identifier = "Never Written ARC"
                let loadError = exn "ERR_FAILED"

                let originatingWindow =
                    (createTestWindow (testWindowOptions originatingWindowId)).Window

                let originatingVault = ArcVault(originatingWindow)
                originatingVault.path <- Some "C:/already-open-create-load-cancellation"
                originatingVault.SetArc(ARC("Originating ARC"))

                let expectedPath =
                    ARCtrl.ArcPathHelper.combine rootPath identifier |> PathHelpers.normalizePath

                let targetWindowState =
                    createTestWindow {
                        testWindowOptions targetWindowId with
                            LoadBehavior = ControlLoad
                    }

                setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)
                setBrowserWindowFactory (fun _ -> targetWindowState.Window :> obj)
                setShowOpenDialog (fun _ _ -> createObj [ "canceled" ==> false; "filePaths" ==> [| rootPath |] ])
                ARC_VAULTS.Vaults.Add(originatingWindowId, originatingVault)

                let cleanup () = promise {
                    ARC_VAULTS.Vaults.Remove(originatingWindowId) |> ignore
                    ARC_VAULTS.Vaults.Remove(targetWindowId) |> ignore
                    do! TestHelpers.removeDirectoryAsync rootPath
                }

                let operation () = promise {
                    let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)

                    let request: CreateArcRequest = {
                        identifier = identifier
                        initGit = false
                    }

                    let createOperation = api.createARC request
                    do! targetWindowState.LoadStarted
                    Vitest.expect(targetWindowState.CloseHandlerAttached()).toBe (true)
                    Vitest.expect(targetWindowState.ClosedHandlerAttached()).toBe (true)
                    targetWindowState.Destroy()
                    targetWindowState.RejectLoad(loadError)

                    match! createOperation with
                    | Ok CreateArcOutcome.Cancelled -> ()
                    | Ok outcome -> failwithf "Expected pre-write Cancelled, received %A." outcome
                    | Error error -> failwithf "Expected non-error cancellation, received %s." error.Message

                    Vitest.expect(targetWindowState.IsDestroyed()).toBe (true)
                    Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(targetWindowId)).toBe (false)

                    let! arcDirectoryExists = TestHelpers.pathExistsAsync expectedPath
                    Vitest.expect(arcDirectoryExists).toBe (false)

                }

                return! withAsyncCleanup cleanup operation
            }
        )

        Vitest.test (
            "createARC does not infer creation when a pre-existing ARC remains after renderer-load cancellation",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-create-existing-load-cancellation-"
                let originatingWindowId = 56
                let targetWindowId = 57
                let identifier = "Existing ARC"
                let loadError = exn "ERR_FAILED"

                let originatingWindow =
                    (createTestWindow (testWindowOptions originatingWindowId)).Window

                let originatingVault = ArcVault(originatingWindow)
                originatingVault.path <- Some "C:/already-open-existing-create-cancellation"
                originatingVault.SetArc(ARC("Originating ARC"))

                let expectedPath =
                    ARCtrl.ArcPathHelper.combine rootPath identifier |> PathHelpers.normalizePath

                let existingArc = ARC(identifier)
                do! existingArc.WriteAsync expectedPath

                let targetWindowState =
                    createTestWindow {
                        testWindowOptions targetWindowId with
                            LoadBehavior = ControlLoad
                    }

                setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)
                setBrowserWindowFactory (fun _ -> targetWindowState.Window :> obj)
                setShowOpenDialog (fun _ _ -> createObj [ "canceled" ==> false; "filePaths" ==> [| rootPath |] ])
                ARC_VAULTS.Vaults.Add(originatingWindowId, originatingVault)

                let cleanup () = promise {
                    ARC_VAULTS.Vaults.Remove(originatingWindowId) |> ignore
                    ARC_VAULTS.Vaults.Remove(targetWindowId) |> ignore
                    do! TestHelpers.removeDirectoryAsync rootPath
                }

                let operation () = promise {
                    let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)

                    let request: CreateArcRequest = {
                        identifier = identifier
                        initGit = false
                    }

                    let createOperation = api.createARC request
                    do! targetWindowState.LoadStarted
                    Vitest.expect(targetWindowState.CloseHandlerAttached()).toBe (true)
                    Vitest.expect(targetWindowState.ClosedHandlerAttached()).toBe (true)
                    targetWindowState.Destroy()
                    targetWindowState.RejectLoad(loadError)

                    match! createOperation with
                    | Ok CreateArcOutcome.Cancelled -> ()
                    | Ok outcome -> failwithf "Expected pre-create Cancelled, received %A." outcome
                    | Error error -> failwithf "Expected non-error cancellation, received %s." error.Message

                    Vitest.expect(targetWindowState.IsDestroyed()).toBe (true)
                    Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(targetWindowId)).toBe (false)

                    let investigationPath =
                        ARCtrl.ArcPathHelper.combine expectedPath ARCtrl.ArcPathHelper.InvestigationFileName

                    let! investigationFileExists = TestHelpers.pathExistsAsync investigationPath
                    Vitest.expect(investigationFileExists).toBe (true)

                }

                return! withAsyncCleanup cleanup operation
            }
        )

        Vitest.test (
            "createARC resolves CreatedButClosed when the new window closes during post-write loading",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-ipc-create-close-during-load-"
                let originatingWindowId = 38
                let targetWindowId = 39
                let identifier = "Created Then Closed ARC"

                let originatingWindow =
                    (createTestWindow (testWindowOptions originatingWindowId)).Window

                let originatingVault = ArcVault(originatingWindow)
                originatingVault.path <- Some "C:/already-open-create-close"
                originatingVault.SetArc(ARC("Originating ARC"))

                let expectedPath =
                    ARCtrl.ArcPathHelper.combine rootPath identifier |> PathHelpers.normalizePath

                let mutable createdWindowCount = 0
                let mutable loadingVault: ArcVault option = None
                let mutable targetWasRegistered = false
                let mutable targetPathWasAssigned = false
                let mutable creationReachedPostWriteLoad = false
                let mutable watcherWasStarted = false
                let mutable vaultWasEmptyWhenShown = false

                let isArcLoadingAfterWrite () =
                    loadingVault <- ARC_VAULTS.TryGetVault(targetWindowId)

                    match loadingVault with
                    | Some vault ->
                        targetWasRegistered <- true
                        targetPathWasAssigned <- vault.path = Some expectedPath
                        creationReachedPostWriteLoad <- vault.arc.IsSome
                        watcherWasStarted <- vault.FileWatcher.Watcher.IsSome

                        targetWasRegistered
                        && targetPathWasAssigned
                        && creationReachedPostWriteLoad
                        && watcherWasStarted
                        && vault.isInitializingArc
                        && not vault.Sync.IsBusyWriting
                        && vault.hasUnsavedArcChanges
                    | None -> false

                let targetWindowState =
                    createTestWindow {
                        testWindowOptions targetWindowId with
                            OnShow =
                                fun () ->
                                    vaultWasEmptyWhenShown <-
                                        ARC_VAULTS.TryGetVault(targetWindowId)
                                        |> Option.exists (fun vault -> vault.path.IsNone && vault.arc.IsNone)
                    }

                let mutable arcWasLoadingAfterWriteWhenClosed = false

                setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)

                setBrowserWindowFactory (fun _ ->
                    createdWindowCount <- createdWindowCount + 1
                    targetWindowState.Window :> obj
                )

                setShowOpenDialog (fun _ _ -> createObj [ "canceled" ==> false; "filePaths" ==> [| rootPath |] ])
                ARC_VAULTS.Vaults.Add(originatingWindowId, originatingVault)

                Vitest.vi.stubEnv ("ARCITISA_TEST_USER_DATA", Some rootPath)

                let versionControlHost =
                    Main.VersionControl.VersionControlRuntime.createProduction
                        Main.VersionControl.WorkspaceSessionHost.windowOwnerOf
                    |> Main.VersionControl.WorkspaceSessionHost.WorkspaceSessionHost

                Main.VersionControl.WorkspaceSessionHost.initialize versionControlHost

                let cleanup () = promise {
                    match loadingVault with
                    | Some vault -> do! vault.FileWatcher.Stop()
                    | None -> ()

                    ARC_VAULTS.Vaults.Remove(originatingWindowId) |> ignore
                    ARC_VAULTS.Vaults.Remove(targetWindowId) |> ignore
                    Main.VersionControl.WorkspaceSessionHost.resetForTests ()
                    Vitest.vi.unstubAllEnvs ()
                    do! TestHelpers.removeDirectoryAsync rootPath
                }

                let operation () = promise {
                    let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)

                    let request: CreateArcRequest = {
                        identifier = identifier
                        initGit = true
                    }

                    let createOperation = api.createARC request
                    do! waitUntil "post-write ARC reload pending" isArcLoadingAfterWrite
                    arcWasLoadingAfterWriteWhenClosed <- isArcLoadingAfterWrite ()
                    targetWindowState.TriggerClose()

                    match! createOperation with
                    | Ok(CreateArcOutcome.CreatedButClosed createdPath) ->
                        Vitest.expect(createdPath).toBe (expectedPath)
                    | Ok outcome -> failwithf "Expected CreatedButClosed, received %A." outcome
                    | Error error -> failwithf "Expected close-after-create to be non-error, received %s." error.Message

                    Vitest.expect(createdWindowCount).toBe (1)
                    Vitest.expect(targetWasRegistered).toBe (true)
                    Vitest.expect(targetWindowState.CloseHandlerAttached()).toBe (true)
                    Vitest.expect(targetWindowState.ClosedHandlerAttached()).toBe (true)
                    Vitest.expect(targetWindowState.WasShown()).toBe (true)
                    Vitest.expect(vaultWasEmptyWhenShown).toBe (true)
                    Vitest.expect(targetPathWasAssigned).toBe (true)
                    Vitest.expect(creationReachedPostWriteLoad).toBe (true)
                    Vitest.expect(arcWasLoadingAfterWriteWhenClosed).toBe (true)
                    Vitest.expect(targetWindowState.IsDestroyed()).toBe (true)
                    Vitest.expect(loadingVault.IsSome).toBe (true)
                    Vitest.expect(loadingVault.Value.FileWatcher.Watcher.IsNone).toBe (true)
                    Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(targetWindowId)).toBe (false)
                    Vitest.expect(targetWindowState.SendsAfterDestroy()).toBe (0)
                    Vitest.expect(targetWindowState.TitleWritesAfterDestroy()).toBe (0)

                    let! arcDirectoryExists = TestHelpers.pathExistsAsync expectedPath

                    let investigationPath =
                        ARCtrl.ArcPathHelper.combine expectedPath ARCtrl.ArcPathHelper.InvestigationFileName

                    let! investigationFileExists = TestHelpers.pathExistsAsync investigationPath
                    let! gitDirectoryExists = TestHelpers.pathExistsAsync (join [| expectedPath; ".git" |])
                    Vitest.expect(arcDirectoryExists).toBe (true)
                    Vitest.expect(investigationFileExists).toBe (true)
                    Vitest.expect(gitDirectoryExists).toBe (true)

                }

                return! withAsyncCleanup cleanup operation
            }
        )

        Vitest.test (
            "createARC resolves CreatedButClosed when the new window closes after startup but before file-tree publication",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-ipc-create-close-during-tree-"
                let originatingWindowId = 46
                let targetWindowId = 47
                let identifier = "Created During Tree Scan ARC"

                let originatingWindow =
                    (createTestWindow (testWindowOptions originatingWindowId)).Window

                let originatingVault = ArcVault(originatingWindow)
                originatingVault.path <- Some "C:/already-open-create-tree-race"
                originatingVault.SetArc(ARC("Originating ARC"))

                let expectedPath =
                    ARCtrl.ArcPathHelper.combine rootPath identifier |> PathHelpers.normalizePath

                let mutable createdWindowCount = 0
                let mutable targetVault: ArcVault option = None
                let mutable targetWasRegistered = false
                let mutable pathWasAssigned = false
                let mutable arcWasLoaded = false
                let mutable watcherWasStarted = false
                let mutable fileTreeWasEmpty = false
                let mutable vaultWasEmptyWhenShown = false

                let isArcStartedBeforeFileTreePublication () =
                    targetVault <- ARC_VAULTS.TryGetVault(targetWindowId)

                    match targetVault with
                    | Some vault ->
                        targetWasRegistered <- true
                        pathWasAssigned <- vault.path = Some expectedPath
                        arcWasLoaded <- vault.arc.IsSome
                        watcherWasStarted <- vault.FileWatcher.Watcher.IsSome
                        fileTreeWasEmpty <- vault.FileTree.Writer.Tree.Count = 0

                        pathWasAssigned
                        && arcWasLoaded
                        && watcherWasStarted
                        && fileTreeWasEmpty
                        && vault.isInitializingArc
                        && not vault.hasUnsavedArcChanges
                    | None -> false

                let targetWindowState =
                    createTestWindow {
                        testWindowOptions targetWindowId with
                            OnShow =
                                fun () ->
                                    vaultWasEmptyWhenShown <-
                                        ARC_VAULTS.TryGetVault(targetWindowId)
                                        |> Option.exists (fun vault -> vault.path.IsNone && vault.arc.IsNone)
                    }

                let mutable startupWasCompleteWhenClosed = false

                setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)

                setBrowserWindowFactory (fun _ ->
                    createdWindowCount <- createdWindowCount + 1
                    targetWindowState.Window :> obj
                )

                setShowOpenDialog (fun _ _ -> createObj [ "canceled" ==> false; "filePaths" ==> [| rootPath |] ])
                ARC_VAULTS.Vaults.Add(originatingWindowId, originatingVault)

                let cleanup () = promise {
                    match targetVault with
                    | Some vault -> do! vault.FileWatcher.Stop()
                    | None -> ()

                    ARC_VAULTS.Vaults.Remove(originatingWindowId) |> ignore
                    ARC_VAULTS.Vaults.Remove(targetWindowId) |> ignore
                    do! TestHelpers.removeDirectoryAsync rootPath
                }

                let operation () = promise {
                    let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)

                    let request: CreateArcRequest = {
                        identifier = identifier
                        initGit = false
                    }

                    let createOperation = api.createARC request

                    do!
                        waitUntil
                            "file-tree initialization pending after ARC creation"
                            isArcStartedBeforeFileTreePublication

                    startupWasCompleteWhenClosed <- isArcStartedBeforeFileTreePublication ()
                    targetWindowState.TriggerClose()

                    match! createOperation with
                    | Ok(CreateArcOutcome.CreatedButClosed createdPath) ->
                        Vitest.expect(createdPath).toBe (expectedPath)
                    | Ok outcome -> failwithf "Expected CreatedButClosed, received %A." outcome
                    | Error error -> failwithf "Expected close-after-create to be non-error, received %s." error.Message

                    Vitest.expect(createdWindowCount).toBe (1)
                    Vitest.expect(targetWasRegistered).toBe (true)
                    Vitest.expect(targetWindowState.CloseHandlerAttached()).toBe (true)
                    Vitest.expect(targetWindowState.ClosedHandlerAttached()).toBe (true)
                    Vitest.expect(targetWindowState.WasShown()).toBe (true)
                    Vitest.expect(vaultWasEmptyWhenShown).toBe (true)
                    Vitest.expect(pathWasAssigned).toBe (true)
                    Vitest.expect(arcWasLoaded).toBe (true)
                    Vitest.expect(watcherWasStarted).toBe (true)
                    Vitest.expect(fileTreeWasEmpty).toBe (true)
                    Vitest.expect(startupWasCompleteWhenClosed).toBe (true)
                    Vitest.expect(targetWindowState.IsDestroyed()).toBe (true)
                    Vitest.expect(targetVault.IsSome).toBe (true)
                    Vitest.expect(targetVault.Value.FileTree.Writer.Tree.Count).toBe (0)
                    Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(targetWindowId)).toBe (false)
                    Vitest.expect(targetWindowState.SendsAfterDestroy()).toBe (0)
                    Vitest.expect(targetWindowState.TitleWritesAfterDestroy()).toBe (0)

                    let! arcDirectoryExists = TestHelpers.pathExistsAsync expectedPath

                    let investigationPath =
                        ARCtrl.ArcPathHelper.combine expectedPath ARCtrl.ArcPathHelper.InvestigationFileName

                    let! investigationFileExists = TestHelpers.pathExistsAsync investigationPath
                    Vitest.expect(arcDirectoryExists).toBe (true)
                    Vitest.expect(investigationFileExists).toBe (true)

                }

                return! withAsyncCleanup cleanup operation
            }
        )

        Vitest.test (
            "createARC resolves Error when new-window creation fails",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-ipc-create-failure-"
                let originatingWindowId = 23
                let targetWindowId = 24
                let identifier = "Creation Failure ARC"
                let createError = exn "Expected new ARC renderer load failure"

                let originatingWindow =
                    (createTestWindow (testWindowOptions originatingWindowId)).Window

                let targetWindowState =
                    createTestWindow {
                        testWindowOptions targetWindowId with
                            LoadBehavior = FailLoadWith createError
                    }

                setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)
                setBrowserWindowFactory (fun _ -> targetWindowState.Window :> obj)

                setShowOpenDialog (fun _ _ -> createObj [ "canceled" ==> false; "filePaths" ==> [| rootPath |] ])

                let cleanup () = promise {
                    ARC_VAULTS.Vaults.Remove(targetWindowId) |> ignore
                    do! TestHelpers.removeDirectoryAsync rootPath
                }

                let operation () = promise {
                    let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)

                    let request: Arcitisa.Electron.Shared.IPCTypes.CreateArcRequest = {
                        identifier = identifier
                        initGit = false
                    }

                    match! api.createARC request with
                    | Ok _ -> failwith "Expected new ARC creation to fail."
                    | Error returnedError ->
                        Vitest.expect(returnedError).toBe (createError)
                        Vitest.expect(targetWindowState.IsDestroyed()).toBe (true)
                        Vitest.expect(ARC_VAULTS.Vaults.ContainsKey(targetWindowId)).toBe (false)

                    let requestedArcPath = join [| rootPath; identifier |]
                    let! requestedArcExists = TestHelpers.pathExistsAsync requestedArcPath
                    Vitest.expect(requestedArcExists).toBe (false)

                }

                return! withAsyncCleanup cleanup operation
            }
        )

        Vitest.test (
            "createARC resolves Error when the folder dialog throws",
            fun () -> promise {
                let originatingWindowId = 25

                let originatingWindow =
                    (createTestWindow (testWindowOptions originatingWindowId)).Window

                let dialogError = exn "Expected folder dialog failure"

                setBrowserWindowFromWebContents (fun _ -> originatingWindow :> obj)
                setShowOpenDialog (fun _ _ -> raise dialogError)

                let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId originatingWindowId)

                let request: Arcitisa.Electron.Shared.IPCTypes.CreateArcRequest = {
                    identifier = "Dialog Failure ARC"
                    initGit = false
                }

                match! api.createARC request with
                | Ok _ -> return failwith "Expected the throwing folder dialog to fail ARC creation."
                | Error returnedError -> Vitest.expect(returnedError).toBe (dialogError)
            }
        )

        Vitest.test (
            "RegisterVaultWithNewArc loads and shows the renderer before creating the ARC",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-registration-create-order-"
                let arcPath = join [| rootPath; "new-arc" |]
                let mutable vaultsRef: ArcVaults option = None
                let mutable vaultWasEmptyWhenShown = false
                let mutable arcDirectoryWasAbsentWhenShown = false
                let mutable registeredVault: ArcVault option = None

                let cleanup () = promise {
                    match registeredVault with
                    | Some vault -> do! vault.FileWatcher.Stop()
                    | None -> ()

                    do! TestHelpers.removeDirectoryAsync rootPath
                }

                let operation () = promise {
                    let windowId = 13

                    let windowState =
                        createTestWindow {
                            testWindowOptions windowId with
                                OnShow =
                                    fun () ->
                                        registeredVault <- vaultsRef.Value.TryGetVault(windowId)

                                        vaultWasEmptyWhenShown <-
                                            registeredVault
                                            |> Option.exists (fun vault -> vault.path.IsNone && vault.arc.IsNone)

                                        arcDirectoryWasAbsentWhenShown <- not (existsSync arcPath)
                        }

                    let vaults = ArcVaults()
                    vaultsRef <- Some vaults
                    setBrowserWindowFactory (fun _ -> windowState.Window :> obj)

                    let! returnedVault = vaults.RegisterVaultWithNewArc(arcPath, "New ARC")

                    Vitest.expect(returnedVault.window.id).toBe (windowId)
                    Vitest.expect(windowState.LifecycleWasAttachedWhenLoadStarted()).toBe (true)
                    Vitest.expect(windowState.WasShown()).toBe (true)
                    Vitest.expect(vaultWasEmptyWhenShown).toBe (true)
                    Vitest.expect(arcDirectoryWasAbsentWhenShown).toBe (true)
                    Vitest.expect(existsSync arcPath).toBe (true)
                    Vitest.expect(windowState.IsDestroyed()).toBe (false)
                    Vitest.expect(registeredVault.IsSome).toBe (true)
                    Vitest.expect(returnedVault).toBe (registeredVault.Value)
                    Vitest.expect(vaults.Vaults.ContainsKey(windowId)).toBe (true)

                }

                return! withAsyncCleanup cleanup operation
            }
        )

        Vitest.test (
            "RegisterVaultWithNewArc renderer-load failure does not create an ARC",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-registration-create-"
                let arcPath = join [| rootPath; "new-arc" |]
                let mutable initializedVault: ArcVault option = None
                let mutable vaultsRef: ArcVaults option = None

                try
                    let windowId = 19
                    let loadError = exn "Expected renderer load failure"

                    let windowState =
                        createTestWindow {
                            testWindowOptions windowId with
                                LoadBehavior = FailLoadWith loadError
                                OnLoad = fun () -> initializedVault <- vaultsRef.Value.TryGetVault(windowId)
                        }

                    setBrowserWindowFactory (fun _ -> windowState.Window :> obj)

                    let vaults = ArcVaults()
                    vaultsRef <- Some vaults

                    do!
                        expectRegistrationLoadFailure
                            loadError
                            vaults
                            windowId
                            windowState.IsDestroyed
                            (fun () -> vaults.RegisterVaultWithNewArc(arcPath, "New ARC"))

                    Vitest.expect(initializedVault.IsSome).toBe (true)
                    Vitest.expect(initializedVault.Value.FileWatcher.Watcher.IsNone).toBe (true)

                    let! arcDirectoryExists = TestHelpers.pathExistsAsync arcPath
                    Vitest.expect(arcDirectoryExists).toBe (false)

                    do! TestHelpers.removeDirectoryAsync rootPath
                with error ->
                    do! TestHelpers.removeDirectoryAsync rootPath
                    return raise error
            }
        )

        Vitest.test (
            "an import rollback failure keeps the window open and resets the close lifecycle",
            fun () -> promise {
                let mutable closeHandler: obj -> unit = ignore
                let mutable closeCount = 0
                let mutable preventedCloseCount = 0

                let window =
                    createObj [
                        "id" ==> 4
                        "title" ==> ""
                        "isDestroyed" ==> (fun () -> false)
                        "close" ==> (fun () -> closeCount <- closeCount + 1)
                        "on"
                        ==> (fun (eventName: string) (handler: obj -> unit) ->
                            if eventName = "close" then
                                closeHandler <- handler
                        )
                        "webContents"
                        ==> createObj [
                            "send" ==> (fun (_: string) (_: obj) -> ())
                            "isDestroyed" ==> (fun () -> false)
                        ]
                    ]
                    |> unbox<BrowserWindow>

                let vault = ArcVault(window)
                let abortController = Abort.AbortController.create ()

                vault.activeFileImport <-
                    Some {
                        State = {
                            requestId = "failed-rollback"
                            phase = FileImportPhase.Copying
                            progress = {
                                step = FileImportStep.Scanning
                                completedItems = 0
                                totalItems = 0
                            }
                        }
                        AbortController = abortController
                        Completion = JS.Constructors.Promise.resolve (Error(exn "EPERM during rollback"))
                    }

                let vaults = ArcVaults()
                vaults.OnCloseWindow(window, vault, window.id)

                let closeEvent =
                    createObj [
                        "preventDefault" ==> (fun () -> preventedCloseCount <- preventedCloseCount + 1)
                    ]

                closeHandler closeEvent
                do! Promise.sleep 0

                Vitest.expect(preventedCloseCount).toBe (1)
                Vitest.expect(closeCount).toBe (0)
                Vitest.expect(abortController.signal.aborted).toBe (true)
                Vitest.expect(vault.isWaitingForImportCleanup).toBe (false)
            }
        )

        Vitest.test (
            "Git metadata path detection excludes only exact .git path segments",
            fun () ->
                Vitest.expect(isGitMetadataPath ".git").toBe (true)
                Vitest.expect(isGitMetadataPath ".git/objects/ab/object").toBe (true)
                Vitest.expect(isGitMetadataPath "notes\\.GIT\\config").toBe (true)
                Vitest.expect(isGitMetadataPath ".gitignore").toBe (false)
                Vitest.expect(isGitMetadataPath ".gitattributes").toBe (false)
                Vitest.expect(isGitMetadataPath "notes/my.git/file.txt").toBe (false)
        )

        Vitest.test (
            "legacy isa_datamap paths are ignored in favor of the canonical workbook",
            fun () ->
                Vitest.expect(isLegacyDataMapPath "assays/assay_1/isa_datamap").toBe (true)
                Vitest.expect(isLegacyDataMapPath "assays/assay_1/ISA_DATAMAP").toBe (true)
                Vitest.expect(isLegacyDataMapPath "assays/assay_1/isa.datamap.xlsx").toBe (false)
                Vitest.expect(isLegacyDataMapPath "assays/isa_datamap/data.txt").toBe (false)
        )

        Vitest.test (
            "legacy isa_datamap file is migrated to the canonical workbook path",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-legacy-datamap-"

                try
                    let assayFolder = join [| rootPath; "assays"; "assay_1" |]
                    let legacyPath = join [| assayFolder; "isa_datamap" |]
                    let canonicalPath = join [| assayFolder; "isa.datamap.xlsx" |]
                    do! mkdirRecursiveAsync assayFolder
                    do! writeTextFileAsync legacyPath "legacy-content"

                    let! migratedPaths = migrateLegacyDataMapPathsAsync rootPath [| "assays/assay_1/isa_datamap" |]

                    Vitest.expect(migratedPaths).toEqual ([| "assays/assay_1/isa.datamap.xlsx" |])
                    Vitest.expect(existsSync legacyPath).toBe (false)
                    Vitest.expect(existsSync canonicalPath).toBe (true)

                    let! migratedContent = readFileAsync canonicalPath TextEncoding.Utf8
                    Vitest.expect(migratedContent).toBe ("legacy-content")
                    do! TestHelpers.removeDirectoryAsync rootPath
                with error ->
                    do! TestHelpers.removeDirectoryAsync rootPath
                    return raise error
            }
        )

        Vitest.test (
            "canonical DataMap workbook wins over a legacy isa_datamap file",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-canonical-datamap-"

                try
                    let assayFolder = join [| rootPath; "assays"; "assay_1" |]
                    let legacyPath = join [| assayFolder; "isa_datamap" |]
                    let canonicalPath = join [| assayFolder; "isa.datamap.xlsx" |]
                    do! mkdirRecursiveAsync assayFolder
                    do! writeTextFileAsync legacyPath "legacy-content"
                    do! writeTextFileAsync canonicalPath "canonical-content"

                    let! migratedPaths =
                        migrateLegacyDataMapPathsAsync rootPath [|
                            "assays/assay_1/isa_datamap"
                            "assays/assay_1/isa.datamap.xlsx"
                        |]

                    Vitest.expect(migratedPaths).toEqual ([| "assays/assay_1/isa.datamap.xlsx" |])
                    Vitest.expect(existsSync legacyPath).toBe (true)

                    let! canonicalContent = readFileAsync canonicalPath TextEncoding.Utf8
                    Vitest.expect(canonicalContent).toBe ("canonical-content")
                    do! TestHelpers.removeDirectoryAsync rootPath
                with error ->
                    do! TestHelpers.removeDirectoryAsync rootPath
                    return raise error
            }
        )

        Vitest.test (
            "ARCitISA write contracts contain only targeted scaffold and ARC files",
            fun () ->
                let arc = ARC("TargetedWriteArc")
                addDataMapToAllEntityTypes arc
                arc.SetLicenseFulltext("license text")

                arc.SetFilePaths(
                    [|
                        ".git/config"
                        "payload.txt"
                        "missing-payload.txt"
                        "assays/Assay With DataMap/README.md"
                    |]
                )

                let actualPaths = arc.GetWriteContractsArcitisa() |> Array.map _.Path |> Array.sort

                let expectedPaths =
                    [|
                        ".gitignore"
                        "LICENSE"
                        "assays/.gitkeep"
                        "assays/Assay With DataMap/README.md"
                        "assays/Assay With DataMap/dataset/.gitkeep"
                        "assays/Assay With DataMap/protocols/.gitkeep"
                        "assays/Assay With DataMap/isa.assay.xlsx"
                        "assays/Assay With DataMap/isa.datamap.xlsx"
                        "isa.investigation.xlsx"
                        "runs/.gitkeep"
                        "runs/Run With DataMap/README.md"
                        "runs/Run With DataMap/isa.datamap.xlsx"
                        "runs/Run With DataMap/isa.run.xlsx"
                        "studies/.gitkeep"
                        "studies/Study With DataMap/README.md"
                        "studies/Study With DataMap/resources/.gitkeep"
                        "studies/Study With DataMap/protocols/.gitkeep"
                        "studies/Study With DataMap/isa.datamap.xlsx"
                        "studies/Study With DataMap/isa.study.xlsx"
                        "workflows/.gitkeep"
                        "workflows/Workflow With DataMap/README.md"
                        "workflows/Workflow With DataMap/isa.datamap.xlsx"
                        "workflows/Workflow With DataMap/isa.workflow.xlsx"
                    |]
                    |> Array.sort

                Vitest.expect(actualPaths).toEqual (expectedPaths)
        )

        Vitest.test (
            "TryWriteAsyncArcitisa writes default gitignore without creating notes scaffolding",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-default-gitignore-"
                let arcPath = join [| rootPath; "arc" |]
                let gitignorePath = join [| arcPath; ".gitignore" |]
                let notesReadmePath = join [| arcPath; NotesRootFolderName; NotesReadmeFileName |]

                try
                    do! mkdirRecursiveAsync arcPath

                    let arc = ARC("ScaffoldArc")

                    match! arc.TryWriteAsyncArcitisa(arcPath) with
                    | Error errors -> failwith (String.concat "\n" errors)
                    | Ok _ -> ()

                    let! gitignoreContent = readFileAsync gitignorePath TextEncoding.Utf8
                    let! notesReadmeExists = TestHelpers.pathExistsAsync notesReadmePath
                    Vitest.expect(gitignoreContent).toBe (arctrlDefaultGitignoreContent ())
                    Vitest.expect(notesReadmeExists).toBe (false)
                    do! TestHelpers.removeDirectoryAsync rootPath
                with error ->
                    do! TestHelpers.removeDirectoryAsync rootPath
                    return raise error
            }
        )

        Vitest.test (
            "TryWriteAsyncArcitisa preserves payload and does not create unmanaged file-tree entries",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-targeted-write-"
                let arcPath = join [| rootPath; "arc" |]
                let gitFolder = join [| arcPath; ".git" |]
                let assayFolder = join [| arcPath; "assays"; "Assay 1" |]
                let payloadPath = join [| arcPath; "payload.txt" |]
                let gitConfigPath = join [| gitFolder; "config" |]
                let readmePath = join [| assayFolder; "README.md" |]
                let missingPayloadPath = join [| arcPath; "missing-payload.txt" |]

                try
                    do! mkdirRecursiveAsync gitFolder
                    do! mkdirRecursiveAsync assayFolder
                    do! writeTextFileAsync payloadPath "payload"
                    do! writeTextFileAsync gitConfigPath "git-config"
                    do! writeTextFileAsync readmePath "readme"

                    let arc = ARC("TargetedWriteArc")
                    arc.AddAssay(ArcAssay("Assay 1"))

                    arc.SetFilePaths(
                        [|
                            ".git/config"
                            "payload.txt"
                            "missing-payload.txt"
                            "assays/Assay 1/README.md"
                        |]
                    )

                    match! arc.TryWriteAsyncArcitisa(arcPath) with
                    | Error errors -> failwith (String.concat "\n" errors)
                    | Ok _ -> ()

                    let! payload = readFileAsync payloadPath TextEncoding.Utf8
                    let! gitConfig = readFileAsync gitConfigPath TextEncoding.Utf8
                    let! readme = readFileAsync readmePath TextEncoding.Utf8
                    let! missingPayloadExists = TestHelpers.pathExistsAsync missingPayloadPath

                    let! assayFileExists = TestHelpers.pathExistsAsync (join [| assayFolder; "isa.assay.xlsx" |])

                    let! collectionGitKeepExists =
                        TestHelpers.pathExistsAsync (join [| arcPath; "assays"; ".gitkeep" |])

                    Vitest.expect(payload).toBe ("payload")
                    Vitest.expect(gitConfig).toBe ("git-config")
                    Vitest.expect(readme).toBe ("readme")
                    Vitest.expect(missingPayloadExists).toBe (false)
                    Vitest.expect(assayFileExists).toBe (true)
                    Vitest.expect(collectionGitKeepExists).toBe (true)
                    do! TestHelpers.removeDirectoryAsync rootPath
                with error ->
                    do! TestHelpers.removeDirectoryAsync rootPath
                    return raise error
            }
        )

        Vitest.test (
            "ARC vault save preserves note markdown files",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-save-notes-"
                    "NotesPreservingArc"
                    ignore
                    (fun arcPath -> promise {
                        let rootNotesFolder = join [| arcPath; "notes"; "2026-04-27"; "root_note" |]
                        let studyNotesFolder = join [| arcPath; "notes"; "2026-04-27"; "study_note" |]
                        let rootNotePath = join [| rootNotesFolder; "root_note.md" |]
                        let studyNotePath = join [| studyNotesFolder; "study_note.md" |]

                        let rootNoteContent = "---\ntitle: Root note\n---\n\nRoot note body."
                        let studyNoteContent = "---\ntitle: Study note\n---\n\nStudy note body."

                        do! mkdirRecursiveAsync rootNotesFolder
                        do! mkdirRecursiveAsync studyNotesFolder
                        do! writeTextFileAsync rootNotePath rootNoteContent
                        do! writeTextFileAsync studyNotePath studyNoteContent

                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath
                        do! vault.LoadArc()

                        vault.arc.Value.Title <- Some "Saved title"
                        vault.arc.Value.StaticHash <- 0

                        match! vault.WriteArc() with
                        | Error error -> failwith error.Message
                        | Ok _ -> ()

                        let! rootNoteAfterSave = readFileAsync rootNotePath TextEncoding.Utf8
                        let! studyNoteAfterSave = readFileAsync studyNotePath TextEncoding.Utf8
                        let! persistedArc = TestHelpers.loadArcAsync arcPath

                        Vitest.expect(rootNoteAfterSave).toBe (rootNoteContent)
                        Vitest.expect(studyNoteAfterSave).toBe (studyNoteContent)
                        Vitest.expect(persistedArc.Title).toEqual (Some "Saved title")
                    })
        )

        Vitest.test (
            "ARC loading and writing ignore Git metadata and preserve payload",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-load-arc-ignore-git-"
                    "IgnoreGitArc"
                    ignore
                    (fun arcPath -> promise {
                        let gitObjectFolder = join [| arcPath; ".git"; "objects"; "ab" |]
                        let nestedGitFolder = join [| arcPath; "notes"; ".git" |]
                        let payloadPath = join [| arcPath; "payload.txt" |]
                        let gitObjectPath = join [| gitObjectFolder; "object" |]
                        do! mkdirRecursiveAsync gitObjectFolder
                        do! mkdirRecursiveAsync nestedGitFolder
                        do! writeTextFileAsync gitObjectPath "git-object"
                        do! writeTextFileAsync (join [| nestedGitFolder; "config" |]) "nested-git-config"
                        do! writeTextFileAsync payloadPath "payload"

                        let! loadResult = ARC.LoadAsyncArcitisa arcPath
                        let loadedArc = TestHelpers.expectLoadedArc loadResult
                        let paths = loadedArc.FileSystem.Tree.ToFilePaths()

                        Vitest.expect(paths |> Array.exists isGitMetadataPath).toBe (false)

                        loadedArc.SetFilePaths(Array.append paths [| ".git/objects/ab/object" |])
                        loadedArc.Title <- Some "Saved title"
                        do! loadedArc.UpdateAsync arcPath

                        let! payload = readFileAsync payloadPath TextEncoding.Utf8
                        let! gitObject = readFileAsync gitObjectPath TextEncoding.Utf8
                        Vitest.expect(payload).toBe ("payload")
                        Vitest.expect(gitObject).toBe ("git-object")
                    })
        )

        Vitest.test (
            "normal ARC save does not restore deleted DTO-less files from a stale file tree",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-save-deleted-file-"
                    "DeletedFileArc"
                    ignore
                    (fun arcPath -> promise {
                        let payloadPath = join [| arcPath; "payload.txt" |]
                        let collectionGitKeepPath = join [| arcPath; "assays"; ".gitkeep" |]
                        do! writeTextFileAsync payloadPath "payload"

                        let! loadResult = ARC.LoadAsyncArcitisa arcPath
                        let loadedArc = TestHelpers.expectLoadedArc loadResult
                        // Structural loading no longer lists payload files, so the stale tree is built explicitly.
                        let stalePaths =
                            Array.append (loadedArc.FileSystem.Tree.ToFilePaths()) [|
                                "payload.txt"
                                "assays/.gitkeep"
                            |]

                        loadedArc.SetFilePaths stalePaths

                        Vitest.expect(stalePaths |> Array.contains "payload.txt").toBe (true)
                        Vitest.expect(stalePaths |> Array.contains "assays/.gitkeep").toBe (true)

                        do! rmAsync payloadPath (RmOptions())
                        do! rmAsync collectionGitKeepPath (RmOptions())

                        loadedArc.Title <- Some "Saved title"
                        do! loadedArc.UpdateAsync arcPath

                        let! payloadExists = TestHelpers.pathExistsAsync payloadPath
                        let! collectionGitKeepExists = TestHelpers.pathExistsAsync collectionGitKeepPath
                        Vitest.expect(payloadExists).toBe (false)
                        Vitest.expect(collectionGitKeepExists).toBe (false)

                        let! reloadedArc = TestHelpers.loadArcAsync arcPath
                        Vitest.expect(reloadedArc.Title).toEqual (Some "Saved title")
                    })
        )

        Vitest.test (
            "LoadArc reports load errors without crashing the printf formatter",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-load-arc-error-"

                try
                    let vault = ArcVault(TestHelpers.testWindow ())
                    vault.path <- Some rootPath

                    let mutable capturedError: exn option = None

                    try
                        do! vault.LoadArc()
                    with error ->
                        capturedError <- Some error

                    match capturedError with
                    | None ->
                        do! TestHelpers.removeDirectoryAsync rootPath
                        return failwith "Expected LoadArc to fail for an invalid ARC folder."
                    | Some error ->
                        Vitest.expect(error.Message).toContain ("[ARCitISA-0] Unable to load ARC:")
                        Vitest.expect(error.Message).not.toContain ("fmt.cont")
                        do! TestHelpers.removeDirectoryAsync rootPath
                with error ->
                    do! TestHelpers.removeDirectoryAsync rootPath
                    return raise error
            }
        )

        Vitest.test (
            "RenameOpenArcRoot moves the active ARC folder and updates the vault path",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-rename-arc-root-"
                    "RenameRootArc"
                    ignore
                    (fun arcPath -> promise {
                        let targetPath =
                            join [| dirname arcPath; "renamed-arc" |] |> PathHelpers.normalizePath

                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath

                        do! vault.LoadArc()

                        match! vault.RenameOpenArcRoot "renamed-arc" with
                        | Error error -> failwith error.Message
                        | Ok renamedPath ->
                            Vitest.expect(renamedPath).toBe (targetPath)
                            Vitest.expect(vault.path).toEqual (Some targetPath)

                            let! oldPathExists = TestHelpers.pathExistsAsync arcPath
                            let! newPathExists = TestHelpers.pathExistsAsync targetPath
                            Vitest.expect(oldPathExists).toBe (false)
                            Vitest.expect(newPathExists).toBe (true)

                            let! reloadedArc = TestHelpers.loadArcAsync targetPath
                            Vitest.expect(reloadedArc.Identifier).toBe ("RenameRootArc")
                    })
        )

        Vitest.test (
            "RenameOpenArcRoot clears pending watcher state before moving the active ARC",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-rename-arc-root-watcher-"
                    "RenameRootWatcherArc"
                    ignore
                    (fun arcPath -> promise {
                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath
                        do! vault.LoadArc()

                        let timeoutId = Fable.Core.JS.setTimeout (fun () -> ()) 60000

                        vault.FileWatcher.ReloadArcTimeout <- Some timeoutId

                        vault.FileWatcher.PendingEvents.Add {
                            EventName = "change"
                            RelativePath = "isa.investigation.xlsx"
                            AbsolutePath = join [| arcPath; "isa.investigation.xlsx" |]
                        }

                        try
                            match! vault.RenameOpenArcRoot "renamed-arc-watcher" with
                            | Error error -> failwith error.Message
                            | Ok _ ->
                                Vitest.expect(vault.FileWatcher.ReloadArcTimeout).toEqual (None)
                                Vitest.expect(vault.FileWatcher.PendingEvents.Count).toBe (0)
                        finally
                            vault.FileWatcher.ReloadArcTimeout |> Option.iter Fable.Core.JS.clearTimeout
                    })
        )

        Vitest.test (
            "RenameOpenArcRoot rejects destination conflicts without moving the active ARC",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-rename-arc-root-conflict-"
                    "RenameRootConflictArc"
                    ignore
                    (fun arcPath -> promise {
                        let targetPath =
                            join [| dirname arcPath; "existing-arc" |] |> PathHelpers.normalizePath

                        do! mkdirRecursiveAsync targetPath

                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath
                        do! vault.LoadArc()

                        match! vault.RenameOpenArcRoot "existing-arc" with
                        | Ok _ -> failwith "Expected active ARC root rename to reject an existing destination."
                        | Error error ->
                            let sourcePath = resolve [| arcPath |] |> PathHelpers.normalizePath

                            Vitest
                                .expect(error.Message)
                                .toBe (
                                    $"Cannot rename '{sourcePath}' to '{targetPath}' because the destination already exists."
                                )

                            Vitest.expect(vault.path).toEqual (Some arcPath)

                            let! oldPathExists = TestHelpers.pathExistsAsync arcPath
                            let! targetPathExists = TestHelpers.pathExistsAsync targetPath
                            Vitest.expect(oldPathExists).toBe (true)
                            Vitest.expect(targetPathExists).toBe (true)
                    })
        )

        Vitest.test (
            "RenameOpenArcRoot refuses while a write runs and renames after it ends",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-rename-arc-root-busy-"
                    "RenameRootBusyArc"
                    ignore
                    (fun arcPath -> promise {
                        let targetPath =
                            join [| dirname arcPath; "renamed-arc-busy" |] |> PathHelpers.normalizePath

                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath
                        do! vault.LoadArc()

                        let mutable releaseWrite = ignore

                        let writeGate =
                            JS.Constructors.Promise.Create(fun resolve _ -> releaseWrite <- fun () -> resolve ())

                        let writeScope = vault.Sync.WithExternalOperationScope(false, fun () -> writeGate)

                        match! vault.RenameOpenArcRoot "renamed-arc-busy" with
                        | Ok _ -> failwith "Expected the ARC root rename to wait for the running write."
                        | Error _ ->
                            Vitest.expect(vault.path).toEqual (Some arcPath)
                            let! oldPathExists = TestHelpers.pathExistsAsync arcPath
                            let! targetPathExists = TestHelpers.pathExistsAsync targetPath
                            Vitest.expect(oldPathExists).toBe (true)
                            Vitest.expect(targetPathExists).toBe (false)

                        releaseWrite ()
                        do! writeScope

                        match! vault.RenameOpenArcRoot "renamed-arc-busy" with
                        | Error error -> failwith error.Message
                        | Ok renamedPath -> Vitest.expect(renamedPath).toBe (targetPath)
                    })
        )

        Vitest.test (
            "LoadArc repairs zero-byte canonical ARC workbooks before retrying",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-load-arc-repair-"
                    "RepairArc"
                    ignore
                    (fun arcPath -> promise {
                        let assayFolder = join [| arcPath; "assays"; "New Assay" |]
                        let assayFile = join [| assayFolder; "isa.assay.xlsx" |]

                        do! mkdirRecursiveAsync assayFolder
                        do! writeTextFileAsync assayFile ""

                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath

                        do! vault.LoadArc()

                        Vitest.expect(vault.arc.IsSome).toBe (true)
                        Vitest.expect(vault.arc.Value.ContainsAssay("New Assay")).toBe (true)
                        Vitest.expect(vault.hasUnsavedArcChanges).toBe (false)
                        Vitest.expect(vault.arc.Value.hasInMemoryChanges ()).toBe (false)

                        let! reloadedArc = TestHelpers.loadArcAsync arcPath
                        Vitest.expect(reloadedArc.ContainsAssay("New Assay")).toBe (true)
                    })
        )

        Vitest.test (
            "LoadArc baselines loaded datamap hashes without marking the ARC dirty",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-load-arc-datamap-baseline-"
                    "DatamapBaselineArc"
                    addDataMapToAllEntityTypes
                    (fun arcPath -> promise {
                        let vault = ArcVault(TestHelpers.testWindow ())
                        vault.path <- Some arcPath

                        do! vault.LoadArc()

                        Vitest.expect(vault.arc.IsSome).toBe (true)
                        Vitest.expect(vault.hasUnsavedArcChanges).toBe (false)
                        Vitest.expect(vault.arc.Value.hasInMemoryChanges ()).toBe (false)

                        let loadedArc = vault.arc.Value
                        Vitest.expect(loadedArc.GetAssay("Assay With DataMap").Datamap.Value.StaticHash).not.toBe (0)
                        Vitest.expect(loadedArc.GetStudy("Study With DataMap").Datamap.Value.StaticHash).not.toBe (0)

                        Vitest
                            .expect(loadedArc.GetWorkflow("Workflow With DataMap").Datamap.Value.StaticHash)
                            .not.toBe (0)

                        Vitest.expect(loadedArc.GetRun("Run With DataMap").Datamap.Value.StaticHash).not.toBe (0)
                    })
        )

        Vitest.test (
            "CreateARC write failure restores the current empty vault and leaves it reusable",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-create-write-rollback-"
                let blockedParent = join [| rootPath; "not-a-directory" |]
                let failedArcPath = join [| blockedParent; "failed-arc" |]
                let reusableArcPath = join [| rootPath; "reusable-arc" |]
                let windowId = 71
                let windowState = createTestWindow (testWindowOptions windowId)
                let sentMessages = windowState.SentMessages
                let vault = ArcVault(windowState.Window)
                let vaults = ArcVaults()
                let seededEntry = FileEntry.create ("seeded.txt", "seeded.txt", false)
                let mutable createdWindowCount = 0

                vault.FileTree.Writer.Tree.SetRoot seededEntry
                vaults.Vaults.Add(windowId, vault)
                do! writeTextFileAsync blockedParent "This file prevents creation of a nested ARC directory."

                setBrowserWindowFactory (fun _ ->
                    createdWindowCount <- createdWindowCount + 1
                    failwith "A reusable current vault must not create another BrowserWindow."
                )

                try
                    let mutable creationError: exn option = None

                    try
                        do! vault.CreateARC(failedArcPath, "Failed ARC")
                    with error ->
                        creationError <- Some error

                    Vitest.expect(creationError.IsSome).toBe (true)
                    Vitest.expect(creationError.Value.Message).toContain ("Could not write ARC")
                    Vitest.expect(vault.path).toEqual (None)
                    Vitest.expect(vault.arc).toEqual (None)
                    Vitest.expect(vault.FileWatcher.Watcher).toEqual (None)
                    Vitest.expect(vault.FileTree.Writer.Tree.Count).toBe (0)
                    Vitest.expect(vault.hasUnsavedArcChanges).toBe (false)

                    Vitest
                        .expect(vault.window.title)
                        .toBe (Arcitisa.Electron.Shared.ApplicationVersion.windowTitle None)

                    Vitest
                        .expect(
                            sentMessages
                            |> Seq.exists (fun message ->
                                JS.JSON.stringify(message).Contains(PathHelpers.normalizePath failedArcPath)
                            )
                        )
                        .toBe (false)

                    let dirtyStateMessages =
                        sentMessages |> Seq.choose tryGetDirtyStateMessage |> Seq.toArray

                    Vitest.expect(dirtyStateMessages).toEqual ([| true; false |])

                    match! vaults.CreateOrFocusArc(windowId, reusableArcPath, "Reusable ARC") with
                    | ArcOpenDisposition.CreatedInCurrent createdPath ->
                        Vitest.expect(createdPath).toBe (PathHelpers.normalizePath reusableArcPath)
                    | disposition -> failwithf "Expected the current vault to be reused, received %A." disposition

                    Vitest.expect(createdWindowCount).toBe (0)
                    Vitest.expect(vault.path).toEqual (Some(PathHelpers.normalizePath reusableArcPath))
                    Vitest.expect(vault.arc.IsSome).toBe (true)
                    Vitest.expect(vault.FileWatcher.Watcher.IsSome).toBe (true)

                    do! vault.FileWatcher.Stop()
                    do! TestHelpers.removeDirectoryAsync rootPath
                with error ->
                    do! vault.FileWatcher.Stop()
                    do! TestHelpers.removeDirectoryAsync rootPath
                    return raise error
            }
        )

        Vitest.test (
            "CreateARC preserves the write failure when rollback dirty-state notification throws",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-create-notification-rollback-"
                let blockedParent = join [| rootPath; "not-a-directory" |]
                let failedArcPath = join [| blockedParent; "failed-arc" |]
                let rollbackError = exn "Expected rollback renderer notification failure."

                let windowState =
                    createTestWindow {
                        testWindowOptions 73 with
                            OnSend =
                                fun args ->
                                    match tryGetDirtyStateMessage args with
                                    | Some false -> raise rollbackError
                                    | _ -> ()
                    }

                let sentMessages = windowState.SentMessages
                let vault = ArcVault(windowState.Window)
                let seededEntry = FileEntry.create ("seeded.txt", "seeded.txt", false)
                vault.FileTree.Writer.Tree.SetRoot seededEntry
                do! writeTextFileAsync blockedParent "This file prevents creation of a nested ARC directory."

                try
                    let mutable creationError: exn option = None

                    try
                        do! vault.CreateARC(failedArcPath, "Failed ARC")
                    with error ->
                        creationError <- Some error

                    Vitest.expect(creationError.IsSome).toBe (true)
                    Vitest.expect(vault.path).toEqual (None)
                    Vitest.expect(vault.arc).toEqual (None)
                    Vitest.expect(vault.FileWatcher.Watcher).toEqual (None)
                    Vitest.expect(vault.FileTree.Writer.Tree.Count).toBe (0)
                    Vitest.expect(vault.hasUnsavedArcChanges).toBe (false)
                    Vitest.expect(creationError.Value).not.toBe (rollbackError)
                    Vitest.expect(creationError.Value.Message).toContain ("Could not write ARC")
                    Vitest.expect(creationError.Value.Message).not.toContain (rollbackError.Message)

                    let dirtyStateMessages =
                        sentMessages |> Seq.choose tryGetDirtyStateMessage |> Seq.toArray

                    Vitest.expect(dirtyStateMessages).toEqual ([| true; false |])

                    do! TestHelpers.removeDirectoryAsync rootPath
                with error ->
                    do! vault.FileWatcher.Stop()
                    do! TestHelpers.removeDirectoryAsync rootPath
                    return raise error
            }
        )

        Vitest.test (
            "CreateARC Startup failure preserves the written ARC while restoring the empty vault",
            fun () -> promise {
                let! rootPath = TestHelpers.createTempDirectoryAsync "arcitisa-create-startup-rollback-"
                let arcPath = join [| rootPath; "written-arc" |]
                let startupError = exn "Expected ARC reload title failure."

                let windowState =
                    createTestWindow {
                        testWindowOptions 72 with
                            OnTitleWrite =
                                fun writeCount _ ->
                                    if writeCount = 2 then
                                        raise startupError
                    }

                let sentMessages = windowState.SentMessages
                let vault = ArcVault(windowState.Window)
                let seededEntry = FileEntry.create ("seeded.txt", "seeded.txt", false)
                vault.FileTree.Writer.Tree.SetRoot seededEntry

                try
                    let mutable creationError: exn option = None

                    try
                        do! vault.CreateARC(arcPath, "Persisted ARC")
                    with error ->
                        creationError <- Some error

                    Vitest.expect(creationError).toEqual (Some startupError)
                    Vitest.expect(vault.path).toEqual (None)
                    Vitest.expect(vault.arc).toEqual (None)
                    Vitest.expect(vault.FileWatcher.Watcher).toEqual (None)
                    Vitest.expect(vault.FileTree.Writer.Tree.Count).toBe (0)
                    Vitest.expect(vault.hasUnsavedArcChanges).toBe (false)

                    Vitest
                        .expect(vault.window.title)
                        .toBe (Arcitisa.Electron.Shared.ApplicationVersion.windowTitle None)

                    Vitest
                        .expect(
                            sentMessages
                            |> Seq.exists (fun message ->
                                JS.JSON.stringify(message).Contains(PathHelpers.normalizePath arcPath)
                            )
                        )
                        .toBe (false)

                    let investigationPath =
                        ARCtrl.ArcPathHelper.combine arcPath ARCtrl.ArcPathHelper.InvestigationFileName

                    let! arcDirectoryExists = TestHelpers.pathExistsAsync arcPath
                    let! investigationExists = TestHelpers.pathExistsAsync investigationPath
                    Vitest.expect(arcDirectoryExists).toBe (true)
                    Vitest.expect(investigationExists).toBe (true)

                    do! TestHelpers.removeDirectoryAsync rootPath
                with error ->
                    do! vault.FileWatcher.Stop()
                    do! TestHelpers.removeDirectoryAsync rootPath
                    return raise error
            }
        )

        Vitest.test (
            "OpenARC clears pre-existing vault state after opening a non-ARC folder fails",
            fun () -> promise {
                let! folderPath = TestHelpers.createTempDirectoryAsync "arcitisa-open-invalid-arc-"

                try
                    let vault = ArcVault(TestHelpers.testWindow ())
                    let seededEntry = FileEntry.create ("seeded.txt", "seeded.txt", false)
                    vault.FileTree.Writer.Tree.SetRoot seededEntry
                    let mutable failed = false

                    Vitest.expect(vault.FileTree.Writer.Tree.Count).toBe (1)

                    try
                        do! vault.OpenARC folderPath
                    with _ ->
                        failed <- true

                    Vitest.expect(failed).toBe (true)
                    Vitest.expect(vault.path).toEqual (None)
                    Vitest.expect(vault.arc).toEqual (None)
                    Vitest.expect(vault.FileWatcher.Watcher).toEqual (None)
                    Vitest.expect(vault.FileTree.Writer.Tree.Count).toBe (0)
                    do! TestHelpers.removeDirectoryAsync folderPath
                with error ->
                    do! TestHelpers.removeDirectoryAsync folderPath
                    return raise error
            }
        )

        Vitest.test (
            "Startup does not start a watcher when ARC loading fails",
            fun () -> promise {
                let! folderPath = TestHelpers.createTempDirectoryAsync "arcitisa-invalid-arc-startup-"

                try
                    let vault = ArcVault(TestHelpers.testWindow ())
                    vault.path <- Some folderPath
                    let mutable startupError: exn option = None

                    try
                        do! vault.Startup()
                    with error ->
                        startupError <- Some error

                    Vitest.expect(startupError.IsSome).toBe (true)
                    Vitest.expect(startupError.Value.Message).toContain (ARCtrl.ArcPathHelper.InvestigationFileName)
                    Vitest.expect(vault.arc).toEqual (None)
                    Vitest.expect(vault.FileWatcher.Watcher).toEqual (None)
                    do! TestHelpers.removeDirectoryAsync folderPath
                with error ->
                    do! TestHelpers.removeDirectoryAsync folderPath
                    return raise error
            }
        )

        Vitest.test (
            "ClearArc resets the dirty state and window title",
            fun () ->
                let vault = ArcVault(TestHelpers.testWindow ())
                vault.SetArc(ARC("LoadedArc"))
                vault.RefreshHasUnsavedArcChangesFlag()

                vault.ClearArc()

                Vitest.expect(vault.arc).toEqual (None)
                Vitest.expect(vault.hasUnsavedArcChanges).toBe (false)
                Vitest.expect(vault.window.title).toBe (Arcitisa.Electron.Shared.ApplicationVersion.windowTitle None)
        )

        Vitest.test (
            "ArcLoadCancelledException includes the closed window id in its message",
            fun () ->
                let error = ArcLoadCancelledException 42
                Vitest.expect(error.Message).toContain ("window 42")
        )
)

let private importWindowId = ref 9000
let private importTarget = "assays/AssayA/dataset"

Vitest.describe (
    "ARC path picker IPC",
    fun () ->
        Vitest.afterEach (fun () -> resetElectronMock ())

        Vitest.test (
            "picks files and folders separately and returns ARC-relative paths",
            fun () ->
                withTempArc
                    ignore
                    (fun arcPath -> promise {
                        let windowId = 8999
                        let window = (createTestWindow (testWindowOptions windowId)).Window
                        let vault = ArcVault(window)
                        let mutable pickedPaths = [||]
                        let optionsByCall = ResizeArray<string[]>()

                        vault.path <- Some arcPath
                        ARC_VAULTS.Vaults.Add(windowId, vault)
                        setBrowserWindowFromWebContents (fun _ -> window :> obj)

                        setShowOpenDialog (fun _ options ->
                            optionsByCall.Add(unbox<string[]> options?properties)
                            createObj [ "canceled" ==> false; "filePaths" ==> pickedPaths ]
                        )

                        try
                            let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId windowId)

                            for kind, absolutePath, expectedPath, expectedProperty in
                                [
                                    FileSystemItemKind.File,
                                    join [| arcPath; "data"; "file.csv" |],
                                    "data/file.csv",
                                    "openFile"
                                    FileSystemItemKind.Folder,
                                    join [| arcPath; "data"; "images" |],
                                    "data/images",
                                    "openDirectory"
                                ] do
                                pickedPaths <- [| absolutePath |]

                                match! api.pickArcPaths kind with
                                | Ok paths -> Vitest.expect(paths).toEqual [| expectedPath |]
                                | Error error -> return failwithf "Expected picked paths, received %s." error.Message

                                let properties = optionsByCall.[optionsByCall.Count - 1]
                                Vitest.expect(properties).toContain expectedProperty
                                Vitest.expect(properties).toContain "multiSelections"

                            Vitest.expect(optionsByCall.Count).toBe 2
                            ARC_VAULTS.Vaults.Remove(windowId) |> ignore
                        with error ->
                            ARC_VAULTS.Vaults.Remove(windowId) |> ignore
                            return raise error
                    })
        )

        Vitest.test (
            "resolves dropped absolute paths relative to the active ARC",
            fun () ->
                withTempArc
                    ignore
                    (fun arcPath -> promise {
                        let windowId = 8998
                        let window = (createTestWindow (testWindowOptions windowId)).Window
                        let vault = ArcVault(window)

                        vault.path <- Some arcPath
                        ARC_VAULTS.Vaults.Add(windowId, vault)
                        setBrowserWindowFromWebContents (fun _ -> window :> obj)

                        try
                            let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId windowId)

                            match!
                                api.resolveArcPaths [|
                                    join [| arcPath; "data"; "file.csv" |]
                                    join [| arcPath; "data"; "images" |]
                                |]
                            with
                            | Ok paths -> Vitest.expect(paths).toEqual [| "data/file.csv"; "data/images" |]
                            | Error error -> return failwithf "Expected resolved paths, received %s." error.Message

                            ARC_VAULTS.Vaults.Remove(windowId) |> ignore
                        with error ->
                            ARC_VAULTS.Vaults.Remove(windowId) |> ignore
                            return raise error
                    })
        )
)

/// Registers a loaded vault whose window records its messages, with the source folder Run1 next to the ARC.
/// The optional extra file is written into Run1.
let private withImportVault
    (extraFile: (string * string) option)
    (testBody: ArcVault -> IArcVaultsApi -> TestWindowState -> string -> string -> JS.Promise<unit>)
    =
    withTempArc
        ignore
        (fun arcPath -> promise {
            importWindowId.Value <- importWindowId.Value + 1
            let windowId = importWindowId.Value
            let windowState = createTestWindow (testWindowOptions windowId)
            windowState.Window?setProgressBar <- emitJsExpr () "((..._args) => {})"

            let sourcePath = join [| dirname arcPath; "external"; "Run1" |]
            do! mkdirWatcherDirectoryAsync (join [| sourcePath; "raw" |])
            do! mkdirWatcherDirectoryAsync (join [| arcPath; importTarget |])
            do! writeWatcherTextFileAsync (join [| sourcePath; "notes.txt" |]) "run notes"
            do! writeWatcherTextFileAsync (join [| sourcePath; "raw"; "results.csv" |]) "a,b"

            match extraFile with
            | Some(relativePath, content) ->
                do! writeWatcherTextFileAsync (join [| sourcePath; relativePath |]) content
            | None -> ()

            let! loadedArc = TestHelpers.loadArcAsync arcPath
            let vault = ArcVault(windowState.Window)
            vault.path <- Some arcPath
            vault.SetArc loadedArc
            ARC_VAULTS.Vaults.Add(windowId, vault)
            setBrowserWindowFromWebContents (fun _ -> windowState.Window :> obj)
            setShowOpenDialog (fun _ _ -> createObj [ "canceled" ==> false; "filePaths" ==> [| sourcePath |] ])

            let cleanup () = promise {
                ARC_VAULTS.Vaults.Remove(windowId) |> ignore
                vault.FileWatcher.ClearPendingState()
                resetElectronMock ()
            }

            let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId windowId)

            return! withAsyncCleanup cleanup (fun () -> testBody vault api windowState arcPath sourcePath)
        })

let private pickAndImportTo (api: IArcVaultsApi) requestId targetRelativePath = promise {
    match! api.pickAbsolutePaths FileSystemItemKind.Folder with
    | Ok(Some authorizationId) ->
        return!
            api.tryImportExternalFiles {
                requestId = requestId
                targetRelativePath = targetRelativePath
                authorizationId = authorizationId
            }
    | other -> return failwithf "Expected an authorization, received %A." other
}

let private pickAndImport (api: IArcVaultsApi) requestId =
    pickAndImportTo api requestId importTarget

/// Puts a real assay workbook with the given title into the import source folder.
let private importWorkbookSourceAsync (arcPath: string) (sourcePath: string) (title: string) = promise {
    let workbookArcPath = join [| dirname arcPath; "workbook-source" |]
    let workbookArc = ARC("WorkbookSource")
    workbookArc.AddAssay(ArcAssay("Run1", title = title))
    do! workbookArc.WriteAsync workbookArcPath

    do!
        Main.Bindings.Filesystem.copyFileAsync
            (join [| workbookArcPath; "assays"; "Run1"; "isa.assay.xlsx" |])
            (join [| sourcePath; "isa.assay.xlsx" |])
            0
}

let private importStatesOf (windowState: TestWindowState) =
    windowState.SentMessages
    |> Seq.filter (fun args -> args.Length > 0 && (string args.[0]).Contains("fileImportStateUpdate"))
    |> Seq.map (fun args ->
        if args.Length < 2 || isNull args.[1] then
            None
        else
            Some(unbox<ActiveFileImportState> args.[1])
    )
    |> Seq.toArray

Vitest.describe (
    "File import IPC",
    fun () ->
        Vitest.afterEach (fun () -> resetElectronMock ())

        Vitest.test (
            "the import dialog picks folders for Import folders and files for Import files",
            fun () -> promise {
                let windowId = 9100
                let window = (createTestWindow (testWindowOptions windowId)).Window
                let optionsByCall = ResizeArray<string[]>()

                setBrowserWindowFromWebContents (fun _ -> window :> obj)

                setShowOpenDialog (fun _ options ->
                    optionsByCall.Add(unbox<string[]> options?properties)
                    createObj [ "canceled" ==> false; "filePaths" ==> [| "C:/picked" |] ]
                )

                let api = Main.IPC.ArcVaultsApi.api (ipcEventWithSenderId windowId)

                for kind, expectedProperty in
                    [
                        FileSystemItemKind.Folder, "openDirectory"
                        FileSystemItemKind.File, "openFile"
                    ] do
                    match! api.pickAbsolutePaths kind with
                    | Ok(Some authorizationId) -> Vitest.expect(authorizationId.Length).toBeGreaterThan 0
                    | other -> failwithf "Expected an authorization, received %A." other

                    let properties = optionsByCall.[optionsByCall.Count - 1]
                    Vitest.expect(properties).toContain expectedProperty
                    Vitest.expect(properties).toContain "multiSelections"

                Vitest.expect(optionsByCall.Count).toBe 2
            }
        )

        Vitest.test (
            "does not open the import dialog while the vault is busy",
            fun () ->
                withImportVault
                    None
                    (fun vault api _ _ _ -> promise {
                        let dialogCalls = ref 0

                        setShowOpenDialog (fun _ _ ->
                            dialogCalls.Value <- dialogCalls.Value + 1
                            createObj [ "canceled" ==> true; "filePaths" ==> [||] ]
                        )

                        let releaseBusy = ref ignore

                        let busyGate =
                            JS.Constructors.Promise.Create(fun resolve _ -> releaseBusy.Value <- fun () -> resolve ())

                        let busyScope = vault.Sync.WithExternalOperationScope(false, fun () -> busyGate)

                        match! api.pickAbsolutePaths FileSystemItemKind.Folder with
                        | Error error ->
                            Vitest
                                .expect(error.Message)
                                .toBe (
                                    "ARCitISA is still saving another change or importing. Try again when it is done."
                                )
                        | other -> failwithf "Expected the busy error, received %A." other

                        Vitest.expect(dialogCalls.Value).toBe 0

                        releaseBusy.Value()
                        do! busyScope
                    })
        )

        Vitest.test (
            // A backend contract. The renderer does not retry an import with the same pick today.
            "keeps the pick when the import is refused while busy",
            fun () ->
                withImportVault
                    None
                    (fun vault api _ arcPath _ -> promise {
                        match! api.pickAbsolutePaths FileSystemItemKind.Folder with
                        | Ok(Some authorizationId) ->
                            let request = {
                                requestId = "import-busy"
                                targetRelativePath = importTarget
                                authorizationId = authorizationId
                            }

                            let releaseBusy = ref ignore

                            let busyGate =
                                JS.Constructors.Promise.Create(fun resolve _ ->
                                    releaseBusy.Value <- fun () -> resolve ()
                                )

                            let busyScope = vault.Sync.WithExternalOperationScope(false, fun () -> busyGate)

                            match! api.tryImportExternalFiles request with
                            | Error error -> Vitest.expect(error.Message).toContain ("still saving another change")
                            | other -> failwithf "Expected the busy error, received %A." other

                            releaseBusy.Value()
                            do! busyScope

                            match! api.tryImportExternalFiles request with
                            | Ok(ImportExternalFilesResult.Completed _) -> ()
                            | other -> failwithf "Expected Completed, received %A." other

                            let! notes =
                                ARCtrl.FileSystemHelper.readFileTextAsync (
                                    join [| arcPath; importTarget; "Run1"; "notes.txt" |]
                                )

                            Vitest.expect(notes).toBe "run notes"
                        | other -> failwithf "Expected an authorization, received %A." other
                    })
        )

        Vitest.test (
            "throttles taskbar progress with renderer progress and clears it when the import completes",
            fun () ->
                withImportVault
                    None
                    (fun _ api windowState _ _ -> promise {
                        let taskbarProgress = ResizeArray<float>()

                        windowState.Window?setProgressBar <-
                            (fun (value: float) (_options: obj) -> taskbarProgress.Add value)

                        Vitest.vi.useFakeTimers (
                            {|
                                toFake = [| "setTimeout"; "clearTimeout"; "performance" |]
                            |}
                        )
                        |> ignore

                        try
                            match! pickAndImport api "import-taskbar" with
                            | Ok(ImportExternalFilesResult.Completed _) -> ()
                            | other -> failwithf "Expected Completed, received %A." other

                            // Scanning, the start and finish of both steps, then the reset. Intermediate
                            // per-item reports share the renderer's throttle and never reach the taskbar.
                            Vitest
                                .expect(taskbarProgress.ToArray() |> Array.map string)
                                .toEqual ([| 0.0; 0.0; 0.5; 0.5; 1.0; -1.0 |] |> Array.map string)

                            let progressStates =
                                importStatesOf windowState
                                |> Array.choose id
                                |> Array.filter (fun state -> state.phase = FileImportPhase.Copying)
                                |> Array.distinctBy _.progress

                            Vitest.expect(progressStates.Length).toBe 5
                            Vitest.expect(progressStates.[0].progress.step).toEqual FileImportStep.Scanning

                            Vitest.vi.advanceTimersByTime 1000 |> ignore
                            Vitest.expect(taskbarProgress.Count).toBe 6
                        finally
                            Vitest.vi.useRealTimers () |> ignore
                    })
        )

        Vitest.test (
            "imports a picked folder through the IPC handler and reconciles its target folder",
            fun () ->
                withImportVault
                    None
                    (fun vault api windowState arcPath _ -> promise {
                        do! vault.FileTree.EnqueueScan()

                        match! vault.FileTree.LoadDirectory importTarget with
                        | Ok _ -> ()
                        | Error error -> failwith error.Message

                        let sentBeforeImport = windowState.SentMessages.Count

                        match! pickAndImport api "import-1" with
                        | Ok(ImportExternalFilesResult.Completed _) -> ()
                        | other -> failwithf "Expected Completed, received %A." other

                        let targetPath = join [| arcPath; importTarget; "Run1" |]
                        let! notes = ARCtrl.FileSystemHelper.readFileTextAsync (join [| targetPath; "notes.txt" |])

                        let! results =
                            ARCtrl.FileSystemHelper.readFileTextAsync (join [| targetPath; "raw"; "results.csv" |])

                        Vitest.expect(notes).toBe "run notes"
                        Vitest.expect(results).toBe "a,b"
                        Vitest.expect(vault.activeFileImport.IsNone).toBe true

                        let importedFolder = join [| arcPath; importTarget; "Run1" |]
                        Vitest.expect(vault.FileTree.Writer.Tree.TryFind(importedFolder).IsSome).toBe true

                        let stagingLeftovers =
                            readdirSync (join [| arcPath; importTarget |])
                            |> Array.filter _.StartsWith(".arcitisa-import-")

                        Vitest.expect(stagingLeftovers).toEqual [||]

                        let sentMessages =
                            windowState.SentMessages |> Seq.skip sentBeforeImport |> Seq.toArray

                        let treeMessageIndex =
                            sentMessages
                            |> Array.tryFindIndex (fun args ->
                                args.Length > 0 && (string args.[0]).Contains("fileTreeDirectoryUpdate")
                            )

                        let finalStateIndex =
                            sentMessages
                            |> Array.findIndexBack (fun args ->
                                args.Length > 0 && (string args.[0]).Contains("fileImportStateUpdate")
                            )

                        Vitest.expect(treeMessageIndex.IsSome).toBe true
                        Vitest.expect(treeMessageIndex.Value < finalStateIndex).toBe true

                        let states = importStatesOf windowState
                        Vitest.expect(states.[states.Length - 1].IsNone).toBe true

                        let copyingSteps =
                            states
                            |> Array.choose id
                            |> Array.filter (fun s -> s.phase = FileImportPhase.Copying)
                            |> Array.map (fun s -> s.progress.step)
                            |> Array.distinct

                        Vitest
                            .expect(copyingSteps |> Array.map string)
                            .toEqual (
                                [|
                                    FileImportStep.Scanning
                                    FileImportStep.Copying
                                    FileImportStep.Publishing
                                |]
                                |> Array.map string
                            )

                        let finalizingIndex =
                            states
                            |> Array.findIndex (fun s ->
                                s |> Option.exists (fun state -> state.phase = FileImportPhase.Finalizing)
                            )

                        Vitest.expect(finalizingIndex).toBe (states.Length - 2)
                    })
        )

        Vitest.test (
            "deletes imported README, attributes and generated markers through IPC and updates the tree",
            fun () ->
                withImportVault
                    (Some("README.md", "imported documentation"))
                    (fun vault api _ arcPath sourcePath -> promise {
                        do! mkdirWatcherDirectoryAsync (join [| sourcePath; "empty" |])
                        do! writeWatcherTextFileAsync (join [| sourcePath; ".gitattributes" |]) "*.bin filter=lfs"
                        do! vault.FileTree.EnqueueScan()

                        match! vault.FileTree.LoadDirectory importTarget with
                        | Ok _ -> ()
                        | Error error -> failwith error.Message

                        match! pickAndImport api "import-delete" with
                        | Ok(ImportExternalFilesResult.Completed _) -> ()
                        | other -> failwithf "Expected Completed, received %A." other

                        let importedRoot = $"{importTarget}/Run1"

                        for directory in [ importedRoot; $"{importedRoot}/empty" ] do
                            match! vault.FileTree.LoadDirectory directory with
                            | Ok _ -> ()
                            | Error error -> failwith error.Message

                        for relativePath in
                            [
                                $"{importedRoot}/README.md"
                                $"{importedRoot}/.gitattributes"
                                $"{importedRoot}/empty/.gitkeep"
                            ] do
                            let absolutePath = join [| arcPath; relativePath |]
                            Vitest.expect(vault.FileTree.Writer.Tree.TryFind(absolutePath).IsSome).toBe true

                            match! api.deletePath relativePath with
                            | Ok() -> ()
                            | Error error -> failwith error.Message

                            let! exists = TestHelpers.pathExistsAsync absolutePath
                            Vitest.expect(exists).toBe false
                            Vitest.expect(vault.FileTree.Writer.Tree.TryFind(absolutePath).IsNone).toBe true

                        let! notes =
                            ARCtrl.FileSystemHelper.readFileTextAsync (join [| arcPath; importedRoot; "notes.txt" |])

                        Vitest.expect(notes).toBe "run notes"
                    })
        )

        Vitest.test (
            "a failed import rolls back and memory stays unchanged",
            fun () ->
                withImportVault
                    None
                    (fun vault api windowState arcPath sourcePath -> promise {
                        let identifiersBefore = vault.arc.Value.AssayIdentifiers |> Seq.toArray
                        let removedSource = ref false

                        // The first Normal-mode progress call is the Copying step, after the paths are planned.
                        // Removing a source file there makes the staging copy fail.
                        windowState.Window?setProgressBar <-
                            (fun (_: float) (options: obj) ->
                                if not removedSource.Value && string options?mode = "normal" then
                                    removedSource.Value <- true
                                    unlinkSync (join [| sourcePath; "raw"; "results.csv" |])
                            )

                        match! pickAndImport api "import-2" with
                        | Error _ -> ()
                        | other -> failwithf "Expected an error, received %A." other

                        Vitest.expect(removedSource.Value).toBe true

                        let! written = TestHelpers.pathExistsAsync (join [| arcPath; importTarget; "Run1" |])
                        Vitest.expect(written).toBe false

                        Vitest
                            .expect(
                                vault.FileTree.Writer.Tree.TryFind(join [| arcPath; importTarget; "Run1" |]).IsSome
                            )
                            .toBe
                            false

                        Vitest.expect(vault.arc.Value.AssayIdentifiers |> Seq.toArray).toEqual identifiersBefore
                    })
        )

        Vitest.test (
            "an import of structure files reaches memory without a notice",
            fun () ->
                withImportVault
                    None
                    (fun vault api windowState arcPath sourcePath -> promise {
                        do! importWorkbookSourceAsync arcPath sourcePath "Imported title"
                        do! TestHelpers.seedKnownDisk vault

                        match! pickAndImportTo api "import-structure" "assays" with
                        | Ok(ImportExternalFilesResult.Completed _) -> ()
                        | other -> failwithf "Expected Completed, received %A." other

                        Vitest.expect(vault.arc.Value.GetAssay("Run1").Title).toEqual (Some "Imported title")
                        Vitest.expect((sentMessageTexts windowState "arcSyncStarted").Length).toBe 0

                        // The watcher reports the imported files after the import. The sync after the import
                        // already knows their versions, so the late events change nothing.
                        let finishedBefore = (sentMessageTexts windowState "arcSyncFinished").Length
                        let loadCalls = ref 0
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path ->
                                loadCalls.Value <- loadCalls.Value + 1
                                realLoad path

                        let loadingChanges = ResizeArray<bool>()

                        let handleFileEvent = vault.FileWatcher.FileEventController loadingChanges.Add

                        handleFileEvent "addDir" (join [| arcPath; "assays"; "Run1" |])
                        handleFileEvent "add" (join [| arcPath; "assays"; "Run1"; "isa.assay.xlsx" |])
                        do! waitForWatcherIdle loadingChanges

                        Vitest.expect(loadCalls.Value).toBe 0
                        Vitest.expect((sentMessageTexts windowState "arcSyncStarted").Length).toBe 0
                        Vitest.expect((sentMessageTexts windowState "arcSyncFinished").Length).toBe finishedBefore
                        Vitest.expect(vault.arc.Value.GetAssay("Run1").Title).toEqual (Some "Imported title")
                    })
        )

        Vitest.test (
            "an import of an unreadable workbook is rolled back and memory stays unchanged",
            fun () ->
                withImportVault
                    None
                    (fun vault api _ arcPath sourcePath -> promise {
                        do!
                            writeWatcherTextFileAsync
                                (join [| sourcePath; "isa.assay.xlsx" |])
                                "This is not a workbook."

                        do! TestHelpers.seedKnownDisk vault
                        let identifiersBefore = vault.arc.Value.AssayIdentifiers |> Seq.toArray

                        match! pickAndImportTo api "import-unreadable" "assays" with
                        | Error _ -> ()
                        | other -> failwithf "Expected an error, received %A." other

                        let! written = TestHelpers.pathExistsAsync (join [| arcPath; "assays"; "Run1" |])
                        Vitest.expect(written).toBe false
                        Vitest.expect(vault.arc.Value.AssayIdentifiers |> Seq.toArray).toEqual identifiersBefore
                    })
        )
)

/// A temp ARC with a loaded vault whose window records what main sends, with known disk versions set.
let private withRecordingSyncVault
    (seed: ARC -> unit)
    (body: TestWindowState -> ArcVault -> string -> JS.Promise<unit>)
    =
    withTempArc
        seed
        (fun arcPath -> promise {
            let! loadedArc = TestHelpers.loadArcAsync arcPath
            let windowState = createTestWindow (testWindowOptions 94)
            let vault = ArcVault(windowState.Window)
            vault.path <- Some arcPath
            vault.SetArc loadedArc
            do! TestHelpers.seedKnownDisk vault
            do! body windowState vault arcPath
        })

let private editAssayDto (vault: ArcVault) (identifier: string) (title: string) : FileContentDTO =
    let assay = vault.arc.Value.GetAssay(identifier).Copy()
    assay.Title <- Some title

    match FileContentDTO.fromArcFile (ArcFiles.Assay assay) with
    | Some dto -> dto
    | None -> failwith "Expected an assay DTO."

let private dataMapDto (vault: ArcVault) (identifier: string) : FileContentDTO =
    match FileContentDTO.fromArcByPath $"assays/{identifier}/isa.datamap.xlsx" vault.arc.Value with
    | Some dto -> dto
    | None -> failwith "Expected a DataMap DTO."

let private submitEdit (vault: ArcVault) (dto: FileContentDTO) (baseRevision: int) : SetArcFileOutcome =
    match
        vault.TryUpdateArcByFileContentDTO {|
            file = dto
            baseRevision = baseRevision
        |}
    with
    | Ok outcome -> outcome
    | Error error -> failwith error.Message

let private changeDataMapOnDisk (arcPath: string) (identifier: string) = promise {
    do! Promise.sleep 20
    let! diskArc = TestHelpers.loadArcAsync arcPath
    diskArc.GetAssay(identifier).Datamap.Value.DataContexts.Add(DataContext(name = "disk.csv"))
    do! diskArc.UpdateAsync arcPath
}

Vitest.describe (
    "ARC sync revisions and messages",
    fun () ->
        Vitest.test (
            "an edit made on a revision older than the last sync of its file is refused",
            fun () ->
                withRecordingSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun _ vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        do! vault.Sync.RequestSync true

                        let outcome = submitEdit vault (editAssayDto vault "DiskAssay" "Stale edit") 0

                        Vitest.expect(outcome).toBe SetArcFileOutcome.Refused
                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Disk title")
                    })
        )

        Vitest.test (
            "an edit made on the revision of the last sync is applied",
            fun () ->
                withRecordingSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun _ vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        do! vault.Sync.RequestSync true

                        let outcome =
                            submitEdit vault (editAssayDto vault "DiskAssay" "Fresh edit") vault.Sync.ArcRevision

                        Vitest.expect(outcome).toBe SetArcFileOutcome.Applied
                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Fresh edit")
                    })
        )

        Vitest.test (
            "an edit on an older revision is applied when the sync changed another file",
            fun () ->
                withRecordingSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("DiskAssay", title = "Old title"))
                        arc.AddAssay(ArcAssay("OpenAssay", title = "Old title"))
                    )
                    (fun _ vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.Sync.ArcRevision).toBe 1

                        let outcome = submitEdit vault (editAssayDto vault "OpenAssay" "Typed edit") 0

                        Vitest.expect(outcome).toBe SetArcFileOutcome.Applied
                        Vitest.expect(vault.arc.Value.GetAssay("OpenAssay").Title).toEqual (Some "Typed edit")
                    })
        )

        Vitest.test (
            "an edit is refused while a sync runs",
            fun () ->
                withRecordingSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun _ vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"

                        let release = ref ignore
                        let loadStarted = ref false

                        let gate =
                            JS.Constructors.Promise.Create(fun resolve _ -> release.Value <- fun () -> resolve ())

                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path -> promise {
                                loadStarted.Value <- true
                                do! gate
                                return! realLoad path
                            }

                        let sync = vault.Sync.RequestSync true
                        do! TestHelpers.waitForCondition "the sync load to start" (fun () -> loadStarted.Value)

                        let outcome = submitEdit vault (editAssayDto vault "DiskAssay" "Typed edit") 0
                        Vitest.expect(outcome).toBe SetArcFileOutcome.Refused

                        release.Value()
                        do! sync

                        Vitest.expect(vault.arc.Value.GetAssay("DiskAssay").Title).toEqual (Some "Disk title")
                    })
        )

        Vitest.test (
            "a DataMap change refuses an older edit of its workbook, and a workbook change refuses an older DataMap edit",
            fun () ->
                withRecordingSyncVault
                    (fun arc ->
                        let withDataMap = ArcAssay("MapAssay", title = "Old title")
                        withDataMap.Datamap <- Some(Datamap.init ())
                        arc.AddAssay withDataMap

                        let other = ArcAssay("WorkbookAssay", title = "Old title")
                        other.Datamap <- Some(Datamap.init ())
                        arc.AddAssay other
                    )
                    (fun _ vault arcPath -> promise {
                        do! changeDataMapOnDisk arcPath "MapAssay"
                        do! changeAssayOnDisk arcPath "WorkbookAssay" "Disk title"
                        do! vault.Sync.RequestSync true

                        Vitest.expect(submitEdit vault (editAssayDto vault "MapAssay" "Typed edit") 0).toBe
                            SetArcFileOutcome.Refused

                        Vitest.expect(submitEdit vault (dataMapDto vault "WorkbookAssay") 0).toBe
                            SetArcFileOutcome.Refused
                    })
        )

        Vitest.test (
            "an announced sync sends started and finished with the changed path",
            fun () ->
                withRecordingSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun windowState vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        do! vault.Sync.RequestSync true

                        Vitest.expect((sentMessageTexts windowState "arcSyncStarted").Length).toBe 1
                        let finished = sentMessageTexts windowState "arcSyncFinished"
                        Vitest.expect(finished.Length).toBe 1
                        Vitest.expect(finished.[0].Contains "assays/DiskAssay/isa.assay.xlsx").toBe true
                        Vitest.expect((sentMessageTexts windowState "arcSyncFailed").Length).toBe 0
                    })
        )

        Vitest.test (
            "a silent sync sends finished but not started",
            fun () ->
                withRecordingSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun windowState vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        do! vault.Sync.RequestSync false

                        Vitest.expect((sentMessageTexts windowState "arcSyncStarted").Length).toBe 0
                        Vitest.expect((sentMessageTexts windowState "arcSyncFinished").Length).toBe 1
                    })
        )

        Vitest.test (
            "a sync discarded after it announced still ends the notice",
            fun () ->
                withRecordingSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun windowState vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        let loadStarted = ref false
                        let mutable releaseLoad = ignore

                        let loadGate =
                            JS.Constructors.Promise.Create(fun resolve _ -> releaseLoad <- fun () -> resolve ())

                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path -> promise {
                                loadStarted.Value <- true
                                do! loadGate
                                return! realLoad path
                            }

                        let sync = vault.Sync.RequestSync true
                        do! TestHelpers.waitForCondition "the load started" (fun () -> loadStarted.Value)

                        vault.FileWatcher.ClearPendingState()
                        releaseLoad ()
                        do! sync

                        Vitest.expect((sentMessageTexts windowState "arcSyncStarted").Length).toBe 1
                        let finished = sentMessageTexts windowState "arcSyncFinished"
                        Vitest.expect(finished.Length).toBe 1
                        Vitest.expect(finished.[0].Contains "\"changedPaths\":[]").toBe true
                    })
        )

        Vitest.test (
            "a load that fails after the vault closed reports no failure",
            fun () ->
                withRecordingSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun windowState vault arcPath -> promise {
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"
                        let loadGate, releaseLoad = TestHelpers.deferred ()
                        let loadStarted = ref false

                        vault.Sync.SnapshotLoad <-
                            fun _ -> promise {
                                loadStarted.Value <- true
                                do! loadGate
                                return Error [| "The load failed." |]
                            }

                        let sync = vault.Sync.RequestSync true
                        do! TestHelpers.waitForCondition "the load started" (fun () -> loadStarted.Value)

                        vault.FileWatcher.ClearPendingState()
                        releaseLoad ()
                        do! sync

                        Vitest.expect((sentMessageTexts windowState "arcSyncFailed").Length).toBe 0
                        let finished = sentMessageTexts windowState "arcSyncFinished"
                        Vitest.expect(finished.Length).toBe 1
                        Vitest.expect(finished.[0].Contains "\"changedPaths\":[]").toBe true
                    })
        )

        Vitest.test (
            "an own Save whose event arrives later sends no sync message and loads nothing",
            fun () ->
                withRecordingSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("SavedAssay", title = "Old title")))
                    (fun windowState vault arcPath -> promise {
                        let loadCalls = ref 0
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path ->
                                loadCalls.Value <- loadCalls.Value + 1
                                realLoad path

                        vault.arc.Value.GetAssay("SavedAssay").Title <- Some "Saved title"

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let loadingChanges = ResizeArray<bool>()

                        let handleFileEvent = vault.FileWatcher.FileEventController loadingChanges.Add

                        handleFileEvent "change" (join [| arcPath; "assays/SavedAssay/isa.assay.xlsx" |])
                        do! waitForWatcherIdle loadingChanges

                        Vitest.expect(loadCalls.Value).toBe 0
                        Vitest.expect(sentMessageTexts windowState "arcSync").toEqual [||]
                    })
        )

        Vitest.test (
            "a check with an empty diff sends no sync message",
            fun () ->
                withRecordingSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun windowState vault _ -> promise {
                        do! vault.Sync.RequestSync true

                        Vitest.expect((sentMessageTexts windowState "arcSync").Length).toBe 0
                    })
        )

        Vitest.test (
            "a sync that cannot load the changed workbook sends failed",
            fun () ->
                withRecordingSyncVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun windowState vault arcPath -> promise {
                        do!
                            writeWatcherTextFileAsync
                                (join [| arcPath; "assays/DiskAssay/isa.assay.xlsx" |])
                                "This is not a workbook."

                        do! vault.Sync.RequestSync true

                        Vitest.expect((sentMessageTexts windowState "arcSyncStarted").Length).toBe 1
                        Vitest.expect((sentMessageTexts windowState "arcSyncFailed").Length).toBe 1
                        Vitest.expect((sentMessageTexts windowState "arcSyncFinished").Length).toBe 0
                    })
        )

        Vitest.test (
            "finished names the entity whose unsaved edits the disk version replaced",
            fun () ->
                withRecordingSyncVault
                    (fun arc ->
                        arc.AddAssay(ArcAssay("EditedAssay", title = "Old title"))
                        arc.AddAssay(ArcAssay("OtherAssay", title = "Old title"))
                    )
                    (fun windowState vault arcPath -> promise {
                        vault.arc.Value.GetAssay("EditedAssay").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        do! changeAssayOnDisk arcPath "EditedAssay" "Disk title"
                        do! changeAssayOnDisk arcPath "OtherAssay" "Disk title"
                        do! vault.Sync.RequestSync true

                        let finished = sentMessageTexts windowState "arcSyncFinished"
                        Vitest.expect(finished.Length).toBe 1
                        Vitest.expect(finished.[0].Contains "assays/OtherAssay/isa.assay.xlsx").toBe true

                        Vitest
                            .expect(
                                finished.[0].Contains "\"replacedUnsaved\":[\"assays/EditedAssay/isa.assay.xlsx\"]"
                            )
                            .toBe
                            true
                    })
        )
)

/// An assay with a DataMap that holds one row, so the DataMap file on disk is not empty.
let private addAssayWithDataMap (arc: ARC) (identifier: string) =
    let assay = ArcAssay(identifier, title = "Old title")
    let dataMap = Datamap.init ()
    dataMap.DataContexts.Add(DataContext(name = "saved.csv"))
    assay.Datamap <- Some dataMap
    arc.AddAssay assay

let private editDataMapDto (vault: ArcVault) (identifier: string) (label: string) : FileContentDTO =
    let dataMap = vault.arc.Value.GetAssay(identifier).Datamap.Value.Copy()
    dataMap.DataContexts.[0].Name <- Some $"{label}.csv"
    let parent = DatamapParentInfo.create identifier DataMapParent.Assay

    match FileContentDTO.fromArcFile (ArcFiles.DataMap(Some parent, dataMap)) with
    | Some dto -> dto
    | None -> failwith "Expected a DataMap DTO."

let private editAssayDataMapDto (vault: ArcVault) (identifier: string) (label: string) : FileContentDTO =
    let assay = vault.arc.Value.GetAssay(identifier).Copy()
    assay.Datamap.Value.DataContexts.[0].Name <- Some $"{label}.csv"

    match FileContentDTO.fromArcFile (ArcFiles.Assay assay) with
    | Some dto -> dto
    | None -> failwith "Expected an assay DTO."

let private dataMapNamesOf (arc: ARC) (identifier: string) : string[] =
    arc.GetAssay(identifier).Datamap.Value.DataContexts
    |> Seq.choose _.Name
    |> Seq.toArray

let private loadSavedDataMapArcAsync arcPath = promise {
    let! result = ARC.LoadAsyncArcitisa arcPath
    return TestHelpers.expectLoadedArc result
}

/// Renames the first DataMap row of an assay on disk, as a program outside the app would, and checks the file.
let private renameDataMapRowOnDisk (arcPath: string) (identifier: string) (name: string) = promise {
    do! Promise.sleep 20
    let! diskArc = TestHelpers.loadArcAsync arcPath
    // ARCtrl does not overwrite files in a full write, so only the changed DataMap is updated.
    baselineArcStaticHashes diskArc
    diskArc.GetAssay(identifier).Datamap.Value.DataContexts.[0].Name <- Some name
    do! diskArc.UpdateAsync arcPath

    // The seeded workbook keeps its legacy sheet. The app's load prefers the adjacent file, ARCtrl's load does not.
    let! written = loadSavedDataMapArcAsync arcPath
    Vitest.expect(dataMapNamesOf written identifier).toEqual [| name |]
}

/// The test loader does not set the DataMap hashes that the app load sets, so this does it before the test edits.
let private withBaselinedVault (seed: ARC -> unit) (body: TestWindowState -> ArcVault -> string -> JS.Promise<unit>) =
    withRecordingSyncVault
        seed
        (fun windowState vault arcPath -> promise {
            baselineArcStaticHashes vault.arc.Value
            vault.RefreshHasUnsavedArcChangesFlag()
            do! body windowState vault arcPath
        })

/// A DataMap row filled the way the DataMap editor fills one: a file path with a selector and their formats.
let private realisticRow (path: string) =
    let row = DataContext(name = path)
    row.Selector <- Some "row=1"
    row.Format <- Some "text/csv"
    row.SelectorFormat <- Some "https://datatracker.ietf.org/doc/html/rfc7111"
    row

let private addEntityWithDataMap (arc: ARC) (parent: DataMapParent) (identifier: string) (row: DataContext) =
    let dataMap = Datamap.init ()
    dataMap.DataContexts.Add row

    match parent with
    | DataMapParent.Assay ->
        let entity = ArcAssay(identifier)
        entity.Datamap <- Some dataMap
        arc.AddAssay entity
    | DataMapParent.Study ->
        let entity = ArcStudy(identifier)
        entity.Datamap <- Some dataMap
        arc.AddStudy entity
    | DataMapParent.Workflow ->
        let entity = ArcWorkflow(identifier)
        entity.Datamap <- Some dataMap
        arc.AddWorkflow entity
    | DataMapParent.Run ->
        let entity = ArcRun(identifier)
        entity.Datamap <- Some dataMap
        arc.AddRun entity

let private dataMapOfParent (arc: ARC) (parent: DataMapParent) (identifier: string) : Datamap =
    match parent with
    | DataMapParent.Assay -> arc.GetAssay(identifier).Datamap.Value
    | DataMapParent.Study -> arc.GetStudy(identifier).Datamap.Value
    | DataMapParent.Workflow -> arc.GetWorkflow(identifier).Datamap.Value
    | DataMapParent.Run -> arc.GetRun(identifier).Datamap.Value

let private editRowDto (vault: ArcVault) (parent: DataMapParent) (identifier: string) (path: string) : FileContentDTO =
    let dataMap = (dataMapOfParent vault.arc.Value parent identifier).Copy()
    dataMap.DataContexts.[0].Name <- Some path
    dataMap.DataContexts.[0].Selector <- Some "row=2"

    match FileContentDTO.fromArcFile (ArcFiles.DataMap(Some(DatamapParentInfo.create identifier parent), dataMap)) with
    | Some dto -> dto
    | None -> failwith "Expected a DataMap DTO."

Vitest.describe (
    "ARC edits, Save and sync review fixes",
    fun () ->
        Vitest.test (
            "a page edit of an assay does not mark its DataMap as changed",
            fun () ->
                withBaselinedVault
                    (fun arc -> addAssayWithDataMap arc "MapAssay")
                    (fun _ vault _ -> promise {
                        let outcome =
                            submitEdit vault (editAssayDto vault "MapAssay" "Edited title") vault.Sync.ArcRevision

                        Vitest.expect(outcome).toBe SetArcFileOutcome.Applied
                        Vitest.expect(vault.arc.Value.GetAssay("MapAssay").Title).toEqual (Some "Edited title")

                        Vitest.expect(vault.arc.Value.GetAssay("MapAssay").Datamap.Value.hasInMemoryChanges ()).toBe
                            false
                    })
        )

        Vitest.test (
            "an external change to an edited assay leaves nothing unsaved",
            fun () ->
                withBaselinedVault
                    (fun arc -> addAssayWithDataMap arc "MapAssay")
                    (fun _ vault arcPath -> promise {
                        submitEdit vault (editAssayDto vault "MapAssay" "Edited title") vault.Sync.ArcRevision
                        |> ignore

                        do! changeAssayOnDisk arcPath "MapAssay" "Disk title"
                        do! vault.Sync.RequestSync true

                        Vitest.expect(vault.arc.Value.GetAssay("MapAssay").Title).toEqual (Some "Disk title")
                        Vitest.expect(vault.hasUnsavedArcChanges).toBe false
                    })
        )

        Vitest.test (
            "a touched DataMap with identical bytes keeps unsaved DataMap rows",
            fun () ->
                withBaselinedVault
                    (fun arc -> addAssayWithDataMap arc "MapAssay")
                    (fun windowState vault arcPath -> promise {
                        // The workbook page sends its DataMap inside the assay DTO.
                        let outcome =
                            submitEdit
                                vault
                                (editAssayDataMapDto vault "MapAssay" "Typed label")
                                vault.Sync.ArcRevision

                        Vitest.expect(outcome).toBe SetArcFileOutcome.Applied

                        // The same bytes with a new modified time.
                        let dataMapPath = join [| arcPath; "assays/MapAssay/isa.datamap.xlsx" |]
                        let later = nowMs () / 1000.0 + 10.0
                        do! utimesAsync (dataMapPath, later, later)

                        do! vault.Sync.RequestSync true

                        Vitest.expect(dataMapNamesOf vault.arc.Value "MapAssay").toEqual [| "Typed label.csv" |]
                        Vitest.expect(vault.hasUnsavedArcChanges).toBe true

                        let finished = sentMessageTexts windowState "arcSyncFinished"
                        Vitest.expect(finished.Length).toBe 1
                        Vitest.expect(finished.[0].Contains "\"replacedUnsaved\":[]").toBe true
                    })
        )

        Vitest.test (
            "an external DataMap change with its workbook open survives the next edit and Save",
            fun () ->
                withBaselinedVault
                    (fun arc ->
                        addAssayWithDataMap arc "MapAssay"
                        addAssayWithDataMap arc "WorkbookAssay"
                    )
                    (fun _ vault arcPath -> promise {
                        do! renameDataMapRowOnDisk arcPath "MapAssay" "disk.csv"
                        do! vault.Sync.RequestSync true
                        Vitest.expect(dataMapNamesOf vault.arc.Value "MapAssay").toEqual [| "disk.csv" |]

                        let outcome =
                            submitEdit vault (editAssayDto vault "MapAssay" "New title") vault.Sync.ArcRevision

                        Vitest.expect(dataMapNamesOf vault.arc.Value "MapAssay").toEqual [| "disk.csv" |]

                        Vitest.expect(outcome).toBe SetArcFileOutcome.Applied

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let! diskArc = loadSavedDataMapArcAsync arcPath
                        Vitest.expect(diskArc.GetAssay("MapAssay").Title).toEqual (Some "New title")
                        Vitest.expect(dataMapNamesOf diskArc "MapAssay").toEqual [| "disk.csv" |]

                        // The reverse: the workbook changed on disk and the DataMap is edited.
                        do! changeAssayOnDisk arcPath "WorkbookAssay" "Disk title"
                        do! vault.Sync.RequestSync true

                        let outcome =
                            submitEdit
                                vault
                                (editDataMapDto vault "WorkbookAssay" "Typed label")
                                vault.Sync.ArcRevision

                        Vitest.expect(outcome).toBe SetArcFileOutcome.Applied

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        Vitest.expect(vault.hasUnsavedArcChanges).toBe false
                        let! diskArc = loadSavedDataMapArcAsync arcPath
                        Vitest.expect(diskArc.GetAssay("WorkbookAssay").Title).toEqual (Some "Disk title")
                        Vitest.expect(dataMapNamesOf diskArc "WorkbookAssay").toEqual [| "Typed label.csv" |]
                    })
        )

        Vitest.test (
            "a Save that loads first names the entity it replaced",
            fun () ->
                withBaselinedVault
                    (fun arc -> arc.AddAssay(ArcAssay("EditedAssay", title = "Old title")))
                    (fun windowState vault arcPath -> promise {
                        vault.arc.Value.GetAssay("EditedAssay").Title <- Some "Local edit"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        do! changeAssayOnDisk arcPath "EditedAssay" "Disk title"

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let finished = sentMessageTexts windowState "arcSyncFinished"
                        Vitest.expect(finished.Length).toBe 1

                        Vitest
                            .expect(
                                finished.[0].Contains "\"replacedUnsaved\":[\"assays/EditedAssay/isa.assay.xlsx\"]"
                            )
                            .toBe
                            true
                    })
        )

        Vitest.test (
            "a Save with an empty DataMap in the ARC leaves nothing unsaved",
            fun () ->
                withBaselinedVault
                    (fun arc ->
                        let empty = ArcAssay("EmptyMapAssay")
                        empty.Datamap <- Some(Datamap.init ())
                        arc.AddAssay empty
                        arc.AddAssay(ArcAssay("OtherAssay", title = "Old title"))
                    )
                    (fun _ vault _ -> promise {
                        vault.arc.Value.GetAssay("OtherAssay").Title <- Some "Edited title"
                        vault.RefreshHasUnsavedArcChangesFlag()
                        Vitest.expect(vault.hasUnsavedArcChanges).toBe true

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        Vitest.expect(vault.hasUnsavedArcChanges).toBe false
                    })
        )

        Vitest.test (
            "a failed Save with an empty DataMap stays retryable",
            TestOptions(skip = TestHelpers.runsAsRoot ()),
            fun () ->
                withBaselinedVault
                    (fun arc ->
                        let empty = ArcAssay("EmptyMapAssay")
                        empty.Datamap <- Some(Datamap.init ())
                        arc.AddAssay empty
                        arc.AddAssay(ArcAssay("OtherAssay", title = "Old title"))
                    )
                    (fun _ vault arcPath -> promise {
                        let workbookPath = join [| arcPath; "assays/OtherAssay/isa.assay.xlsx" |]
                        vault.arc.Value.GetAssay("OtherAssay").Title <- Some "Edited title"
                        vault.RefreshHasUnsavedArcChangesFlag()

                        do! TestHelpers.chmodAsync (workbookPath, 0o444)

                        do!
                            withAsyncCleanup
                                (fun () -> TestHelpers.chmodAsync (workbookPath, 0o666))
                                (fun () -> promise {
                                    match! vault.SaveArc() with
                                    | Ok() -> failwith "The Save should fail while the workbook is read-only."
                                    | Error _ -> ()

                                    Vitest.expect(vault.hasUnsavedArcChanges).toBe true
                                })

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let! diskTitle = readWorkbookTitleAsync arcPath "OtherAssay"
                        Vitest.expect(diskTitle).toEqual (Some "Edited title")
                        Vitest.expect(vault.hasUnsavedArcChanges).toBe false
                    })
        )

        Vitest.test (
            "the failure ends when the broken new file is removed",
            fun () ->
                withBaselinedVault
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun windowState vault arcPath -> promise {
                        let brokenPath = join [| arcPath; "assays/NewAssay/isa.assay.xlsx" |]
                        do! mkdirWatcherDirectoryAsync (join [| arcPath; "assays/NewAssay" |])
                        do! writeWatcherTextFileAsync brokenPath "This is not a workbook."
                        do! vault.Sync.RequestSync true

                        Vitest.expect((sentMessageTexts windowState "arcSyncFailed").Length).toBe 1
                        Vitest.expect((sentMessageTexts windowState "arcSyncFinished").Length).toBe 0

                        do! rmAsync brokenPath (RmOptions(force = true))
                        let loadCalls = countLoads vault
                        do! vault.Sync.RequestSync true

                        Vitest.expect((sentMessageTexts windowState "arcSyncFinished").Length).toBe 1
                        Vitest.expect(loadCalls.Value).toBe 0
                    })
        )

        Vitest.test (
            "a window destroyed during a load ends the sync and releases the vault",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddAssay(ArcAssay("DiskAssay", title = "Old title")))
                    (fun arcPath -> promise {
                        let! loadedArc = TestHelpers.loadArcAsync arcPath
                        let windowState = createTestWindow (testWindowOptions 95)

                        // Electron throws on window.id once the window is destroyed.
                        emitJsExpr
                            (windowState.Window, windowState.IsDestroyed)
                            "Object.defineProperty($0, 'id', { configurable: true, get: () => { if ($1()) { throw new Error('Object has been destroyed'); } return 95; } })"
                        |> ignore

                        let vault = ArcVault(windowState.Window)
                        vault.path <- Some arcPath
                        vault.SetArc loadedArc
                        do! TestHelpers.seedKnownDisk vault
                        do! changeAssayOnDisk arcPath "DiskAssay" "Disk title"

                        let loadGate, releaseLoad = TestHelpers.deferred ()
                        let loadStarted = ref false
                        let realLoad = vault.Sync.SnapshotLoad

                        vault.Sync.SnapshotLoad <-
                            fun path -> promise {
                                loadStarted.Value <- true
                                do! loadGate
                                return! realLoad path
                            }

                        let sync = vault.Sync.RequestSync true
                        do! TestHelpers.waitForCondition "the load started" (fun () -> loadStarted.Value)

                        windowState.Destroy()
                        releaseLoad ()
                        do! sync

                        Vitest.expect(vault.Sync.Mode = ArcSyncMode.Idle).toBe true
                    })
        )

        Vitest.test (
            "a DataMap edit that is the only change reads back after a Save",
            fun () ->
                let kinds = [
                    DataMapParent.Assay, "MapAssay"
                    DataMapParent.Study, "MapStudy"
                    DataMapParent.Workflow, "MapWorkflow"
                    DataMapParent.Run, "MapRun"
                ]

                withBaselinedVault
                    (fun arc ->
                        for parent, identifier in kinds do
                            addEntityWithDataMap arc parent identifier (realisticRow "data/old.csv")
                    )
                    (fun _ vault arcPath -> promise {
                        for parent, identifier in kinds do
                            let outcome =
                                submitEdit
                                    vault
                                    (editRowDto vault parent identifier "data/new.csv")
                                    vault.Sync.ArcRevision

                            Vitest.expect(outcome).toBe SetArcFileOutcome.Applied

                            match! vault.SaveArc() with
                            | Error error -> failwith error.Message
                            | Ok() -> ()

                            let! diskArc = loadSavedDataMapArcAsync arcPath
                            let row = (dataMapOfParent diskArc parent identifier).DataContexts.[0]
                            // The name of a row joins its file path and selector.
                            Vitest.expect(row.Name).toEqual (Some "data/new.csv#row=2")
                    })
        )

        Vitest.test (
            "a DataMap edit with a name only reads back after a Save",
            fun () ->
                withBaselinedVault
                    (fun arc -> addAssayWithDataMap arc "MapAssay")
                    (fun _ vault arcPath -> promise {
                        submitEdit vault (editDataMapDto vault "MapAssay" "Typed label") vault.Sync.ArcRevision
                        |> ignore

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let! diskArc = loadSavedDataMapArcAsync arcPath
                        Vitest.expect(dataMapNamesOf diskArc "MapAssay").toEqual [| "Typed label.csv" |]
                    })
        )

        Vitest.test (
            "a Save of a DataMap edit writes only the DataMap file",
            fun () ->
                withBaselinedVault
                    (fun arc ->
                        addAssayWithDataMap arc "MapAssay"
                        arc.AddAssay(ArcAssay("OtherAssay"))
                    )
                    (fun _ vault _ -> promise {
                        submitEdit vault (editDataMapDto vault "MapAssay" "Typed label") vault.Sync.ArcRevision
                        |> ignore

                        // The seeded workbook still holds the legacy DataMap sheet, so the first Save also strips it.
                        match! vault.WriteArc() with
                        | Error error -> failwith error.Message
                        | Ok paths ->
                            Vitest.expect(Array.sort paths).toEqual [|
                                "assays/MapAssay/isa.assay.xlsx"
                                "assays/MapAssay/isa.datamap.xlsx"
                            |]

                        submitEdit vault (editDataMapDto vault "MapAssay" "Second label") vault.Sync.ArcRevision
                        |> ignore

                        match! vault.WriteArc() with
                        | Error error -> failwith error.Message
                        | Ok paths -> Vitest.expect(paths).toEqual [| "assays/MapAssay/isa.datamap.xlsx" |]
                    })
        )

        Vitest.test (
            "a Save leaves an entity with an empty DataMap alone",
            fun () ->
                withBaselinedVault
                    (fun arc ->
                        let empty = ArcAssay("EmptyMapAssay")
                        empty.Datamap <- Some(Datamap.init ())
                        arc.AddAssay empty
                        arc.AddAssay(ArcAssay("OtherAssay", title = "Old title"))
                    )
                    (fun _ vault _ -> promise {
                        vault.arc.Value.GetAssay("OtherAssay").Title <- Some "Edited title"
                        vault.RefreshHasUnsavedArcChangesFlag()

                        match! vault.WriteArc() with
                        | Error error -> failwith error.Message
                        | Ok paths -> Vitest.expect(paths).toEqual [| "assays/OtherAssay/isa.assay.xlsx" |]
                    })
        )

        Vitest.test (
            "a Save of a DataMap edit shows no external change",
            fun () ->
                withBaselinedVault
                    (fun arc -> addAssayWithDataMap arc "MapAssay")
                    (fun _ vault arcPath -> promise {
                        submitEdit vault (editDataMapDto vault "MapAssay" "Typed label") vault.Sync.ArcRevision
                        |> ignore

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let loadCalls = countLoads vault
                        let loadingChanges = ResizeArray<bool>()

                        let handleFileEvent = vault.FileWatcher.FileEventController loadingChanges.Add

                        handleFileEvent "change" (join [| arcPath; "assays/MapAssay/isa.datamap.xlsx" |])
                        handleFileEvent "change" (join [| arcPath; "assays/MapAssay/isa.assay.xlsx" |])
                        do! waitForWatcherIdle loadingChanges
                        do! vault.Sync.RequestSync true

                        Vitest.expect(loadCalls.Value).toBe 0
                        Vitest.expect(dataMapNamesOf vault.arc.Value "MapAssay").toEqual [| "Typed label.csv" |]
                    })
        )
)


let private dataMapParentKinds = [|
    DataMapParent.Assay, "assay", "assays", "isa.assay.xlsx"
    DataMapParent.Study, "study", "studies", "isa.study.xlsx"
    DataMapParent.Run, "run", "runs", "isa.run.xlsx"
    DataMapParent.Workflow, "workflow", "workflows", "isa.workflow.xlsx"
|]

let private expectParentDataMapSheetAsync arcPath relativePath expected = promise {
    let! workbook = FsSpreadsheet.Js.Xlsx.fromXlsxFile (join [| arcPath; relativePath |])

    let hasSheet =
        workbook.GetWorksheets() |> Seq.exists (fun sheet -> sheet.Name = "isa_datamap")

    Vitest.expect(hasSheet).toBe expected
}

let private parentTitleOf (arc: ARC) parent identifier =
    match parent with
    | DataMapParent.Assay -> arc.GetAssay(identifier).Title
    | DataMapParent.Study -> arc.GetStudy(identifier).Title
    | DataMapParent.Run -> arc.GetRun(identifier).Title
    | DataMapParent.Workflow -> arc.GetWorkflow(identifier).Title

let private editDataMapParentDto (vault: ArcVault) parent identifier title =
    let arcFile =
        match parent with
        | DataMapParent.Assay ->
            let entity = vault.arc.Value.GetAssay(identifier).Copy()
            entity.Title <- Some title
            ArcFiles.Assay entity
        | DataMapParent.Study ->
            let entity = vault.arc.Value.GetStudy(identifier).Copy()
            entity.Title <- Some title
            ArcFiles.Study(entity, [])
        | DataMapParent.Run ->
            let entity = vault.arc.Value.GetRun(identifier).Copy()
            entity.Title <- Some title
            ArcFiles.Run entity
        | DataMapParent.Workflow ->
            let entity = vault.arc.Value.GetWorkflow(identifier).Copy()
            entity.Title <- Some title
            ArcFiles.Workflow entity

    match FileContentDTO.fromArcFile arcFile with
    | Some dto -> dto
    | None -> failwith "Expected a parent workbook DTO."

/// The upstream contracts reproduce the layout of an ARC saved before DataMaps moved to adjacent files.
let private writeLegacyParentDataMapAsync arcPath parent identifier name = promise {
    let dataMap = Datamap.init ()
    dataMap.DataContexts.Add(DataContext(name = name))

    let contracts =
        match parent with
        | DataMapParent.Assay ->
            let entity = ArcAssay(identifier)
            entity.Datamap <- Some dataMap
            entity.ToCreateContract(true)
        | DataMapParent.Study ->
            let entity = ArcStudy(identifier)
            entity.Datamap <- Some dataMap
            entity.ToCreateContract(true)
        | DataMapParent.Run -> ArcRun(identifier).ToCreateContract(true)
        | DataMapParent.Workflow -> ArcWorkflow(identifier).ToCreateContract(true)

    // Legacy run and workflow workbooks can hold this sheet although their writers omit it.
    if parent = DataMapParent.Run || parent = DataMapParent.Workflow then
        for contract in contracts do
            match contract.DTO with
            | Some(DTO.Spreadsheet workbook) ->
                workbook.AddWorksheet(ARCtrl.Spreadsheet.DatamapTable.toFsWorksheet dataMap)
            | _ -> ()

    match! ContractExecutor.fulfillContractsArcitisaAsync arcPath contracts with
    | Ok _ -> ()
    | Error errors -> failwith (PathHelpers.formatContractErrors errors)
}

Vitest.describe (
    "adjacent DataMap saving and migration",
    fun () ->
        for parent, kindName, zone, workbookName in dataMapParentKinds do
            let identifier = "LegacyParent"
            let workbookPath = $"{zone}/{identifier}/{workbookName}"
            let dataMapPath = $"{zone}/{identifier}/isa.datamap.xlsx"

            Vitest.test (
                $"saving a {kindName} parent moves its legacy DataMap sheet into the adjacent file",
                fun () ->
                    withRecordingSyncVault
                        ignore
                        (fun _ vault arcPath -> promise {
                            do! writeLegacyParentDataMapAsync arcPath parent identifier "legacy.csv"
                            Vitest.expect(existsSync (join [| arcPath; dataMapPath |])).toBe false
                            do! expectParentDataMapSheetAsync arcPath workbookPath true
                            do! vault.LoadArc()
                            baselineArcStaticHashes vault.arc.Value
                            do! TestHelpers.seedKnownDisk vault

                            let original = dataMapOfParent vault.arc.Value parent identifier

                            Vitest.expect(original.DataContexts |> Seq.choose _.Name |> Seq.toArray).toEqual [|
                                "legacy.csv"
                            |]

                            let outcome =
                                submitEdit
                                    vault
                                    (editDataMapParentDto vault parent identifier "Migrated title")
                                    vault.Sync.ArcRevision

                            Vitest.expect(outcome).toBe SetArcFileOutcome.Applied

                            match! vault.SaveArc() with
                            | Error error -> failwith error.Message
                            | Ok() -> ()

                            Vitest.expect(existsSync (join [| arcPath; dataMapPath |])).toBe true
                            do! expectParentDataMapSheetAsync arcPath workbookPath false
                            let! reloaded = loadSavedDataMapArcAsync arcPath
                            let saved = dataMapOfParent reloaded parent identifier

                            Vitest.expect(saved.DataContexts |> Seq.choose _.Name |> Seq.toArray).toEqual [|
                                "legacy.csv"
                            |]

                            Vitest.expect(parentTitleOf reloaded parent identifier).toEqual (Some "Migrated title")
                        })
            )

            Vitest.test (
                $"saving a {kindName} parent keeps its empty DataMap",
                fun () ->
                    withBaselinedVault
                        (fun arc ->
                            addEntityWithDataMap arc parent identifier (DataContext(name = "temporary.csv"))
                            (dataMapOfParent arc parent identifier).DataContexts.Clear()
                        )
                        (fun _ vault arcPath -> promise {
                            let outcome =
                                submitEdit
                                    vault
                                    (editDataMapParentDto vault parent identifier "Edited title")
                                    vault.Sync.ArcRevision

                            Vitest.expect(outcome).toBe SetArcFileOutcome.Applied

                            // The DataMap file is written only when it is missing on disk, so an existing one stays untouched.
                            match! vault.WriteArc() with
                            | Error error -> failwith error.Message
                            | Ok paths -> Vitest.expect(paths).toContain workbookPath

                            Vitest.expect(existsSync (join [| arcPath; dataMapPath |])).toBe true
                            do! expectParentDataMapSheetAsync arcPath workbookPath false
                            let! reloaded = loadSavedDataMapArcAsync arcPath
                            Vitest.expect((dataMapOfParent reloaded parent identifier).DataContexts.Count).toBe 0
                            Vitest.expect(parentTitleOf reloaded parent identifier).toEqual (Some "Edited title")
                        })
            )

        for parent, kindName, zone, workbookName in dataMapParentKinds |> Array.take 2 do
            Vitest.test (
                $"a {kindName} workbook holds no DataMap sheet after a parent edit and Save",
                fun () ->
                    withBaselinedVault
                        (fun arc -> addEntityWithDataMap arc parent "MapParent" (DataContext(name = "saved.csv")))
                        (fun _ vault arcPath -> promise {
                            let workbookPath = $"{zone}/MapParent/{workbookName}"
                            do! expectParentDataMapSheetAsync arcPath workbookPath true

                            let outcome =
                                submitEdit
                                    vault
                                    (editDataMapParentDto vault parent "MapParent" "Saved title")
                                    vault.Sync.ArcRevision

                            Vitest.expect(outcome).toBe SetArcFileOutcome.Applied

                            match! vault.SaveArc() with
                            | Error error -> failwith error.Message
                            | Ok() -> ()

                            do! expectParentDataMapSheetAsync arcPath workbookPath false
                            let! reloaded = loadSavedDataMapArcAsync arcPath
                            let dataMap = dataMapOfParent reloaded parent "MapParent"

                            Vitest.expect(dataMap.DataContexts |> Seq.choose _.Name |> Seq.toArray).toEqual [|
                                "saved.csv"
                            |]

                            Vitest.expect(parentTitleOf reloaded parent "MapParent").toEqual (Some "Saved title")
                        })
            )

        Vitest.test (
            "a DataMap edit keeps the newer adjacent file instead of the stale parent sheet",
            fun () ->
                withRecordingSyncVault
                    ignore
                    (fun _ vault arcPath -> promise {
                        do! writeLegacyParentDataMapAsync arcPath DataMapParent.Assay "MapAssay" "stale.csv"
                        let newer = Datamap.init ()
                        newer.DataContexts.Add(DataContext(name = "newer.csv"))
                        newer.DataContexts.Add(DataContext(name = "newer-second.csv"))
                        let parentInfo = DatamapParentInfo.create "MapAssay" DataMapParent.Assay

                        match!
                            ContractExecutor.fulfillContractsArcitisaAsync arcPath [|
                                newer.ToCreateContract(parentInfo)
                            |]
                        with
                        | Error errors -> failwith (PathHelpers.formatContractErrors errors)
                        | Ok _ -> ()

                        do! vault.LoadArc()
                        baselineArcStaticHashes vault.arc.Value
                        do! TestHelpers.seedKnownDisk vault

                        Vitest.expect(dataMapNamesOf vault.arc.Value "MapAssay").toEqual [|
                            "newer.csv"
                            "newer-second.csv"
                        |]

                        let outcome =
                            submitEdit vault (editDataMapDto vault "MapAssay" "newer-edited") vault.Sync.ArcRevision

                        Vitest.expect(outcome).toBe SetArcFileOutcome.Applied

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        let! reloaded = loadSavedDataMapArcAsync arcPath

                        Vitest.expect(dataMapNamesOf reloaded "MapAssay").toEqual [|
                            "newer-edited.csv"
                            "newer-second.csv"
                        |]
                    })
        )
)

Vitest.describe (
    "Text editor close protection",
    fun () ->
        Vitest.test (
            "unsaved text edits alone make closing ask first",
            fun () ->
                let windowState = createTestWindow (testWindowOptions 141)
                let vault = ArcVault(windowState.Window)
                ARC_VAULTS.OnCloseWindow(windowState.Window, vault, 141)
                vault.hasUnsavedTextChanges <- true

                windowState.TriggerClose()

                Vitest.expect(windowState.PreventedCloseCount()).toBe 1
                Vitest.expect((sentMessageTexts windowState "requestSaveBeforeQuit").Length).toBe 1
        )

        Vitest.test (
            "closing during ARC initialization still asks while text edits are unsaved",
            fun () ->
                let windowState = createTestWindow (testWindowOptions 142)
                let vault = ArcVault(windowState.Window)
                ARC_VAULTS.OnCloseWindow(windowState.Window, vault, 142)
                vault.isInitializingArc <- true
                vault.hasUnsavedTextChanges <- true

                windowState.TriggerClose()

                Vitest.expect(windowState.PreventedCloseCount()).toBe 1
        )

        Vitest.test (
            "a window without unsaved text or ARC edits closes without asking",
            fun () ->
                let windowState = createTestWindow (testWindowOptions 143)
                let vault = ArcVault(windowState.Window)
                ARC_VAULTS.OnCloseWindow(windowState.Window, vault, 143)

                windowState.TriggerClose()

                Vitest.expect(windowState.PreventedCloseCount()).toBe 0
                Vitest.expect((sentMessageTexts windowState "requestSaveBeforeQuit").Length).toBe 0
        )
)

Vitest.describe (
    "ArcVault lifecycle checks",
    fun () ->
        let renamingOrClosing = "The ARC is renaming or closing. Try again in a moment."

        /// CanCheckGitStateOnFocus needs a large object index. The empty listing keeps its background build
        /// from opening a real Git session.
        let withLifecycleVault (check: ArcVault -> JS.Promise<unit>) =
            TestHelpers.withTempDirectory
                "arcitisa-lifecycle-"
                (fun root -> promise {
                    let vault = ArcVault(TestHelpers.testWindow ())
                    vault.path <- Some root
                    vault.SetArc(ARC("lifecycle"))
                    vault.LargeObjects.Listing <- fun _ _ -> promise { return Ok [||] }
                    vault.LargeObjects.StartIndex()

                    try
                        do! check vault
                    finally
                        vault.LargeObjects.DisposeIndex()
                })

        let expectDirectoryLoadAllowed (vault: ArcVault) = promise {
            match! vault.FileTree.LoadDirectory "" with
            | Ok _ -> ()
            | Error error -> failwith error.Message
        }

        let focusChecks (vault: ArcVault) = {|
            Sync = vault.Sync.CanRequestSyncOnFocus
            WatcherRestart = vault.FileWatcher.CanRestartOnFocus
            GitState = vault.LargeObjects.CanCheckGitStateOnFocus
        |}

        let expectBaseline (vault: ArcVault) = promise {
            Vitest.expect(focusChecks vault).toEqual {|
                Sync = true
                WatcherRestart = true
                GitState = true
            |}

            do! expectDirectoryLoadAllowed vault
        }

        let revalidationFindsNewFile (vault: ArcVault) = promise {
            let filePath = join [| vault.path.Value; "revalidate.txt" |]
            TestHelpers.writeText filePath "new"
            do! vault.FileTree.RevalidateDirectories [| "" |]
            return (vault.FileTree.Writer.Tree.TryFind filePath).IsSome
        }

        for name, setFlag in
            [
                "isRenamingArcRoot", (fun (vault: ArcVault) -> vault.isRenamingArcRoot <- true)
                "isCloseRequestPending", (fun (vault: ArcVault) -> vault.isCloseRequestPending <- true)
                "isCloseApproved", (fun (vault: ArcVault) -> vault.isCloseApproved <- true)
            ] do
            Vitest.test (
                $"{name} blocks the focus checks and file tree requests",
                fun () ->
                    withLifecycleVault (fun vault -> promise {
                        do! expectBaseline vault
                        setFlag vault

                        Vitest.expect(focusChecks vault).toEqual {|
                            Sync = false
                            WatcherRestart = false
                            GitState = false
                        |}

                        match! vault.FileTree.LoadDirectory "" with
                        | Ok _ -> failwith "Expected the directory load to be rejected."
                        | Error error -> Vitest.expect(error.Message).toBe renamingOrClosing

                        let! found = revalidationFindsNewFile vault
                        Vitest.expect(found).toBe false
                    })
            )

        for name, setFlag in
            [
                "isWaitingForImportCleanup", (fun (vault: ArcVault) -> vault.isWaitingForImportCleanup <- true)
                "isWaitingForOperationsOnClose", (fun (vault: ArcVault) -> vault.isWaitingForOperationsOnClose <- true)
            ] do
            Vitest.test (
                $"{name} blocks the focus watcher restart and allows the other lifecycle checks",
                fun () ->
                    withLifecycleVault (fun vault -> promise {
                        do! expectBaseline vault
                        setFlag vault

                        Vitest.expect(focusChecks vault).toEqual {|
                            Sync = true
                            WatcherRestart = false
                            GitState = true
                        |}

                        do! expectDirectoryLoadAllowed vault

                        let! found = revalidationFindsNewFile vault
                        Vitest.expect(found).toBe true
                    })
            )

        // The focus watcher restart reads these two through CanRevalidateFileTree, like the large object check.
        for name, setCondition in
            [
                "an ARC that is still initializing", (fun (vault: ArcVault) -> vault.isInitializingArc <- true)
                "a vault without an ARC path", (fun (vault: ArcVault) -> vault.path <- None)
            ] do
            Vitest.test (
                $"{name} blocks the focus checks",
                fun () ->
                    withLifecycleVault (fun vault -> promise {
                        do! expectBaseline vault
                        setCondition vault

                        Vitest.expect(focusChecks vault).toEqual {|
                            Sync = false
                            WatcherRestart = false
                            GitState = false
                        |}
                    })
            )

        Vitest.test (
            "a running write blocks the checks that read CanRevalidateFileTree and allows the other lifecycle checks",
            fun () ->
                withLifecycleVault (fun vault -> promise {
                    do! expectBaseline vault

                    let mutable releaseWrite: unit -> unit = ignore

                    let writeGate =
                        JS.Constructors.Promise.Create(fun resolve _ -> releaseWrite <- (fun () -> resolve ()))

                    let write = vault.Sync.WithExternalOperationScope(false, fun () -> writeGate)
                    Vitest.expect(vault.Sync.IsBusyWriting).toBe true

                    Vitest.expect(focusChecks vault).toEqual {|
                        Sync = true
                        WatcherRestart = false
                        GitState = false
                    |}

                    do! expectDirectoryLoadAllowed vault

                    let! found = revalidationFindsNewFile vault
                    Vitest.expect(found).toBe false

                    releaseWrite ()
                    do! write
                })
        )
)
