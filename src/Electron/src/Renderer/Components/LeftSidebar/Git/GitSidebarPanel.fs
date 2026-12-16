module Renderer.Components.LeftSidebar.Git.GitSidebarPanel

open Browser.Dom
open Feliz
open Renderer.Components.Helper.ArcVaultHelper
open Arcitisa.Electron.Shared.VersionControlTypes
open Arcitisa.Components.Primitive.ErrorModal.Context

/// The version control provider answers once per opened ARC whether deduplication can work. On a no, the sidebar disables the button and its tooltip says why.
let private lfsDedupUnavailableReason (canDeduplicate: bool option) =
    match canDeduplicate with
    | Some false ->
        Some
            "Not available for this ARC: deduplication needs copy-on-write file copies, which the file system of the ARC's folder does not support."
    | _ -> None

/// Remote transfer operations run cancellable git processes, so the cancel button is offered for all of them.
let private isCancellableBusyOperation (busyOperation: Renderer.Context.GitWorkflow.GitBusyOperation) =
    match busyOperation with
    | Renderer.Context.GitWorkflow.GitBusyOperation.FetchingFromRemote
    | Renderer.Context.GitWorkflow.GitBusyOperation.PullingFromRemote
    | Renderer.Context.GitWorkflow.GitBusyOperation.PushingToRemote
    | Renderer.Context.GitWorkflow.GitBusyOperation.CloningRepository _ -> true
    | Renderer.Context.GitWorkflow.GitBusyOperation.SwitchingDataHub -> true
    | _ -> false

/// One background item per running file tree action. The label names the kind and the folder or file. The detail
/// and the percent come from the progress that the action reported, the same text as on the file tree row. The
/// log is the output that the action sent, taken from the logs by operation id.
let backgroundActivityItems
    (actions: Renderer.Context.LfsActivityContext.LfsRunningAction[])
    (logs: Renderer.Context.LfsActivityContext.LfsRunningLogs)
    : Arcitisa.Components.Page.GitSidebarTypes.GitSidebarBackgroundActivity[] =
    actions
    |> Array.map (fun action ->
        let item: Arcitisa.Components.Page.GitSidebarTypes.GitSidebarBackgroundActivity = {
            Label = Renderer.Context.LfsActivityContext.LfsRunningAction.label action
            Detail = Renderer.Context.LfsActivityContext.LfsRunningAction.progressText action
            ProgressPercent = Renderer.Context.LfsActivityContext.LfsRunningAction.progressPercent action
            Log =
                logs
                |> Map.tryFind action.OperationId
                |> Option.bind Renderer.Context.OperationLog.toSidebarLog
        }

        item
    )

/// The writes that take the mutation lock of the library, so they wait for a file tree action that holds it: the
/// commit of a Save, Download Changes, Upload Changes, the discard, the restore of interrupted files, the creation
/// and the switch of a branch, the steps of a merge resolution and the "Download now" retry. The other busy
/// operations do not take the lock: refresh, fetch, clone, the initialization and the rename of the repository, the
/// LFS settings, the cache maintenance, the dependency install and the lock removal.
let private waitsForFileTreeActions (busyOperation: Renderer.Context.GitWorkflow.GitBusyOperation) =
    match busyOperation with
    | Renderer.Context.GitWorkflow.GitBusyOperation.CommittingSelectedChanges
    | Renderer.Context.GitWorkflow.GitBusyOperation.CommittingAllChanges
    | Renderer.Context.GitWorkflow.GitBusyOperation.PullingFromRemote
    | Renderer.Context.GitWorkflow.GitBusyOperation.PushingToRemote
    | Renderer.Context.GitWorkflow.GitBusyOperation.DiscardingSelectedChanges
    | Renderer.Context.GitWorkflow.GitBusyOperation.RestoringInterruptedPaths
    | Renderer.Context.GitWorkflow.GitBusyOperation.CreatingBranch
    | Renderer.Context.GitWorkflow.GitBusyOperation.SwitchingBranch
    | Renderer.Context.GitWorkflow.GitBusyOperation.ConfirmingMergeResolution _
    | Renderer.Context.GitWorkflow.GitBusyOperation.FinalizingMerge
    | Renderer.Context.GitWorkflow.GitBusyOperation.AbandoningMerge
    | Renderer.Context.GitWorkflow.GitBusyOperation.RetryingMaterialization -> true
    | _ -> false

/// The headline of a busy sidebar operation that waits for a file tree action. It names the first action that
/// started before the operation did, because only such an action can hold the mutation lock of the library. The
/// headline covers the wait before the first report of the operation. A Save that has reported its commit and then
/// waits for an action that started later shows its own headline, and the background notice still names that
/// action. Without an earlier action the headline stays unset.
let waitingHeadline
    (busyOperation: Renderer.Context.GitWorkflow.GitBusyOperation option)
    (operationReported: bool)
    (operationStartedAt: float option)
    (actions: Renderer.Context.LfsActivityContext.LfsRunningAction[])
    : string option =
    match busyOperation, operationStartedAt with
    | Some operation, Some startedAt when waitsForFileTreeActions operation && not operationReported ->
        actions
        |> Array.tryFind (fun action -> action.StartedAt < startedAt)
        |> Option.map (fun action ->
            let label = Renderer.Context.LfsActivityContext.LfsRunningAction.label action
            $"Waits for {label.Substring(0, 1).ToLowerInvariant()}{label.Substring 1} to finish"
        )
    | _ -> None

[<ReactComponent>]
let Main () =

    let gitStateCtx = Renderer.Context.GitStateContext.useGitStateCtx ()

    let leftSidebarCtx =
        Arcitisa.Components.Composite.Layout.LeftSidebarContext.useLeftSidebarCtx ()

    let authState = Renderer.Context.AuthStateContext.useAuthStateCtx ()
    let pageStateCtx = Renderer.Context.PageStateContext.usePageStateCtx ()
    let runStatus = Renderer.Context.GitWorkflow.currentRunStatus gitStateCtx.state
    let errorCtx = useErrorModalCtx ()
    let appStateCtx = Renderer.Context.AppStateContext.useAppStateCtx ()

    let runningLfsActions =
        Renderer.Context.LfsActivityContext.useLfsRunningActionsCtx ()

    // Only the sidebar reads the logs, so a batch of output renders this panel and leaves the file tree alone.
    let runningLfsLogs = Renderer.Context.LfsActivityContext.useLfsRunningLogsCtx ()

    let backgroundActivities =
        React.useMemo (
            (fun () -> backgroundActivityItems runningLfsActions runningLfsLogs),
            [| box runningLfsActions; box runningLfsLogs |]
        )

    // The log changes with every batch of output. A sidebar render for something else keeps the mapped lines.
    let operationLog =
        React.useMemo (
            (fun () -> Renderer.Context.OperationLog.toSidebarLog gitStateCtx.state.CurrentLog),
            [| box gitStateCtx.state.CurrentLog |]
        )

    let lastLog = Renderer.Context.LastGitLog.useLastGitLog ()

    // The dialog resets its name and owner state when the prompt object changes. The model keeps
    // the same prompt object between unrelated updates, so a re-render of the panel keeps them.
    let publishRenamePrompt =
        React.useMemo (
            (fun () ->
                gitStateCtx.state.PendingPublishRename
                |> Option.map (fun prompt ->
                    let mapped: Arcitisa.Components.Page.GitSidebarTypes.GitSidebarPublishRenamePrompt = {
                        CurrentName = prompt.CurrentName
                        Message = prompt.Message
                        Owners =
                            prompt.Owners
                            |> Array.map (fun owner -> {
                                NamespaceId = owner.NamespaceId
                                Label = owner.Label
                                DisabledReason = owner.DisabledReason
                            })
                        SelectedNamespaceId = prompt.SelectedNamespaceId
                    }

                    mapped
                )
            ),
            [| box gitStateCtx.state.PendingPublishRename |]
        )

    // The callbacks only dispatch or call the main process, so the section keeps its object until the history state changes.
    let history =
        React.useMemo (
            (fun () ->
                gitStateCtx.state.History
                |> Option.map (fun history ->
                    let mapped: Arcitisa.Components.Page.GitSidebarTypes.GitSidebarHistory = {
                        Commits = history.Commits
                        HasMore = history.NextCursor.IsSome
                        IsLoadingMore = history.NextRequest.IsSome
                        LoadError = history.LoadError
                        OnLoadMore = gitStateCtx.loadMoreHistory
                        OnLoadCommitChanges = gitStateCtx.loadRevisionChanges
                        OnSelectCommitChange =
                            fun request ->
                                gitStateCtx.selectChange request.Change (DiffComparisonDto.Revision request.CommitId)
                    }

                    mapped
                )
            ),
            [| box gitStateCtx.state.History |]
        )

    React.useEffect ((fun () -> fun () -> gitStateCtx.sidebarVisibilityChanged false), [||])

    React.useEffect (
        (fun () -> gitStateCtx.sidebarVisibilityChanged leftSidebarCtx.state),
        [| box leftSidebarCtx.state |]
    )

    let onOpenArcError =
        createErrorModalCallback errorCtx.enqueue "Error opening ARC" appStateCtx

    let remoteActionsEnabled = authState.UsableActiveUser().IsSome

    let remoteActionsWarning =
        if remoteActionsEnabled then
            None
        else
            Some "Sign in to a DataHUB account to use fetch, pull, push, update, and remote bootstrap."

    let dataHubSwitchAction =
        match gitStateCtx.state.Services, gitStateCtx.state.OriginRemoteRepositoryWebUrl with
        | Some services, Some sourceUrl when services.DataHubSwitch && not (System.String.IsNullOrWhiteSpace sourceUrl) ->
            Some(
                Renderer.Components.LeftSidebar.Git.DataHubSwitch.Main(
                    accounts = authState.StoredAccounts,
                    isBusy = (gitStateCtx.state.BusyOperation.IsSome || runningLfsActions.Length > 0),
                    onSwitch = gitStateCtx.switchDataHub
                )
            )
        | _ -> None

    let openArc =
        fun _ ->
            Renderer.Components.Helper.ArcVaultHelper.openArc onOpenArcError
            |> Promise.start

    match gitStateCtx.state.CurrentArcPath with
    | None ->
        Renderer.Components.LeftSidebar.Git.GitSidebarEmptyState.Main(
            title = "Open an ARC to use Git features",
            description = "Version control becomes available after you open or download an ARC.",
            iconClassName = "swt:fluent--folder-open-24-regular",
            primaryAction = {
                Label = "Open ARC"
                IconClassName = "swt:fluent--folder-open-24-regular"
                Disabled = false
                OnClick = openArc
            },
            secondaryAction = {
                Label = "Download ARC"
                IconClassName = "swt:fluent--cloud-arrow-down-24-regular"
                Disabled = false
                OnClick = (fun () -> pageStateCtx.setState (Some Renderer.Types.PageState.DataHubBrowser))
            }
        )
    | Some _ when
        gitStateCtx.state.RepositoryAvailability = Renderer.Context.GitWorkflow.GitRepositoryAvailability.MissingRepository
        ->
        Renderer.Components.LeftSidebar.Git.GitSidebarEmptyState.Main(
            title = "Initialize Git for this ARC",
            description = "The selected ARC folder is not a Git repository yet.",
            iconClassName = "swt:fluent--branch-fork-24-regular",
            primaryAction = {
                Label =
                    if
                        gitStateCtx.state.BusyOperation = Some
                            Renderer.Context.GitWorkflow.GitBusyOperation.InitializingRepository
                    then
                        "Initializing..."
                    else
                        "Initialize Repository"
                IconClassName = "swt:fluent--branch-fork-24-regular"
                Disabled = gitStateCtx.state.BusyOperation.IsSome
                OnClick = fun () -> gitStateCtx.initRepository ()
            }
        )
    | Some _ ->
        let canCancelOperation =
            gitStateCtx.state.BusyOperation |> Option.exists isCancellableBusyOperation

        Arcitisa.Components.Page.GitSidebar.Main(
            status = gitStateCtx.state.Status,
            changedFiles = gitStateCtx.state.ChangedFiles,
            branchOptions = gitStateCtx.state.BranchOptions,
            ?runStatus = runStatus,
            backgroundActivities = backgroundActivities,
            operationSteps = gitStateCtx.state.CurrentSteps,
            ?operationLog = operationLog,
            ?lastLog = lastLog,
            ?lfsDedupUnavailableReason = lfsDedupUnavailableReason gitStateCtx.state.CanDeduplicateStorage,
            ?busyHeadlineOverride =
                waitingHeadline
                    gitStateCtx.state.BusyOperation
                    gitStateCtx.state.OperationReported
                    gitStateCtx.state.OperationStartedAt
                    runningLfsActions,
            ?hasRemote = Some(Renderer.Context.GitWorkflow.hasRemote gitStateCtx.state),
            ?selectedFile = gitStateCtx.state.SelectedChangePath,
            ?errorNotice = gitStateCtx.state.ErrorNotice,
            ?warningNotice = gitStateCtx.state.WarningNotice,
            ?pendingConfirmation = gitStateCtx.state.PendingConfirmation,
            ?publishRenamePrompt = publishRenamePrompt,
            callbacks = {
                OnRefresh = gitStateCtx.refresh
                OnFetch = gitStateCtx.fetch
                OnPush = gitStateCtx.push
                OnUpdateFromOnline = gitStateCtx.updateFromOnline
                OnPrimarySaveSelection = gitStateCtx.primarySaveSelection
                OnPrimarySaveAll = gitStateCtx.primarySaveAll
                OnCommitSelection = gitStateCtx.commitSelection
                OnCommitAll = gitStateCtx.commitAll
                OnDiscardSelection =
                    fun paths ->
                        let conflictedPaths =
                            gitStateCtx.state.ChangedFiles
                            |> Array.filter (fun change ->
                                change.Kind = Arcitisa.Components.Page.GitSidebarTypes.GitSidebarChangeKind.Conflicted
                            )
                            |> Array.map _.Path
                            |> Set.ofArray

                        let discardablePaths =
                            paths |> Array.filter (fun path -> not (Set.contains path conflictedPaths))

                        if discardablePaths.Length > 0 then
                            gitStateCtx.discardSelection discardablePaths
                OnConfirmPendingRemoteAction = gitStateCtx.confirmPendingRemoteAction
                OnCancelPendingRemoteAction = gitStateCtx.cancelPendingRemoteAction
                OnSaveDownloadLargeFiles = gitStateCtx.saveDownloadLargeFiles
                OnSaveLfsAutoTrackThreshold = gitStateCtx.saveLfsAutoTrackThreshold
                OnSaveDiffIndexingLimit = gitStateCtx.saveDiffIndexingLimit
                OnCreateBranch = gitStateCtx.createBranch
                OnSwitchBranch = gitStateCtx.switchBranch
                OnSelectChange = fun change -> gitStateCtx.selectChange change DiffComparisonDto.WorkingFile
                OnPruneLfsCache = gitStateCtx.pruneLfsCache
                OnDedupLfsStorage = gitStateCtx.dedupLfsStorage
                OnCancelOperation = gitStateCtx.cancelOperation
            },
            downloadLargeFiles = gitStateCtx.state.DownloadLargeFiles,
            lfsAutoTrackThresholdMb = gitStateCtx.state.LfsAutoTrackThresholdMb,
            diffIndexingLimitMb = gitStateCtx.state.DiffIndexingLimitMb,
            uploadRightAway = gitStateCtx.state.UploadRightAway,
            onUploadRightAwayChange = gitStateCtx.uploadRightAwayChanged,
            remoteActionsEnabled = remoteActionsEnabled,
            canCancelOperation = canCancelOperation,
            ?remoteRepositoryWebUrl = gitStateCtx.state.OriginRemoteRepositoryWebUrl,
            onSubmitPublishRename = gitStateCtx.submitPublishRename,
            onCancelPublishRename = gitStateCtx.cancelPublishRename,
            onOpenRemoteRepository = (fun repositoryWebUrl -> window.``open`` (repositoryWebUrl, "_blank") |> ignore),
            ?remoteActionsWarning = remoteActionsWarning,
            ?history = history,
            ?additionalAdvancedAction = dataHubSwitchAction
        )
