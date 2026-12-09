namespace Renderer.Components.LeftSidebar.FileExplorer

open Renderer.Components.Helper
open Renderer.Components.Helper.ArcViewHelper
open Renderer.Components.LeftSidebar.FileExplorer.Modals
open Arcitisa.Components
open Arcitisa.Components.Page.FileExplorer.Types
open Arcitisa.Components.Primitive.ErrorModal.Types
open Arcitisa.Components.Primitive.ErrorModal.Context
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.FileIOTypes
open Arcitisa.Electron.Shared.FileIOHelper
open Feliz
open Fable.Core
open ARCtrl
open Types
open Helper
open FileTreeMaterialization
open Renderer
open Renderer.Components.LeftSidebar.FileExplorer.Types

module private FileTreeHelper =

    type FileTreeDialog =
        | CreateDialog of ArcFilesDiscriminate
        | FileSystemCreateDialog of FileSystemCreateDraft
        | RenameDialog of ArcRenameDraft
        | DeleteDialog of FileItem
        | FreeLfsDialog of string
        | FreeLfsFolderDialog of string
        | CreateNoteDialog of NoteCreation.NoteLocation

open FileTreeHelper

[<Erase; Mangle(false)>]
type FileTree =

    [<ReactComponent>]
    static member private EmptyFileTreePlaceholder() =
        Html.div [
            prop.className "swt:p-4 swt:text-center swt:text-gray-500"
            prop.text "No files found."
        ]

    /// createNoteHandle receives the function that opens the note dialog for a note in notes/<date>/, so the sidebar
    /// toolbar can open it.
    [<ReactComponent>]
    static member FileTree
        (
            rootContextMenuRef: IRefValue<Browser.Types.HTMLElement option>,
            ?createNoteHandle: IRefValue<(unit -> unit) option>
        ) =

        let pageStateCtx = Renderer.Context.PageStateContext.usePageStateCtx ()
        let appStateCtx = Renderer.Context.AppStateContext.useAppStateCtx ()
        let fileStateCtx = Renderer.Context.FileStateContext.useFileStateCtx ()
        let leaveGuard = Renderer.Context.LeaveGuardContext.useLeaveGuardCtx ()
        let navigation = Renderer.Components.Helper.FileNavigation.useFileNavigation ()

        /// Asks to save or discard the open text document when an operation on path would remove or move it.
        let confirmLeaveFor (path: string) : JS.Promise<bool> =
            match leaveGuard.documentPath () with
            | Some documentPath when
                leaveGuard.isDirty ()
                && Arcitisa.Electron.Shared.TextDocumentHelper.isPathOrAncestor path documentPath
                ->
                leaveGuard.confirmLeave ()
            | _ -> Promise.lift true

        /// A dirty text document whose file vanished keeps its page and its selection, so the edits can be saved again.
        let isDirtyDocument (selectedPath: string option) =
            selectedPath |> Option.exists leaveGuard.isDirtyDocument

        // The open document hears once that its file is gone, when the tree first knows it. Effects that run again
        // while the tree still says so do not repeat it, because a repeat after a save that recreated the file would
        // mark it missing again.
        let reportedRemovalRef = React.useRef (None: string option)

        let reportRemovedOnce (path: string) =
            if reportedRemovalRef.current <> Some path then
                reportedRemovalRef.current <- Some path
                leaveGuard.notifyRemoved path

        let expansionCtx =
            Renderer.Context.FileTreeExpansionContext.useFileTreeExpansionCtx ()

        let snapshot = Renderer.Context.FileTreeHooks.useFileTreeSnapshot ()

        let selectionKnown =
            Renderer.Context.FileTreeHooks.useFileTreeKnows (
                fileStateCtx.state.Selection.TreePath |> Option.map PathHelpers.normalizePath
            )

        let gitStateCtx = Renderer.Context.GitStateContext.useGitStateCtx ()

        let errorModal = useErrorModalCtx ()

        let arcScopeId =
            appStateCtx
            |> Option.map PathHelpers.normalizePath
            |> Option.bind (fun path ->
                if System.String.IsNullOrWhiteSpace path then
                    None
                else
                    Some path
            )

        let activeDialog, setActiveDialog = React.useState<FileTreeDialog option> None
        let isDialogBusy, setIsDialogBusy = React.useState false

        let lfsActivityCtx = Renderer.Context.LfsActivityContext.useLfsActivityCtx ()
        let tryFindLfs = Renderer.Context.LargeObjectStore.useLargeObjectLookup ()
        let largeObjectStore = Renderer.Context.LargeObjectStore.useLargeObjectStore ()
        let lfsActivityByPath = lfsActivityCtx.activities

        // Progress changes this value but not lfsActivityCtx, so the path indexes below stay as they are.
        let runningLfsActions =
            Renderer.Context.LfsActivityContext.useLfsRunningActionsCtx ()

        // The row checks (Rename and Delete locks) and the busy children of a folder read these once per change of
        // the activities, so a tree rebuild stays linear when thousands of files are busy.
        let lfsActivePaths =
            React.useMemo (
                (fun () ->
                    lfsActivityByPath
                    |> Map.toSeq
                    |> Seq.map fst
                    |> Renderer.Context.LfsActivityContext.LfsActivePathIndex.create
                ),
                [| box lfsActivityByPath |]
            )

        let busyByParent =
            React.useMemo (
                (fun () -> Renderer.Context.LfsActivityContext.LfsActivityState.busyEntriesByParent lfsActivityByPath),
                [| box lfsActivityByPath |]
            )

        // The delete confirmation reads the paths through this ref, so it sees the actions that
        // started after the modal opened.
        let lfsActivePathsRef = React.useRef lfsActivePaths
        lfsActivePathsRef.current <- lfsActivePaths

        let runLfsActionWithActivity
            (activity: string)
            (kind: Renderer.Context.LfsActivityContext.LfsActionKind)
            (runAction: string -> string -> JS.Promise<Result<unit, string>>)
            (relativePath: string)
            : JS.Promise<Result<unit, GitLfsActionFailure>> =
            let entry =
                Renderer.Context.FileTreeStore.tryFind fileStateCtx.fileTreeStore.Snapshot relativePath

            // The action picks its operation id here, so the context can follow the progress of that id.
            lfsActivityCtx.run
                activity
                entry
                (fun path ->
                    let operationId = System.Guid.NewGuid().ToString()

                    let runningAction: Renderer.Context.LfsActivityContext.LfsRunningAction = {
                        OperationId = operationId
                        Kind = kind
                        Target = path
                        IsFolder = false
                        FileCount = 1
                        Count = None
                        StepPercent = None
                        StartedAt = 0.0
                    }

                    lfsActivityCtx.track
                        runningAction
                        (fun () ->
                            runAction operationId path
                            |> Promise.map (Result.mapError GitLfsActionFailure.ofMessage)
                        )
                )
                relativePath

        let runDownloadLfsFile relativePath =
            runLfsActionWithActivity
                "Downloading"
                Renderer.Context.LfsActivityContext.LfsActionKind.Download
                Renderer.Components.Helper.GitLfsHelper.runDownloadLfsFile
                relativePath

        let runFreeLocalLfsCopy relativePath =
            runLfsActionWithActivity
                "Freeing"
                Renderer.Context.LfsActivityContext.LfsActionKind.Free
                Renderer.Components.Helper.GitLfsHelper.runFreeLocalLfsCopy
                relativePath

        // getFolderLargeObjects reads the snapshot on each call, so a lookup sees the latest large object state.
        let getFolderLargeObjects (folderPath: string) =
            Renderer.Context.LargeObjectStore.LargeObjectSnapshot.folderObjects folderPath largeObjectStore.Snapshot

        // The folder stays busy for the whole action. The action marks its files busy too, which disables their own
        // actions and keeps the rows of files that a Free briefly moves away.
        let runLfsFolderAction
            (action: Renderer.Components.Helper.GitLfsHelper.FolderLfsAction)
            (folderPath: string)
            : unit =
            let folderEntry =
                Renderer.Context.FileTreeStore.tryFind fileStateCtx.fileTreeStore.Snapshot folderPath

            lfsActivityCtx.run
                action.Activity
                folderEntry
                (fun _ -> promise {
                    let paths = action.SelectPaths(getFolderLargeObjects folderPath)

                    if paths.Length > 0 then
                        let targets =
                            paths
                            |> Array.map (
                                Renderer.Context.LfsActivityContext.LfsActivityState.batchTarget
                                    fileStateCtx.fileTreeStore.Snapshot
                            )

                        let! result =
                            lfsActivityCtx.runAll
                                action.Activity
                                targets
                                (fun () ->
                                    let operationId = System.Guid.NewGuid().ToString()

                                    let runningAction: Renderer.Context.LfsActivityContext.LfsRunningAction = {
                                        OperationId = operationId
                                        Kind = action.Kind
                                        Target = folderPath
                                        IsFolder = true
                                        FileCount = paths.Length
                                        Count = None
                                        StepPercent = None
                                        StartedAt = 0.0
                                    }

                                    lfsActivityCtx.track
                                        runningAction
                                        (fun () -> promise {
                                            match! action.RunBatch operationId paths with
                                            | Ok() -> return Ok()
                                            | Error batchFailure ->
                                                let message, details =
                                                    Renderer.Components.Helper.GitLfsHelper.folderFailureText
                                                        (PathHelpers.getFileName folderPath)
                                                        action.Outcome
                                                        paths.Length
                                                        batchFailure

                                                let failure: GitLfsActionFailure = {
                                                    Message = message
                                                    Details = details
                                                }

                                                return Error failure
                                        })
                                )

                        match result with
                        | Error failure ->
                            errorModal.enqueue (
                                ErrorModalRequest.create (
                                    failure.Message,
                                    title = action.FailureTitle,
                                    ?details = failure.Details,
                                    ?scopeId = arcScopeId
                                )
                            )
                        | Ok() -> ()

                    return Ok()
                })
                folderPath
            |> Promise.start

        let downloadLfsFolder =
            runLfsFolderAction Renderer.Components.Helper.GitLfsHelper.FolderLfsAction.download

        let freeLfsFolder =
            runLfsFolderAction Renderer.Components.Helper.GitLfsHelper.FolderLfsAction.free

        React.useEffect (
            (fun () ->
                let selection = fileStateCtx.state.Selection.TreePath

                if FileExplorerStateReconciliation.isKnownAbsent selectionKnown then
                    match selection with
                    | Some path when isDirtyDocument selection -> reportRemovedOnce path
                    | _ ->
                        fileStateCtx.setSelection ArcSelection.empty

                        if
                            FileExplorerStateReconciliation.shouldResetPageStateAfterSelectionRemoval
                                pageStateCtx.state
                        then
                            pageStateCtx.setState None
                else
                    reportedRemovalRef.current <- None
            ),
            [|
                box selectionKnown
                box fileStateCtx.state.Selection.TreePath
                box pageStateCtx.state
            |]
        )

        let withBusy =
            Renderer.Context.LfsActivityContext.LfsActivityState.withBusyChildren busyByParent

        // Entries are immutable and keep their instance while unchanged, so the base row of an entry is built once.
        // A new large object snapshot gets a new cache, because the rows carry that state.
        let itemCache =
            React.useMemo (
                (fun () -> Renderer.ReferenceCache.ReferenceCache<FileEntry, FileItem>()),
                [| box tryFindLfs |]
            )

        let createFileItem (entry: FileEntry) =
            let baseItem = itemCache.GetOrAdd(entry, Helper.createItem tryFindLfs)

            // Only the entries with a running action get a copy.
            if lfsActivityByPath.IsEmpty then
                baseItem
            else
                match Map.tryFind entry.path lfsActivityByPath with
                | Some activity -> {
                    baseItem with
                        LfsActivity = Some activity.Label
                  }
                | None -> baseItem

        let rootEntry = Renderer.Context.FileTreeStore.tryFind snapshot ""

        let materializedIds =
            React.useMemo (
                (fun () ->
                    fileStateCtx.state.Selection.TreePath
                    |> Option.map Renderer.Context.FileTreeExpansionContext.ancestorPaths
                    |> Option.defaultValue []
                    |> Set.ofList
                    |> Set.union expansionCtx.expandedIds

                ),
                [|
                    box fileStateCtx.state.Selection.TreePath
                    box expansionCtx.expandedIds
                |]
            )

        let materializedRoot =
            React.useMemo (
                (fun () ->
                    rootEntry
                    |> Option.map (fun root -> {
                        createFileItem root with
                            Children =
                                Some(
                                    FileTreeMaterialization.buildVisibleItems
                                        createFileItem
                                        withBusy
                                        snapshot
                                        materializedIds
                                )
                    })
                ),
                [|
                    box snapshot
                    box materializedIds
                    box tryFindLfs
                    box lfsActivityByPath
                |]
            )

        // A folder shows its load: an ellipsis icon while it loads and the error tone after a failure until the
        // next expand retries it. The overlay copies the folder rows with a state and leaves every other row alone,
        // so a change of the load states does not rebuild the items.
        let loadStateRoot =
            React.useMemo (
                (fun () ->
                    if expansionCtx.loadStates.IsEmpty then
                        materializedRoot
                    else
                        materializedRoot
                        |> Option.map (fun root -> {
                            root with
                                Children =
                                    root.Children
                                    |> Option.map (
                                        FileTreeMaterialization.overlayDirectories (fun item ->
                                            match item.Path with
                                            | None -> item
                                            | Some path ->
                                                match
                                                    Map.tryFind
                                                        (PathKey.ofPath snapshot.CaseInsensitive path)
                                                        expansionCtx.loadStates
                                                with
                                                | Some Renderer.Context.FileTreeExpansionContext.Loading -> {
                                                    item with
                                                        Icon = FileItemIcon.MoreHorizontal
                                                        IconTone = Some FileItemIconTone.Info
                                                  }
                                                | Some(Renderer.Context.FileTreeExpansionContext.Failed _) -> {
                                                    item with
                                                        IconTone = Some FileItemIconTone.Error
                                                  }
                                                | None -> item
                                        )
                                    )
                        })
                ),
                [|
                    box materializedRoot
                    box expansionCtx.loadStates
                    box snapshot.CaseInsensitive
                |]
            )

        // The live progress text goes on the rows of the running actions. Only these rows are copied. The item
        // cache and the path indexes above are not rebuilt for a progress event. Log output also changes the running
        // actions, so the memo below follows the text of the details, and a log batch leaves the rows alone.
        let busyDetailsNow =
            Renderer.Context.LfsActivityContext.LfsRunningAction.busyDetails runningLfsActions

        let busyDetailsKey =
            busyDetailsNow
            |> Map.toArray
            |> Array.map (fun (path, text) -> path + "\u0000" + text)
            |> String.concat "\n"

        let busyDetails =
            React.useMemo ((fun () -> busyDetailsNow), [| box busyDetailsKey |])

        let displayRoot =
            React.useMemo (
                (fun () ->
                    if busyDetails.IsEmpty then
                        loadStateRoot
                    else
                        loadStateRoot
                        |> Option.map (fun root -> {
                            root with
                                Children =
                                    root.Children
                                    |> Option.map (FileTreeMaterialization.overlayBusyDetails busyDetails)
                        })
                ),
                [| box loadStateRoot; box busyDetails |]
            )

        let openPreview (item: FileItem) =
            match FileTreeClick.targetOfClick item with
            | FileTreeClick.MissingPath ->
                errorModal.enqueue (
                    ErrorModalRequest.create ($"File '{item.Name}' has no path.", title = "Preview failed")
                )
            // A click on a folder only expands or collapses it. The open page and the selection stay,
            // because the open page, such as the Markdown editor, saves to the selected path.
            | FileTreeClick.Folder -> ()
            | FileTreeClick.File selectedPath ->
                navigation.OpenFile selectedPath (Arcitisa.Components.Page.FileExplorer.Helper.needsLfsDownload item)
                |> Promise.start

        let reloadPreviewAfterFileTreeUpdate path transformPageState =
            let applyReloadError details =
                pageStateCtx.setState (
                    Some(
                        Renderer.Types.PageState.ErrorPage
                            $"The preview could not be refreshed after the File Explorer changed. Select the file again. Details: {details}"
                    )
                )

            promise {
                match! openView path with
                | Ok pageState -> pageStateCtx.setState (Some(transformPageState pageState))
                | Error errorMessage -> applyReloadError errorMessage
            }
            |> Promise.catch (fun exn -> applyReloadError exn.Message)
            |> Promise.start

        FileExplorerStateReconciliation.useReconcileSelectedPreview
            tryFindLfs
            fileStateCtx.state.Selection.TreePath
            pageStateCtx.state
            expansionCtx.contentStamp
            reloadPreviewAfterFileTreeUpdate
            // The reconciliation calls this once per change, when the selected file became a large file pointer.
            (fun () ->
                match fileStateCtx.state.Selection.TreePath with
                | Some path when isDirtyDocument (Some path) -> leaveGuard.notifyRemoved path
                | _ -> pageStateCtx.setState None
            )

        let handleExpansionChange (item: FileItem) (willExpand: bool) =
            if willExpand then
                match item.Path with
                | Some path -> expansionCtx.expandDirectory path
                | None -> ()

        let openDialog dialog =
            setIsDialogBusy false
            setActiveDialog (Some dialog)

        let closeDialog () =
            setIsDialogBusy false
            setActiveDialog None

        let openFileSystemCreateModal kind (item: FileItem) =
            if canCreateFileSystemItemIn kind item then
                openDialog (FileSystemCreateDialog { Parent = item; Kind = kind })

        // The context menu runs Free through this request, which only opens the confirmation.
        let requestFreeLocalLfsCopy (relativePath: string) : JS.Promise<Result<unit, GitLfsActionFailure>> =
            openDialog (FreeLfsDialog relativePath)
            promise { return Ok() }

        let requestFreeLfsFolder (folderPath: string) =
            openDialog (FreeLfsFolderDialog folderPath)

        let openNoteDialog (folderPath: string) =
            openDialog (CreateNoteDialog(NoteCreation.locationOf folderPath))

        // The dialog state setters never change, so the handle can be set once.
        React.useEffect (
            (fun () ->
                createNoteHandle
                |> Option.iter (fun handle -> handle.current <- Some(fun () -> openNoteDialog ""))

                { new System.IDisposable with
                    member _.Dispose() =
                        createNoteHandle |> Option.iter (fun handle -> handle.current <- None)
                }
            ),
            [||]
        )

        // The row getters below keep their identity until their inputs change. A new identity re-renders every row.
        // The dialog state setters never change, so the workflows that only open dialogs can be created once.
        let requestDeleteItem =
            React.useMemo (
                (fun () -> FileTreeDeleteWorkflow.requestDeleteItem (Option.iter (DeleteDialog >> openDialog))),
                [||]
            )

        let requestRenameItem =
            React.useMemo (
                (fun () ->
                    FileTreeRenameWorkflow.requestRenameItem
                        (Option.iter (RenameDialog >> openDialog))
                        errorModal.enqueue
                ),
                [| box errorModal.enqueue |]
            )

        let rootPath = rootEntry |> Option.map (fun root -> root.path)

        let canCreateFromItem =
            React.useCallback (
                (fun (item: FileItem) ->
                    match rootPath with
                    | Some path -> tryGetInlineArcCreateKind path item
                    | None -> None
                    |> Option.isSome
                ),
                [| box rootPath |]
            )

        let createFromItem =
            React.useCallback (
                (fun (item: FileItem) ->
                    match rootPath with
                    | Some path -> tryGetInlineArcCreateKind path item
                    | None -> None
                    |> Option.iter (fun kind -> openDialog (CreateDialog kind))
                ),
                [| box rootPath |]
            )

        let canDeleteItem =
            React.useCallback (
                (fun (item: FileItem) ->
                    not (FileTreeContextMenu.isLockedByLfsActivity lfsActivePaths item)
                    && canDeleteFileItem item
                ),
                [| box lfsActivePaths |]
            )

        let applyCreateError errorMessage =
            errorModal.enqueue (ErrorModalRequest.create (errorMessage, title = "Could not create ARC file"))

        let applyFileSystemCreateError errorMessage =
            errorModal.enqueue (ErrorModalRequest.create (errorMessage, title = "Could not create file or folder"))

        let createConfig applyError : FileTreeCreateWorkflow.CreateConfig = {
            setIsCreating = setIsDialogBusy
            applyError = applyError
            revealInTree = expansionCtx.revealPaths
            openCreated = openPreview
            closeCreateModal = closeDialog
        }

        let reloadPreviewByPath (path: string) : JS.Promise<Result<unit, string>> = promise {
            let! openResult = openView path

            match openResult with
            | Ok pageState ->
                pageStateCtx.setState (Some pageState)
                return Ok()
            | Error errorMessage -> return Error errorMessage
        }

        let (activeCreateKind, activeFileSystemCreateDraft, activeRenameDraft, activeDeleteItem) =
            match activeDialog with
            | Some(CreateDialog kind) -> Some kind, None, None, None
            | Some(FileSystemCreateDialog draft) -> None, Some draft, None, None
            | Some(RenameDialog renameDraft) -> None, None, Some renameDraft, None
            | Some(DeleteDialog item) -> None, None, None, Some item
            | Some(FreeLfsDialog _)
            | Some(FreeLfsFolderDialog _)
            | Some(CreateNoteDialog _)
            | None -> None, None, None, None

        let activeNoteLocation =
            match activeDialog with
            | Some(CreateNoteDialog location) -> Some location
            | _ -> None

        let activeFreeLfsPath =
            match activeDialog with
            | Some(FreeLfsDialog path) -> Some path
            | _ -> None

        let activeFreeLfsFolderPath =
            match activeDialog with
            | Some(FreeLfsFolderDialog path) -> Some path
            | _ -> None

        let confirmFreeLfsFolder () =
            activeFreeLfsFolderPath
            |> Option.iter (fun path ->
                closeDialog ()
                freeLfsFolder path
            )

        let confirmFreeLocalLfsCopy () =
            activeFreeLfsPath
            |> Option.iter (fun path ->
                closeDialog ()

                promise {
                    match! runFreeLocalLfsCopy path with
                    | Ok() -> ()
                    | Error failure ->
                        errorModal.enqueue (
                            ErrorModalRequest.create (
                                $"Git LFS cleanup failed for '{PathHelpers.getFileName path}': {failure.Message}",
                                title = "Git LFS cleanup failed",
                                ?details = failure.Details,
                                ?scopeId = arcScopeId
                            )
                        )
                }
                |> Promise.start
            )

        let confirmDeleteItem () =
            if not isDialogBusy then
                FileTreeDeleteWorkflow.confirmDeleteItem {
                    pendingDeleteItem = activeDeleteItem
                    closeDeleteModal = closeDialog
                    setIsDeleting = setIsDialogBusy
                    enqueueError = errorModal.enqueue
                    getLfsActivePaths = fun () -> lfsActivePathsRef.current
                    confirmLeaveFor = confirmLeaveFor
                    deletePath = Api.ipcArcVaultApi.deletePath
                }

        let createArcEntry kind (identifier: string) =
            if not isDialogBusy then
                // The entity files sit directly in the loaded entity folders of the zone folder.
                let existingPaths =
                    let current = fileStateCtx.fileTreeStore.Snapshot

                    arcCreateKinds
                    |> List.tryFind (fun config -> config.Kind = kind)
                    |> Option.map (fun config ->
                        Renderer.Context.FileTreeStore.children current config.FolderName
                        |> Array.collect (fun entity -> Renderer.Context.FileTreeStore.children current entity.path)
                        |> Array.map _.path
                    )
                    |> Option.defaultValue [||]

                match tryBuildArcCreateDraft kind identifier existingPaths with
                | Error errorMessage -> applyCreateError errorMessage
                | Ok draft ->
                    FileTreeCreateWorkflow.createArcEntry
                        (createConfig applyCreateError)
                        Api.ipcArcVaultApi.addArcFile
                        draft

        let createFileSystemItem (name: string) =
            if not isDialogBusy then
                match activeFileSystemCreateDraft with
                | None -> closeDialog ()
                | Some draft ->
                    match draft.Parent.Path |> Option.map PathHelpers.normalizeCanonicalRelativePath with
                    | None -> applyFileSystemCreateError "Could not resolve the selected folder path."
                    | Some parentPath ->
                        FileTreeCreateWorkflow.createFileSystemItem
                            (createConfig applyFileSystemCreateError)
                            Api.ipcArcVaultApi.createFileSystemItem
                            {
                                parentPath = parentPath
                                name = name
                                kind = draft.Kind
                            }

        let noteDate = System.DateTime.Today

        let createNote (title: string) =
            if not isDialogBusy then
                match activeNoteLocation with
                | None -> closeDialog ()
                | Some location ->
                    FileTreeCreateWorkflow.createNote
                        (createConfig (fun message ->
                            errorModal.enqueue (ErrorModalRequest.create (message, title = "Could not create note"))
                        ))
                        (fun () ->
                            NoteCreation.create
                                {
                                    pathExists = Api.ipcArcVaultApi.pathExists
                                    writeFile = Api.ipcArcVaultApi.writeFile
                                    createFileSystemItem = Api.ipcArcVaultApi.createFileSystemItem
                                }
                                location
                                noteDate
                                title
                        )

        let createDataMap (parentInfo: DatamapParentInfo) =
            FileTreeCreateWorkflow.createDataMap
                {
                    createConfig applyCreateError with
                        setIsCreating = ignore
                        closeCreateModal = ignore
                }
                Api.ipcArcVaultApi.addArcFile
                parentInfo

        let tryFindDataMapItemByPath path =
            Renderer.Context.FileTreeStore.tryFind fileStateCtx.fileTreeStore.Snapshot path
            |> Option.map (fun entry ->
                let item =
                    Arcitisa.Components.Page.FileExplorer.Types.FileTree.createFile
                        entry.name
                        (Some entry.path)
                        FileItemIcon.Document

                { item with Id = entry.path }
            )

        let itemActions =
            React.useCallback (
                (fun (item: FileItem) -> [
                    yield!
                        rootFolderContextMenuItems
                            "notes"
                            "Create new item in"
                            "swt:fluent--note-add-24-regular"
                            (fun () -> openNoteDialog "notes")
                            item
                    yield! FileTreeContextMenu.renameContextMenuItems lfsActivePaths requestRenameItem item
                ]),
                [| box lfsActivePaths; box requestRenameItem |]
            )

        let runToggleLfsMark (relativePath: string) (markAsLfs: bool) = promise {
            let! result = Renderer.Components.Helper.GitLfsHelper.runToggleLfsMark relativePath markAsLfs
            gitStateCtx.refresh ()

            match result with
            | Ok() -> return Ok()
            | Error errorMessage -> return Error errorMessage
        }

        let importExternalPaths (kind: FileSystemItemKind) (targetRelativePath: string) = promise {
            let! result = fileStateCtx.importExternalPaths kind targetRelativePath

            Helper.importRevealPaths result targetRelativePath |> expansionCtx.revealPaths

            return result |> Result.map ignore
        }

        let contextMenuConfig: ContextMenuConfig = {
            openItem = openPreview
            arcRootPath = appStateCtx
            openCreateModal = (fun kind -> openDialog (CreateDialog kind))
            openNoteDialog = (fun item -> openNoteDialog (item.Path |> Option.defaultValue ""))
            createDataMap = createDataMap
            tryFindDataMapItemByPath = tryFindDataMapItemByPath
            openFileSystemCreateModal = openFileSystemCreateModal
            requestRenameItem = requestRenameItem
            requestDeleteItem = requestDeleteItem
            pathActionConfig = {
                openPathInFileExplorer = Api.ipcArcVaultApi.showPathInFileExplorer
                openPathWithDefaultApplication = Api.ipcArcVaultApi.openPathWithDefaultApplication
                importExternalPaths = importExternalPaths
                enqueueError = errorModal.enqueue
            }
            enqueueError = errorModal.enqueue
            runToggleLfsMark = runToggleLfsMark
            runDownloadLfsFile = runDownloadLfsFile
            runFreeLocalLfsCopy = requestFreeLocalLfsCopy
            getFolderLargeObjects = getFolderLargeObjects
            runDownloadLfsFolder = downloadLfsFolder
            requestFreeLfsFolder = requestFreeLfsFolder
            refreshDirectory = (fun (item: FileItem) -> item.Path |> Option.iter expansionCtx.refreshDirectory)
            lfsActivePaths = lfsActivePaths
        }

        let createContextMenuItems =
            FileTreeContextMenu.createContextMenuItems contextMenuConfig arcScopeId

        let rootContextMenu rootItem =
            let rootMenuItem = {
                rootItem with
                    Path = Some ""
                    IsDirectory = true
            }

            Arcitisa.Components.Primitive.ContextMenu.ContextMenu.ContextMenu(
                (fun _ ->
                    FileTreeContextMenu.rootContextMenuItems contextMenuConfig rootMenuItem
                    |> List.map (fun item -> item.ToPrimitiveContextMenuItem())
                ),
                ref = rootContextMenuRef,
                onSpawn = (fun _ -> Some(box ()))
            )

        // The pill action reads the download through a ref, so it keeps its identity across renders.
        let runDownloadRef = React.useRef runDownloadLfsFile
        runDownloadRef.current <- runDownloadLfsFile

        let getItemStatusAction =
            React.useMemo (
                (fun () ->
                    Renderer.Components.FileExplorerLfs.createLfsPillAction
                        errorModal.enqueue
                        arcScopeId
                        (fun path -> runDownloadRef.current path)
                ),
                [| box errorModal.enqueue; box arcScopeId |]
            )

        let confirmRenameItem (newName: string) =
            if not isDialogBusy then
                FileTreeRenameWorkflow.confirmRenameItem
                    {
                        pendingRenameDraft = activeRenameDraft
                        selectedTreePath = fileStateCtx.state.Selection.TreePath
                        pageState = pageStateCtx.state
                        closeRenameModal = closeDialog
                        setIsRenaming = setIsDialogBusy
                        setSelection = fileStateCtx.setSelection
                        refreshGitStatus = gitStateCtx.refresh
                        reloadPreviewByPath = reloadPreviewByPath
                        confirmLeaveFor = confirmLeaveFor
                        renamePath = Api.ipcArcVaultApi.renamePath
                        enqueueError = errorModal.enqueue
                    }
                    newName

        let arcCreateModal =
            CreateArcFileModal.Main(
                isOpen = activeCreateKind.IsSome,
                kind = (activeCreateKind |> Option.defaultValue ArcFilesDiscriminate.Study),
                close = closeDialog,
                submit = createArcEntry,
                isCreating = isDialogBusy
            )

        let activeFileSystemCreateKind =
            activeFileSystemCreateDraft
            |> Option.map _.Kind
            |> Option.defaultValue FileSystemItemKind.File

        let fileSystemCreateModal =
            CreateFileSystemItemModal.Main(
                isOpen = activeFileSystemCreateDraft.IsSome,
                kind = activeFileSystemCreateKind,
                parentName = (activeFileSystemCreateDraft |> Option.map _.Parent.Name),
                close = closeDialog,
                submit = createFileSystemItem,
                isCreating = isDialogBusy
            )

        let deleteConfirmModal =
            FileTreeDeleteModal.Main(
                isOpen = activeDeleteItem.IsSome,
                itemName = (activeDeleteItem |> Option.map _.Name),
                close = closeDialog,
                submit = confirmDeleteItem,
                isDeleting = isDialogBusy
            )

        let freeLfsModal =
            FileTreeFreeLfsModal.Main(
                isOpen = activeFreeLfsPath.IsSome,
                itemName =
                    (activeFreeLfsPath
                     |> Option.map (fun path -> path.Split([| '/'; '\\' |]) |> Array.last)),
                close = closeDialog,
                submit = confirmFreeLocalLfsCopy
            )

        let freeLfsFolderModal =
            FileTreeFreeLfsModal.Main(
                isOpen = activeFreeLfsFolderPath.IsSome,
                itemName = (activeFreeLfsFolderPath |> Option.map PathHelpers.getFileName),
                ?fileCount =
                    (activeFreeLfsFolderPath
                     |> Option.map (fun path -> (getFolderLargeObjects path).HasLocalCopy.Length)),
                close = closeDialog,
                submit = confirmFreeLfsFolder
            )

        let createNoteModal =
            CreateNoteModal.Main(
                isOpen = activeNoteLocation.IsSome,
                location = (activeNoteLocation |> Option.defaultValue NoteCreation.NoteLocation.NotesFolder),
                date = noteDate,
                close = closeDialog,
                submit = createNote,
                isCreating = isDialogBusy
            )

        let renameModal =
            FileTreeRenameModal.Main(
                isOpen = activeRenameDraft.IsSome,
                draft = activeRenameDraft,
                close = closeDialog,
                submit = confirmRenameItem,
                isRenaming = isDialogBusy
            )

        match displayRoot with
        | Some rootItem ->
            let visibleItems = rootItem.Children |> Option.defaultValue []

            React.Fragment [
                Html.div [
                    prop.className "swt:w-full swt:h-full swt:min-h-0"
                    prop.children [
                        Arcitisa.Components.Page.FileExplorer.FileExplorer.FileExplorer(
                            initialItems = visibleItems,
                            onItemClick = openPreview,
                            onDirectoryExpansionChange = handleExpansionChange,
                            expandedIds = expansionCtx.expandedIds,
                            onExpandedIdsChange = expansionCtx.setExpandedIds,
                            onContextMenu = createContextMenuItems,
                            getItemIconClass = getItemIconClass,
                            canCreateItem = canCreateFromItem,
                            onCreateItem = createFromItem,
                            getItemActions = itemActions,
                            getItemStatusAction = getItemStatusAction,
                            canDeleteItem = canDeleteItem,
                            onDeleteItem = requestDeleteItem,
                            selectedItemId = fileStateCtx.state.Selection.TreePath,
                            // Keeps the explorer controlled while nothing is selected, so closing a file or a page
                            // clears the selection.
                            selectionControlled = true,
                            includeDefaultContextMenuItems = false,
                            delegateHorizontalScrollToParent = true,
                            truncateOverflowingItemNames = true,
                            ?revealRequest = expansionCtx.focusRequest,
                            onRevealDone = expansionCtx.completeFocusRequest
                        )
                    ]
                ]
                rootContextMenu rootItem
                arcCreateModal
                fileSystemCreateModal
                renameModal
                createNoteModal
                deleteConfirmModal
                freeLfsModal
                freeLfsFolderModal
            ]
        | None ->
            React.Fragment [
                FileTree.EmptyFileTreePlaceholder()
                arcCreateModal
                fileSystemCreateModal
                renameModal
                createNoteModal
                deleteConfirmModal
                freeLfsModal
                freeLfsFolderModal
            ]
