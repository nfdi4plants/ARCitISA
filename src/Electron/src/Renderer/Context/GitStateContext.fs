module Renderer.Context.GitStateContext

open Browser.Dom
open Fable.Core
open Feliz
open Feliz.UseElmish

open Renderer.Types
open Arcitisa.Components.Page.GitSidebarTypes
open Arcitisa.Components.Primitive.ErrorModal.Context
open Arcitisa.Components.Primitive.ErrorModal.Types
open Arcitisa.Electron.Shared.IPCTypes
open Arcitisa.Electron.Shared.IPCTypes.MainToRendererIpc
open Arcitisa.Electron.Shared.VersionControlTypes

open Renderer.Context.GitWorkflow

type GitStateController = {
    state: GitState
    refresh: unit -> unit
    sidebarVisibilityChanged: bool -> unit
    uploadRightAwayChanged: bool -> unit
    initRepository: unit -> unit
    fetch: unit -> unit
    push: unit -> unit
    cancelOperation: unit -> unit
    updateFromOnline: unit -> unit
    primarySaveSelection: GitSidebarCommitSelectionRequest -> unit
    primarySaveAll: string -> unit
    cloneRepository: CloneWorkspaceRequestDto -> JS.Promise<Result<string, string>>
    commitSelection: GitSidebarCommitSelectionRequest -> unit
    commitAll: string -> unit
    discardSelection: string[] -> unit
    confirmPendingRemoteAction: unit -> unit
    cancelPendingRemoteAction: unit -> unit
    submitPublishRename: GitSidebarPublishSubmit -> unit
    cancelPublishRename: unit -> unit
    saveLfsAutoTrackThreshold: int -> unit
    saveDiffIndexingLimit: int -> unit
    saveDownloadLargeFiles: bool -> unit
    createBranch: GitSidebarCreateBranchRequest -> unit
    switchBranch: string -> unit
    switchDataHub: DataHubSwitchRequestDto -> unit
    selectChange: GitSidebarChange -> DiffComparisonDto -> JS.Promise<Result<unit, string>>
    confirmMergeResolution: GitMergeResolutionRequest -> unit
    abandonMerge: unit -> unit
    pruneLfsCache: unit -> unit
    dedupLfsStorage: unit -> unit
    loadMoreHistory: unit -> unit
    /// The files of one commit against its first parent.
    loadRevisionChanges: string -> JS.Promise<Result<GitSidebarChange[], string>>
    /// Requests of the open diff page.
    sendDiffMsg: GitDiffMsg -> unit
}

module private Helper =

    /// The conflict page captures the handle and workspace token used to validate its resolution request.
    let loadConflictPage
        (conflict: ConflictSessionSummaryDto)
        (workspaceVersion: string)
        (requestedPath: string)
        : JS.Promise<Result<PageState, string>> =
        promise { return conflictPageFor conflict workspaceVersion requestedPath }

    let dependencies
        (reportError: GitErrorNotification -> unit)
        (hasUsableAccount: unit -> bool)
        (updatePageState: (PageState option -> PageState option) -> unit)
        : GitDependencies =
        {
            getSessionInfo = Api.ipcVersionControlApi.getSessionInfo
            getStatus = Api.ipcVersionControlApi.getStatus
            listRefs = Api.ipcVersionControlApi.listRefs
            getRepositoryWebUrl = Api.ipcVersionControlApi.getRepositoryWebUrl
            listRevisions = Api.ipcVersionControlApi.listRevisions
            getRevisionChanges = Api.ipcVersionControlApi.getRevisionChanges
            getStoragePolicySettings = Api.ipcVersionControlApi.getStoragePolicySettings
            setStoragePolicySettings = Api.ipcVersionControlApi.setStoragePolicySettings
            getUploadRightAway = Api.ipcVersionControlApi.getUploadRightAway
            setUploadRightAway = Api.ipcVersionControlApi.setUploadRightAway
            loadConflictPage = loadConflictPage
            updatePageState = updatePageState
            initializeWorkspace = Api.ipcVersionControlApi.initializeWorkspace
            bindWorkspace = Api.ipcVersionControlApi.bindWorkspace
            switchDataHub = Api.ipcVersionControlApi.switchDataHub
            createRemoteProject = Api.ipcGitLabApi.createProject
            loadPublishOwners = Api.ipcGitLabApi.loadPublishOwners
            renameOpenArcRoot =
                fun newName -> promise {
                    let! result = Api.ipcArcVaultApi.renameOpenArcRoot newName
                    return result |> Result.mapError _.Message
                }
            checkDependencies = Api.ipcVersionControlApi.checkDependencies
            installDependency = Api.ipcVersionControlApi.installDependency
            refreshSynchronization = Api.ipcVersionControlApi.refreshSynchronization
            synchronize = Api.ipcVersionControlApi.synchronize
            cancelOperation = Api.ipcVersionControlApi.cancelOperation
            cloneWorkspace = Api.ipcVersionControlApi.cloneWorkspace
            createRef = Api.ipcVersionControlApi.createRef
            preflightSwitchRef = Api.ipcVersionControlApi.preflightSwitchRef
            switchRef = Api.ipcVersionControlApi.switchRef
            createRevision = Api.ipcVersionControlApi.createRevision
            restorePaths = Api.ipcVersionControlApi.restorePaths
            resolveConflict = Api.ipcVersionControlApi.resolveConflict
            finalizeConflict = Api.ipcVersionControlApi.finalizeConflict
            cancelConflict = Api.ipcVersionControlApi.cancelConflict
            listObjects = Api.ipcVersionControlApi.listObjects
            materializeObjects = Api.ipcVersionControlApi.materializeObjects
            pruneStorage = Api.ipcVersionControlApi.pruneStorage
            deduplicateStorage = Api.ipcVersionControlApi.deduplicateStorage
            canDeduplicateStorage = Api.ipcVersionControlApi.canDeduplicateStorage
            clearStaleLock = Api.ipcVersionControlApi.clearStaleLock
            textDiff = {
                openTextDiff = Api.ipcVersionControlApi.openTextDiff
                readTextDiffPage = Api.ipcVersionControlApi.readTextDiffPage
                replayTextDiffPage = Api.ipcVersionControlApi.replayTextDiffPage
                expandTextDiff = Api.ipcVersionControlApi.expandTextDiff
                readTextDiffLine = Api.ipcVersionControlApi.readTextDiffLine
                closeTextDiff = Api.ipcVersionControlApi.closeTextDiff
            }
            hasUsableAccount = hasUsableAccount
            delay = fun milliseconds -> Promise.sleep milliseconds
            newOperationId = fun () -> System.Guid.NewGuid().ToString()
            confirmLfsPrune = fun message -> window.confirm message
            confirmInstall = fun message -> window.confirm message
            reportError = reportError
        }

let GitStateCtx =
    React.createContext<GitStateController> (
        {
            state = GitState.Empty
            refresh = fun () -> ()
            sidebarVisibilityChanged = fun _ -> ()
            uploadRightAwayChanged = fun _ -> ()
            initRepository = fun () -> ()
            fetch = fun () -> ()
            push = fun () -> ()
            cancelOperation = fun () -> ()
            updateFromOnline = fun () -> ()
            primarySaveSelection = fun _ -> ()
            primarySaveAll = fun _ -> ()
            cloneRepository = fun _ -> promise { return Ok "" }
            commitSelection = fun _ -> ()
            commitAll = fun _ -> ()
            discardSelection = fun _ -> ()
            confirmPendingRemoteAction = fun () -> ()
            cancelPendingRemoteAction = fun () -> ()
            submitPublishRename = fun _ -> ()
            cancelPublishRename = fun () -> ()
            saveLfsAutoTrackThreshold = fun _ -> ()
            saveDiffIndexingLimit = fun _ -> ()
            saveDownloadLargeFiles = fun _ -> ()
            createBranch = fun _ -> ()
            switchBranch = fun _ -> ()
            switchDataHub = fun _ -> ()
            selectChange = fun _ _ -> promise { return Ok() }
            confirmMergeResolution = fun _ -> ()
            abandonMerge = fun () -> ()
            pruneLfsCache = fun () -> ()
            dedupLfsStorage = fun () -> ()
            loadMoreHistory = fun () -> ()
            loadRevisionChanges = fun _ -> promise { return Ok [||] }
            sendDiffMsg = fun _ -> ()
        }
    )

[<Hook>]
let useGitStateCtx () = React.useContext GitStateCtx

[<ReactComponent>]
let GitStateCtxProvider (children: ReactElement) =

    let appStateCtx = Renderer.Context.AppStateContext.useAppStateCtx ()
    let pageStateCtx = Renderer.Context.PageStateContext.usePageStateCtx ()
    let updatePageStateRef = React.useRef ignore
    updatePageStateRef.current <- Renderer.Context.PageStateContext.usePageStateUpdateCtx ()
    let authStateCtx = Renderer.Context.AuthStateContext.useAuthStateCtx ()
    let usableAccountRef = React.useRef false
    usableAccountRef.current <- authStateCtx.UsableActiveUser().IsSome
    let errorModalCtx = useErrorModalCtx ()
    let errorModalCtxRef = React.useRef errorModalCtx
    errorModalCtxRef.current <- errorModalCtx

    let reportGitError =
        React.useCallback (
            (fun (notification: GitErrorNotification) ->
                errorModalCtxRef.current.enqueue (
                    ErrorModalRequest.create (
                        notification.Message,
                        title = notification.Title,
                        ?details = OperationLog.tryDetails notification.Log
                    )
                )
            ),
            [||]
        )

    let dependencies =
        React.useMemo (
            (fun _ ->
                Helper.dependencies
                    reportGitError
                    (fun () -> usableAccountRef.current)
                    (fun update -> updatePageStateRef.current update)
            ),
            [||]
        )

    let gitState, dispatch =
        React.useElmish ((fun () -> init ()), update dependencies pageStateCtx.setState, subscribe, [||])

    // The workflow seeds the git values of a state without a session from the user defaults.
    let userDefaults =
        Renderer.MainSyncedState.useMainSyncedState {
            initial = None
            load =
                fun () -> promise {
                    let! defaults = Api.ipcUserDefaultsApi.getUserDefaults ()
                    return Some defaults
                }
            subscribe =
                fun update ->
                    Renderer.IpcReceiver.subscribeProxyReceiver<IUserDefaultsRendererApi> {
                        userDefaultsChanged = Some >> update
                    }
            // The built-in values stay in place. Only the settings page reports the failed load, and only
            // once the user opens it.
            onError = fun error -> console.warn ("Could not load the user defaults: " + error.Message)
            dependencies = [||]
        }

    React.useEffect (
        (fun () ->
            userDefaults.state
            |> Option.iter (fun defaults -> dispatch (UserDefaultsLoaded defaults.Effective))
        ),
        [| box userDefaults.state |]
    )

    let refresh () = dispatch RefreshRequested

    let sidebarVisibilityChanged isVisible =
        dispatch (SidebarVisibilityChanged isVisible)

    let uploadRightAwayChanged (value: bool) = dispatch (UploadRightAwayChanged value)

    let initRepository () = dispatch InitRepositoryRequested

    let fetch () = dispatch FetchRequested

    let push () = dispatch PushRequested

    let cancelOperation () =
        dispatch CancelCurrentOperationRequested

    let updateFromOnline () = dispatch UpdateFromOnlineRequested

    let primarySaveSelection (request: GitSidebarCommitSelectionRequest) =
        dispatch (PrimarySaveSelectionRequested request)

    let primarySaveAll (message: string) =
        dispatch (PrimarySaveAllRequested message)

    let cloneRepository (request: CloneWorkspaceRequestDto) =
        Promise.create (fun resolve _reject -> dispatch (CloneRequested(request, resolve)))

    let commitSelection (request: GitSidebarCommitSelectionRequest) =
        dispatch (CommitSelectionRequested request)

    let commitAll (message: string) = dispatch (CommitAllRequested message)

    let discardSelection (paths: string[]) =
        dispatch (DiscardSelectionRequested paths)

    let confirmPendingRemoteAction () =
        dispatch ConfirmPendingRemoteActionRequested

    let cancelPendingRemoteAction () =
        dispatch CancelPendingRemoteActionRequested

    let submitPublishRename (submit: GitSidebarPublishSubmit) =
        dispatch (SubmitPublishRenameRequested submit)

    let cancelPublishRename () = dispatch CancelPublishRenameRequested

    let saveLfsAutoTrackThreshold (thresholdMb: int) =
        dispatch (SaveLfsAutoTrackThresholdRequested thresholdMb)

    let saveDiffIndexingLimit (limitMb: int) =
        dispatch (SaveDiffIndexingLimitRequested limitMb)

    let saveDownloadLargeFiles (downloadLargeFiles: bool) =
        dispatch (SaveDownloadLargeFilesRequested downloadLargeFiles)

    let createBranchFrom (request: GitSidebarCreateBranchRequest) =
        dispatch (CreateBranchRequested request)

    let switchBranchTo (branchName: string) =
        dispatch (SwitchBranchRequested branchName)

    let selectChange (change: GitSidebarChange) (comparison: DiffComparisonDto) =
        Promise.create (fun resolve _reject -> dispatch (SelectChangeRequested(change, comparison, resolve)))

    let confirmMergeResolutionAction (request: GitMergeResolutionRequest) =
        dispatch (ConfirmMergeResolutionRequested request)

    let abandonMerge () = dispatch (WriteRequested AbandonMerge)

    let pruneLfsCache () = dispatch PruneLfsCacheRequested

    let dedupLfsStorage () = dispatch DedupLfsStorageRequested

    let loadMoreHistory () = dispatch HistoryLoadMoreRequested

    let loadRevisionChanges (revision: string) =
        loadRevisionChangesAsync dependencies revision

    React.useEffect ((fun () -> dispatch (ArcPathChanged appStateCtx)), [| box appStateCtx |])

    // Other parts of the app replace the page directly, so the workflow learns here that the
    // user left the diff page and closes its handle.
    React.useEffect (
        (fun () -> dispatch (DiffPageMsg(GitDiffMsg.PageStateObserved pageStateCtx.state))),
        [| box pageStateCtx.state |]
    )

    let sendDiffMsg (msg: GitDiffMsg) = dispatch (DiffPageMsg msg)

    let gitStateController: GitStateController =
        React.useMemo (
            (fun _ -> {
                state = gitState
                refresh = refresh
                sidebarVisibilityChanged = sidebarVisibilityChanged
                uploadRightAwayChanged = uploadRightAwayChanged
                initRepository = initRepository
                fetch = fetch
                push = push
                cancelOperation = cancelOperation
                updateFromOnline = updateFromOnline
                primarySaveSelection = primarySaveSelection
                primarySaveAll = primarySaveAll
                cloneRepository = cloneRepository
                commitSelection = commitSelection
                commitAll = commitAll
                discardSelection = discardSelection
                confirmPendingRemoteAction = confirmPendingRemoteAction
                cancelPendingRemoteAction = cancelPendingRemoteAction
                submitPublishRename = submitPublishRename
                cancelPublishRename = cancelPublishRename
                saveLfsAutoTrackThreshold = saveLfsAutoTrackThreshold
                saveDiffIndexingLimit = saveDiffIndexingLimit
                saveDownloadLargeFiles = saveDownloadLargeFiles
                createBranch = createBranchFrom
                switchBranch = switchBranchTo
                switchDataHub = SwitchDataHub >> WriteRequested >> dispatch
                selectChange = selectChange
                confirmMergeResolution = confirmMergeResolutionAction
                abandonMerge = abandonMerge
                pruneLfsCache = pruneLfsCache
                dedupLfsStorage = dedupLfsStorage
                loadMoreHistory = loadMoreHistory
                loadRevisionChanges = loadRevisionChanges
                sendDiffMsg = sendDiffMsg
            }),
            [| box gitState |]
        )

    GitStateCtx.Provider(gitStateController, children)
