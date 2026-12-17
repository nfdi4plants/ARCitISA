module ElectronRenderer.DataHubSwitchRtlTests

open Browser.Types
open Fable.Core
open Fable.Core.JsInterop
open Feliz
open Arcitisa.Components.Api.GitLabApi
open Arcitisa.Components.Composite.Authentication.Types
open Arcitisa.Electron.Shared.IPCTypes
open Arcitisa.Electron.Shared.VersionControlTypes
open Renderer.Components.LeftSidebar.Git
open Vitest

let private previewCalls = ResizeArray<OperationRequestDto>()
let private ownerCalls = ResizeArray<string>()
let private cancelCalls = ResizeArray<OperationRequestDto>()
let mutable private previewReady = Promise.lift ()

let private operationOutcome (value: 'T) : OperationOutcomeDto<'T> = {
    Value = value
    Effect = OperationEffectDto.Performed
    Warnings = [||]
    AffectedPaths = [||]
    ResultingRevision = None
    ResultingWorkspaceVersion = None
    Publication = PublicationStateDto.NotApplicable
}

let private previewValue: DataHubSwitchPreviewDto = {
    SessionId = "session-1"
    WorkspaceVersion = "workspace-9"
    SourceUrl = "https://source.example.org/group/project.git"
    SourceAccountIds = [| "source-account"; "invalid-source-account" |]
    BranchName = "main"
    ProjectName = "project-copy"
    MissingObjectCount = 3
    MissingSizeBytes = 2048.0
}

let private ownersValue: PublishOwnersDto = {
    username = "destination-user"
    groups = [|
        {
            id = 42
            name = "Team"
            full_path = "team"
            project_creation_level = Some "owner"
            can_create_projects = true
        }
    |]
}

let private previewDataHubSwitch
    (request: OperationRequestDto)
    : JS.Promise<Result<OperationResultDto<DataHubSwitchPreviewDto>, exn>> =
    promise {
        previewCalls.Add request
        do! previewReady
        return Ok(OperationResultDto.Succeeded(operationOutcome previewValue))
    }

let private loadPublishOwners (accountId: string) : JS.Promise<Result<PublishOwnersDto, GitLabError>> = promise {
    ownerCalls.Add accountId
    return Ok ownersValue
}

let private cancelOperation (request: OperationRequestDto) : JS.Promise<Result<bool, exn>> =
    cancelCalls.Add request
    Promise.reject (exn "cancel failed")

// DataHubSwitch uses the renderer Api module directly. Replace that module with a small in-memory IPC
// implementation so the tests exercise the real component and its asynchronous request flow.
Vitest.vi.mock (
    "./src/Electron/src/Renderer/Api.js",
    box (fun () ->
        createObj [
            "ipcGitLabApi"
            ==> createObj [
                "loadPublishOwnersForAccount"
                ==> (fun (accountId: string) -> loadPublishOwners accountId)
            ]
            "ipcVersionControlApi"
            ==> createObj [
                "previewDataHubSwitch"
                ==> (fun (request: OperationRequestDto) -> previewDataHubSwitch request)
                "cancelOperation"
                ==> (fun (request: OperationRequestDto) -> cancelOperation request)
            ]
        ]
    )
)
|> ignore

Vitest.afterEach (fun () ->
    previewCalls.Clear()
    ownerCalls.Clear()
    cancelCalls.Clear()
    previewReady <- Promise.lift ()
    RTL.cleanup ()
)

let private account
    (id: int)
    (localId: string)
    (name: string)
    (targetDataHub: string)
    (tokenStatus: TokenStatus)
    : AccountSummary =
    {
        User = {
            Id = id
            LocalArcitisaAccountId = localId
            Username = localId
            Name = name
            Email = $"{localId}@example.org"
            CommitEmail = None
            AvatarUrl = ""
            TargetDataHub = targetDataHub
        }
        DateAdded = "2026-01-01T00:00:00.000Z"
        TokenStatus = tokenStatus
        TokenExpiresOn = None
    }

let private sourceAccount =
    account 1 "source-account" "Source account" "https://source.example.org" TokenStatus.Ok

let private invalidSourceAccount =
    account 2 "invalid-source-account" "Invalid source" "https://source.example.org" TokenStatus.Invalid

let private destinationAccount =
    account 3 "destination-account" "Destination account" "https://destination.example.org" TokenStatus.Ok

let private invalidDestinationAccount =
    account 4 "invalid-destination-account" "Invalid destination" "https://destination.example.org" TokenStatus.Invalid

let private otherDestinationAccount =
    account 5 "other-account" "Other destination" "https://destination.example.org" TokenStatus.Ok

let private renderSwitch activeAccount accounts (onSwitch: DataHubSwitchRequestDto -> unit) =
    let authState = {
        ActiveAccount = activeAccount
        StoredAccounts = accounts
    }

    RTL.render (DataHubSwitch.Main(authState = authState, isBusy = false, onSwitch = onSwitch))
    |> ignore

let private destinationSelect () =
    RTL.screen.getByTestId "DataHubSwitchDestinationAccount" :?> HTMLSelectElement

let private openPreview () = promise {
    RTL.fireEvent.click (RTL.screen.getByTestId "DataHubSwitchButton")
    do! RTL.waitFor (fun () -> RTL.screen.getByTestId ("DataHubSwitchPreview") |> ignore)
}

Vitest.test (
    "shows the missing LFS size and filters invalid and source accounts",
    fun () -> promise {
        renderSwitch
            None
            [|
                sourceAccount
                invalidSourceAccount
                destinationAccount
                invalidDestinationAccount
            |]
            ignore

        Vitest.expect((RTL.screen.getByTestId "DataHubSwitchButton").title).toContain "new private project"
        do! openPreview ()

        let estimate = RTL.screen.getByTestId "DataHubSwitchLfsEstimate"
        Vitest.expect(estimate.textContent.Contains "3 LFS objects").toBe true
        Vitest.expect(estimate.textContent.Contains "2.0 KB").toBe true

        Vitest.expect(RTL.screen.queryByTestId("DataHubSwitchSourceAccount").IsNone).toBe true

        let destination = destinationSelect ()
        Vitest.expect(destination.textContent.Contains "@destination-account").toBe true
        Vitest.expect(destination.textContent.Contains "@invalid-destination-account").toBe false
        Vitest.expect(destination.textContent.Contains "@source-account").toBe false
    }
)

Vitest.test (
    "preselects the active account in stored order and submits the manually chosen destination and group",
    fun () -> promise {
        let switchCalls = ResizeArray<DataHubSwitchRequestDto>()

        renderSwitch
            (Some otherDestinationAccount)
            [|
                sourceAccount
                destinationAccount
                otherDestinationAccount
            |]
            (fun request -> switchCalls.Add request)

        do! openPreview ()
        do! RTL.waitFor (fun () -> RTL.screen.getByTestId ("DataHubSwitchNamespace") |> ignore)

        Vitest.expect(previewCalls.Count).toBe 1
        Vitest.expect(previewCalls.[0].OperationId.Length > 0).toBe true
        let destination = destinationSelect ()
        Vitest.expect(destination.value).toBe "other-account"
        Vitest.expect(destination.selectedIndex).toBe 1
        Vitest.expect(ownerCalls.ToArray()).toEqual [| "other-account" |]

        RTL.fireEvent.change (
            destination,
            {|
                target = {| value = "destination-account" |}
            |}
        )

        do! RTL.waitFor (fun () -> RTL.screen.getByTestId ("DataHubSwitchNamespace") |> ignore)
        Vitest.expect(ownerCalls.ToArray()).toEqual [| "other-account"; "destination-account" |]

        RTL.fireEvent.change (RTL.screen.getByTestId "DataHubSwitchNamespace", {| target = {| value = "42" |} |})

        let confirm = RTL.screen.getByTestId "DataHubSwitchConfirm" :?> HTMLButtonElement
        do! RTL.waitFor (fun () -> Vitest.expect(confirm.disabled).toBe false)
        RTL.fireEvent.click confirm
        do! RTL.waitFor (fun () -> Vitest.expect(switchCalls.Count).toBe 1)

        let request = switchCalls.[0]
        Vitest.expect(request.SourceAccountId).toBe "source-account"
        Vitest.expect(request.DestinationAccountId).toBe "destination-account"
        Vitest.expect(request.ProjectName).toBe "project-copy"
        Vitest.expect(request.NamespaceId).toEqual (Some 42)
        Vitest.expect(request.Preview.SessionId).toBe "session-1"
    }
)

Vitest.test (
    "blocks submission when no valid destination account is available",
    fun () -> promise {
        let switchCalls = ResizeArray<DataHubSwitchRequestDto>()

        renderSwitch None [| sourceAccount; invalidDestinationAccount |] (fun request -> switchCalls.Add request)
        do! openPreview ()
        RTL.screen.getByTestId ("DataHubSwitchDestinationAccountError") |> ignore

        let confirm = RTL.screen.getByTestId "DataHubSwitchConfirm" :?> HTMLButtonElement
        Vitest.expect(confirm.disabled).toBe true
        Vitest.expect(ownerCalls.Count).toBe 0

        RTL.fireEvent.click confirm
        Vitest.expect(switchCalls.Count).toBe 0
    }
)

Vitest.test (
    "closing a pending preview cancels its operation even when the IPC call rejects",
    fun () -> promise {
        let mutable release = ignore
        previewReady <- Promise.create (fun resolve _ -> release <- resolve)

        renderSwitch None [| sourceAccount; destinationAccount |] ignore
        RTL.fireEvent.click (RTL.screen.getByTestId "DataHubSwitchButton")
        do! RTL.waitFor (fun () -> Vitest.expect(previewCalls.Count).toBe 1)

        RTL.fireEvent.click (RTL.screen.getByTestId "DataHubSwitchCancel")
        do! RTL.waitFor (fun () -> Vitest.expect(cancelCalls.Count).toBe 1)

        release ()
        Vitest.expect(cancelCalls.[0].OperationId).toBe previewCalls.[0].OperationId
    }
)

for reason, active in
    [
        "the source", Some sourceAccount
        "invalid", Some invalidDestinationAccount
        "missing", None
    ] do
    Vitest.test (
        $"falls back to the first eligible destination when the active account is {reason}",
        fun () -> promise {
            renderSwitch
                active
                [|
                    sourceAccount
                    invalidDestinationAccount
                    destinationAccount
                    otherDestinationAccount
                |]
                ignore

            do! openPreview ()
            Vitest.expect((destinationSelect ()).value).toBe "destination-account"
            Vitest.expect(ownerCalls.ToArray()).toEqual [| "destination-account" |]
        }
    )
