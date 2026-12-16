/// Publishes the committed history of the checked-out branch to a new private project.
/// Only the provider changes the local binding. Neither project is ever deleted.
module Main.VersionControl.DataHubSwitch

open System
open Fable.Core
open Arcitisa.Components.Api.GitLabApi
open Arcitisa.Components.Composite.Authentication.Types
open Arcitisa.Electron.Shared.VersionControlTypes
open Main.VersionControl.WorkspaceSessionHost
open VersionControlService.Abstractions

type Dependencies = {
    Accounts: unit -> AuthStateDto
    AccountWithToken: string -> (AuthUserDto * string) option
    CreateProject: string -> string -> CreateProjectRequest -> Async<Result<string * string, CreateProjectError>>
    VerifyTarget: string -> string -> string -> OperationContext -> Async<Result<unit, OperationFailure>>
}

let production = {
    Accounts = Main.Auth.AuthService.peekState
    AccountWithToken = Main.Auth.AuthService.tryGetAccountWithToken
    CreateProject =
        fun baseUrl token request -> async {
            let! result =
                GitLabApi.CreateProject(baseUrl, token, request, isPrivate = true)
                |> Async.AwaitPromise

            return result |> Result.map (fun project -> project.http_url_to_repo, project.web_url)
        }
    VerifyTarget = ProviderComposition.verifyDataHubTarget
}

let private onHub (user: AuthUserDto) (url: string) =
    url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
    && url.StartsWith(user.TargetDataHub.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)
    && not (url.Contains '?' || url.Contains '#')
    && RepositoryLocation.withoutUserInfo url = url

let private sourceAccounts (accounts: AuthStateDto) (location: RepositoryLocation) =
    let active = accounts.ActiveUser() |> Option.map _.LocalArcitisaAccountId

    accounts.StoredAccounts
    |> Array.filter (fun account ->
        account.TokenStatus <> TokenStatus.Invalid
        && onHub account.User location.ProviderLocation
    )
    |> Array.map _.User.LocalArcitisaAccountId
    |> Array.sortBy (fun id -> Some id <> location.ConnectionProfileId, Some id <> active)

let private unsupported () =
    Failed(
        OperationFailure.create
            Unsupported
            VersionControlCodes.ServiceUnavailable
            "This workspace cannot switch DataHUBs."
    )

let private stalePreview () =
    OperationFailure.create
        Validation
        "datahub_preview_stale"
        "The ARC or its remote changed. Preview the switch again."

let private canceled () =
    OperationResult.canceled "The DataHUB switch was canceled."

let private status (hosted: HostedSession) repository context =
    ProviderComposition.callFunction
        hosted.Provider.Functions.GetStatus
        "repository status"
        (fun get -> get repository context)

let private branchOf (status: RepositoryStatus) =
    match status.CurrentRef, status.Synchronization with
    | Some branch, Some sync when
        branch.Kind = LocalRef
        && sync.LocalRevision.IsSome
        && status.ActiveConflictSession.IsNone
        ->
        match sync.TargetRef with
        | None -> Some branch.Name
        | Some target when target.Kind = RemoteRef && target.Name = $"origin/{branch.Name}" -> Some branch.Name
        | _ -> None
    | _ -> None

let preview deps (hosted: HostedSession) context = async {
    let functions = hosted.Provider.Functions

    match hosted.Repository.Descriptor.Location with
    | _ when not (Mappings.serviceAvailability functions).DataHubSwitch -> return unsupported ()
    | None -> return OperationResult.validationFailed "datahub_origin_missing" "This ARC has no DataHUB remote."
    | Some location ->
        let accounts = sourceAccounts (deps.Accounts()) location

        if accounts.Length = 0 then
            return
                OperationResult.validationFailed
                    "datahub_source_account_missing"
                    "Sign in to the DataHUB that hosts this ARC and use its HTTPS URL."
        else
            match! status hosted hosted.Repository context with
            | Failed failure
            | PartiallySucceeded(_, failure) -> return Failed failure
            | Succeeded current ->
                match branchOf current.Value with
                | None ->
                    return
                        OperationResult.validationFailed
                            "datahub_branch_required"
                            "Check out a branch with commits, resolve any conflicts and make sure it tracks the same branch on origin or has no upstream."
                | Some branch ->
                    match! deps.VerifyTarget hosted.WorkspaceRoot branch location.ProviderLocation context with
                    | Error failure -> return Failed failure
                    | Ok() ->
                        let! estimate =
                            ProviderComposition.callFunction
                                functions.ObjectMaterialization.PreviewHistoryObjectDownload
                                "estimating the download"
                                (fun estimate -> estimate hosted.Repository context)

                        match estimate with
                        | Failed failure
                        | PartiallySucceeded(_, failure) -> return Failed failure
                        | Succeeded size ->
                            let url = location.ProviderLocation
                            let name = url.TrimEnd('/').Split('/') |> Array.last

                            return
                                OperationResult.unchanged None {
                                    SessionId = hosted.SessionId
                                    WorkspaceVersion = current.Value.RepositoryVersion
                                    SourceUrl = url
                                    SourceAccountIds = accounts
                                    BranchName = branch
                                    ProjectName =
                                        if name.EndsWith(".git") then
                                            name.Substring(0, name.Length - 4)
                                        else
                                            name
                                    MissingObjectCount = size.Value.MissingObjectCount
                                    MissingSizeBytes = size.Value.MissingSizeBytes
                                }
}

let private unexpected (error: exn) =
    OperationFailure.createRedacted ProviderError VersionControlCodes.UnexpectedException error.Message

let private close (hosted: HostedSession) repository = async {
    try
        do! hosted.Provider.Provider.Close repository
    with _ ->
        ()
}

let private bind (hosted: HostedSession) location context =
    ProviderComposition.callFunction
        hosted.Provider.Functions.Bind
        "binding a repository"
        (fun bind ->
            bind
                {
                    RepositoryRoot = hosted.WorkspaceRoot
                    Location = location
                }
                context
        )

/// Cancellation can arrive after Bind has changed origin. Recovery must run outside
/// that cancellation scope, including when Bind itself reported a failure.
let private restore (host: WorkspaceSessionHost) hosted source webUrl (failure: OperationFailure) = async {
    let! restored = async {
        try
            match! bind hosted source (OperationContext.detached "restore-datahub") with
            | Succeeded original ->
                do! close hosted original.Value
                return true
            | PartiallySucceeded(original, _) ->
                do! close hosted original.Value
                return false
            | Failed _ -> return false
        with _ ->
            return false
    }

    if not restored then
        do! host.CloseSession hosted.WorkspaceRoot

    let recovery =
        if restored then
            "The original remote is still selected."
        else
            "Could not restore the original remote. Check origin before synchronizing."
    // Recovery actions for a failed Publish would now run against the original project.
    let message =
        $"{failure.Message} {recovery} Check the new project at {webUrl} before trying again."

    let category, code =
        if not restored then
            ProviderError, "datahub_restore_failed"
        elif failure.Category = Canceled then
            Canceled, "operation_canceled"
        else
            ProviderError, "datahub_publish_failed"

    return
        Failed {
            OperationFailure.create category code message with
                StateChanged = true
                Details = Array.append [| failure.Code |] failure.Details
        }
}

let private publish
    deps
    (hosted: HostedSession)
    (confirmed: DataHubSwitchPreviewDto)
    (destination: RepositoryLocation)
    repository
    context
    =
    async {
        match! deps.VerifyTarget hosted.WorkspaceRoot confirmed.BranchName destination.ProviderLocation context with
        | Error failure -> return Failed failure
        | Ok() ->
            match! status hosted repository context with
            | Failed failure
            | PartiallySucceeded(_, failure) -> return Failed failure
            | Succeeded current when branchOf current.Value <> Some confirmed.BranchName ->
                return Failed(stalePreview ())
            | Succeeded _ ->
                let request = {
                    ExpectedRepositoryVersion = confirmed.WorkspaceVersion
                    ExpectedTargetRevision = None
                }

                return!
                    ProviderComposition.callFunction
                        hosted.Provider.Functions.Synchronization.Publish
                        "publishing"
                        (fun push -> push repository request context)
    }

let private switchOrigin deps (host: WorkspaceSessionHost) hosted confirmed source destination webUrl context = async {
    let! result = async {
        try
            match! bind hosted destination context with
            | Failed failure -> return Error failure
            | PartiallySucceeded(bound, failure) ->
                do! close hosted bound.Value
                return Error failure
            | Succeeded bound ->
                let! published = async {
                    try
                        return! publish deps hosted confirmed destination bound.Value context
                    with error ->
                        return Failed(unexpected error)
                }

                match published with
                | Succeeded outcome ->
                    let! reconciled =
                        ProviderComposition.reconcileDataHubRefs
                            hosted.Provider.Functions
                            bound.Value
                            confirmed.BranchName

                    do! host.AdoptBoundRepository(hosted, bound.Value)
                    let switched = withValue webUrl outcome

                    if reconciled then
                        return Ok switched
                    else
                        let warning: OperationWarning = {
                            Code = "datahub_tracking_refs"
                            Message =
                                "The switch succeeded, but the branch list may still show branches from the previous DataHUB. Prune origin's remote-tracking branches to refresh it."
                        }

                        return
                            Ok {
                                switched with
                                    Warnings = Array.append switched.Warnings [| warning |]
                            }
                | Failed failure
                | PartiallySucceeded(_, failure) ->
                    do! close hosted bound.Value
                    return Error failure
        with error ->
            return Error(unexpected error)
    }

    match result with
    | Ok outcome -> return Succeeded outcome
    | Error failure -> return! restore host hosted source webUrl failure
}

let internal projectCreationFailure error =
    let refused category code fallback details =
        // GitLab can reject fields other than the name, including project visibility.
        let message =
            match details with
            | Some reason when not (String.IsNullOrWhiteSpace reason) ->
                $"DataHUB could not create the project. {reason}"
            | _ -> fallback

        OperationFailure.createRedacted category code message

    match error with
    | CreateProjectError.NameRefused details ->
        refused Validation "datahub_name_refused" "DataHUB refused the project name. Choose a different name." details
    | CreateProjectError.NotAllowed details ->
        refused
            Authorization
            "datahub_project_forbidden"
            "This account cannot create a project under the selected owner."
            details
    | CreateProjectError.Failed error ->
        OperationFailure.createRedacted ProviderError "datahub_project_failed" error.GitLabErrorToString

let private createAndPublish
    deps
    host
    hosted
    (request: DataHubSwitchRequestDto)
    (source: RepositoryLocation)
    (context: OperationContext)
    =
    async {
        match deps.AccountWithToken request.DestinationAccountId with
        | None ->
            return
                OperationResult.validationFailed "datahub_account_missing" "Sign in to the destination DataHUB again."
        | Some(user, token) ->
            context.ReportProgress {
                PhaseCode = "create-project"
                Item = None
                Completed = None
                Total = None
                DisplayMessage = Some "Creating a private project"
            }

            let project = {
                Name = request.ProjectName.Trim()
                NamespaceId = request.NamespaceId
            }

            match! deps.CreateProject user.TargetDataHub token project with
            | Error error -> return Failed(projectCreationFailure error)
            | Ok(url, webUrl) when not (onHub user url && onHub user webUrl) || url = request.Preview.SourceUrl ->
                return
                    OperationResult.validationFailed
                        "datahub_invalid_project"
                        "DataHUB returned an unexpected project address. The original remote is unchanged."
            | Ok(_, webUrl) when context.Cancellation.IsCancellationRequested() ->
                return
                    Failed {
                        OperationFailure.create
                            Canceled
                            "operation_canceled"
                            $"The switch was canceled. The original remote is unchanged. The new project is at {webUrl}." with
                            StateChanged = true
                    }
            | Ok(url, webUrl) ->
                let destination = {
                    source with
                        ProviderLocation = url
                        DisplayName = Some project.Name
                        ConnectionProfileId = Some request.DestinationAccountId
                }

                return! switchOrigin deps host hosted request.Preview source destination webUrl context
    }

let private validateSource deps (hosted: HostedSession) (confirmed: DataHubSwitchPreviewDto) repository context = async {
    match! status hosted repository context with
    | Failed failure
    | PartiallySucceeded(_, failure) -> return Error failure
    | Succeeded current when
        current.Value.RepositoryVersion <> confirmed.WorkspaceVersion
        || branchOf current.Value <> Some confirmed.BranchName
        ->
        return Error(stalePreview ())
    | Succeeded _ -> return! deps.VerifyTarget hosted.WorkspaceRoot confirmed.BranchName confirmed.SourceUrl context
}

let private download deps hosted confirmed repository context = async {
    let validate () =
        validateSource deps hosted confirmed repository context

    match! validate () with
    | Error failure -> return Failed failure
    | Ok() ->
        let! downloaded =
            ProviderComposition.callFunction
                hosted.Provider.Functions.ObjectMaterialization.DownloadHistoryObjects
                "downloading large files"
                (fun get -> get repository context)

        // An external Git client or editor can change the ARC during the transfer.
        // Check again while we can still stop without creating a project.
        match downloaded with
        | Succeeded _ when not (context.Cancellation.IsCancellationRequested()) ->
            match! validate () with
            | Error failure -> return Failed failure
            | Ok() -> return downloaded
        | _ -> return downloaded
}

let run deps host (request: DataHubSwitchRequestDto) (hosted: HostedSession) (context: OperationContext) = async {
    let functions = hosted.Provider.Functions
    let confirmed = request.Preview

    if not (Mappings.serviceAvailability functions).DataHubSwitch then
        return unsupported ()
    elif
        confirmed.SessionId <> hosted.SessionId
        || (hosted.Repository.Descriptor.Location |> Option.map _.ProviderLocation)
           <> Some confirmed.SourceUrl
    then
        return Failed(stalePreview ())
    elif
        String.IsNullOrWhiteSpace request.ProjectName
        || request.SourceAccountId = request.DestinationAccountId
    then
        return
            OperationResult.validationFailed
                "datahub_invalid_request"
                "Choose a different account and enter a project name."
    elif context.Cancellation.IsCancellationRequested() then
        return canceled ()
    else
        match deps.AccountWithToken request.SourceAccountId, deps.AccountWithToken request.DestinationAccountId with
        | Some(user, _), Some _ when onHub user confirmed.SourceUrl ->
            let openRequest = {
                RepositoryRoot = hosted.WorkspaceRoot
                ConnectionProfileId = Some request.SourceAccountId
            }

            match!
                ProviderComposition.callFunction
                    functions.Open
                    "opening the source"
                    (fun openRepo -> openRepo openRequest context)
            with
            | Failed failure -> return Failed failure
            | PartiallySucceeded(opened, failure) ->
                do! close hosted opened.Value
                return Failed failure
            | Succeeded opened ->
                match opened.Value.Descriptor.Location with
                | Some source when source.ProviderLocation = confirmed.SourceUrl ->
                    let! downloaded = async {
                        try
                            return! download deps hosted confirmed opened.Value context
                        with error ->
                            return Failed(unexpected error)
                    }

                    do! close hosted opened.Value

                    match downloaded with
                    | Failed failure
                    | PartiallySucceeded(_, failure) -> return Failed failure
                    | Succeeded _ when context.Cancellation.IsCancellationRequested() -> return canceled ()
                    | Succeeded _ -> return! createAndPublish deps host hosted request source context
                | _ ->
                    do! close hosted opened.Value
                    return Failed(stalePreview ())
        | _ ->
            return
                OperationResult.validationFailed
                    "datahub_account_missing"
                    "Sign in to both DataHUB accounts and preview the switch again."
}
