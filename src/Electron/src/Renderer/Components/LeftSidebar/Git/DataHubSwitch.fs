namespace Renderer.Components.LeftSidebar.Git

open System
open Fable.Core
open Feliz
open Arcitisa.Components.Composite.Authentication.Types
open Arcitisa.Components.Page
open Arcitisa.Components.Primitive.BaseModal
open Arcitisa.Electron.Shared.VersionControlTypes
open Renderer.Context.GitWorkflow

module private SwitchForm =
    let accountId (account: AccountSummary) = account.User.LocalArcitisaAccountId

    let field (label: string) input =
        Html.label [
            prop.className "swt:flex swt:flex-col swt:gap-1"
            prop.children [
                Html.span [ prop.className "swt:font-medium"; prop.text label ]
                input
            ]
        ]

    let accountSelect testId label (accounts: AccountSummary[]) (value: string) (onChange: string -> unit) =
        field
            label
            (Html.select [
                prop.testId testId
                prop.className "swt:select swt:w-full"
                prop.value value
                prop.onChange onChange
                prop.children [
                    for account in accounts do
                        let user = account.User

                        Html.option [
                            prop.key (accountId account)
                            prop.value (accountId account)
                            prop.text $"@{user.Username} · {user.TargetDataHub.TrimEnd('/')}"
                        ]
                ]
            ])

    let ownerKey (owner: GitPublishOwner) =
        owner.NamespaceId |> Option.map string |> Option.defaultValue "personal"

    let ownerSelect (owners: GitPublishOwner[]) (value: string) (onChange: string -> unit) =
        field
            "Create project in"
            (Html.select [
                prop.testId "DataHubSwitchNamespace"
                prop.className "swt:select swt:w-full"
                prop.value value
                prop.onChange onChange
                prop.children [
                    for owner in owners do
                        Html.option [
                            prop.key (ownerKey owner)
                            prop.value (ownerKey owner)
                            prop.disabled owner.DisabledReason.IsSome
                            match owner.DisabledReason with
                            | Some reason -> prop.title reason
                            | None -> ()
                            prop.text owner.Label
                        ]
                ]
            ])

    let warning testId (message: string) =
        Html.p [
            prop.testId testId
            prop.className "swt:alert swt:alert-warning swt:text-sm"
            prop.text message
        ]

    let estimate (preview: DataHubSwitchPreviewDto) =
        let count = preview.MissingObjectCount

        if count = 0 then
            Html.p [
                prop.testId "DataHubSwitchLfsEstimate"
                prop.text "All Git LFS content for this branch is already available locally."
            ]
        else
            let files = if count = 1 then "1 LFS object" else $"{count} LFS objects"
            let size = formatSizeBytes preview.MissingSizeBytes

            warning
                "DataHubSwitchLfsEstimate"
                $"Before switching, ARCitISA will download {files} (about {size}). This includes earlier versions and deleted files in the branch history."

[<Erase; Mangle(false)>]
type DataHubSwitch =
    /// Mount for one confirmation only. Closing the dialog discards the choices and cancels any outstanding estimate.
    [<ReactComponent>]
    static member private Dialog
        (authState: AuthStateDto, isBusy: bool, onSwitch: DataHubSwitchRequestDto -> unit, close: unit -> unit)
        =
        let preview, setPreview =
            React.useState (None: Result<DataHubSwitchPreviewDto, string> option)

        let source, setSource = React.useState ""

        let destination, setDestination =
            React.useState (fun () ->
                authState.UsableActiveAccount()
                |> Option.map SwitchForm.accountId
                |> Option.defaultValue ""
            )

        let projectName, setProjectName = React.useState ""
        let ownerKey, setOwnerKey = React.useState "personal"

        let owners, setOwners =
            React.useState (None: (string * Result<GitPublishOwner[], string>) option)

        React.useEffect (
            (fun () ->
                let request: OperationRequestDto = {
                    OperationId = Guid.NewGuid().ToString()
                }

                let mutable pending = true

                promise {
                    try
                        let! result = Api.ipcVersionControlApi.previewDataHubSwitch request

                        if pending then
                            match result with
                            | Ok(OperationResultDto.Succeeded outcome) ->
                                setProjectName outcome.Value.ProjectName
                                setPreview (Some(Ok outcome.Value))
                            | Ok(OperationResultDto.PartiallySucceeded(_, failure))
                            | Ok(OperationResultDto.Failed failure) -> setPreview (Some(Error failure.Message))
                            | Error error -> setPreview (Some(Error error.Message))
                    with error ->
                        if pending then
                            setPreview (Some(Error error.Message))

                    pending <- false
                }
                |> Promise.start

                fun () ->
                    if pending then
                        pending <- false

                        Api.ipcVersionControlApi.cancelOperation request
                        |> Promise.catch (fun error -> Error error)
                        |> Promise.start
            ),
            [||]
        )

        let usable =
            authState.StoredAccounts
            |> Array.filter (fun account -> account.TokenStatus <> TokenStatus.Invalid)

        let sources =
            match preview with
            | Some(Ok data) ->
                data.SourceAccountIds
                |> Array.choose (fun id -> usable |> Array.tryFind (fun account -> SwitchForm.accountId account = id))
            | _ -> [||]

        let selectedAccount id (choices: AccountSummary[]) =
            choices
            |> Array.tryFind (fun account -> SwitchForm.accountId account = id)
            |> Option.orElseWith (fun () -> Array.tryHead choices)
            |> Option.map SwitchForm.accountId
            |> Option.defaultValue ""

        let sourceId = selectedAccount source sources

        let destinations =
            usable |> Array.filter (fun account -> SwitchForm.accountId account <> sourceId)

        let destinationId =
            if sourceId = "" then
                ""
            else
                selectedAccount destination destinations

        React.useEffect (
            (fun () ->
                let mutable active = true
                setOwnerKey "personal"
                setOwners None

                if destinationId <> "" then
                    promise {
                        try
                            let! result = Api.ipcGitLabApi.loadPublishOwnersForAccount destinationId

                            if active then
                                let choices =
                                    result |> Result.map publishOwnersOf |> Result.mapError _.GitLabErrorToString

                                setOwners (Some(destinationId, choices))
                        with error ->
                            if active then
                                setOwners (Some(destinationId, Error error.Message))
                    }
                    |> Promise.start

                fun () -> active <- false
            ),
            [| box destinationId |]
        )

        let loaded =
            owners |> Option.filter (fun (id, _) -> id = destinationId) |> Option.map snd

        let selection =
            match preview, loaded with
            | Some(Ok data), Some(Ok choices) when not isBusy && not (String.IsNullOrWhiteSpace projectName) ->
                choices
                |> Array.tryFind (fun owner -> SwitchForm.ownerKey owner = ownerKey && owner.DisabledReason.IsNone)
                |> Option.map (fun owner -> {
                    OperationId = ""
                    Preview = data
                    SourceAccountId = sourceId
                    DestinationAccountId = destinationId
                    ProjectName = projectName.Trim()
                    NamespaceId = owner.NamespaceId
                })
            | _ -> None

        let content =
            match preview with
            | None ->
                Html.p [
                    prop.testId "DataHubSwitchPreviewLoading"
                    prop.text "Checking how much Git LFS data is missing…"
                ]
            | Some(Error error) -> SwitchForm.warning "DataHubSwitchPreviewError" error
            | Some(Ok data) ->
                Html.div [
                    prop.testId "DataHubSwitchPreview"
                    prop.className "swt:flex swt:flex-col swt:gap-3 swt:text-sm"
                    prop.children [
                        Html.p [ prop.className "swt:break-all"; prop.text data.SourceUrl ]
                        Html.p [
                            prop.text
                                $"Only branch '{data.BranchName}' and its committed history will be copied. Other branches and uncommitted changes stay local."
                        ]
                        SwitchForm.estimate data
                        if sources.Length = 0 then
                            SwitchForm.warning "DataHubSwitchSourceAccountError" "Sign in to the source DataHUB again."
                        elif destinations.Length = 0 then
                            SwitchForm.warning
                                "DataHubSwitchDestinationAccountError"
                                "Sign in to a different account to choose the destination."
                        else
                            if sources.Length > 1 then
                                SwitchForm.accountSelect
                                    "DataHubSwitchSourceAccount"
                                    "Source account"
                                    sources
                                    sourceId
                                    setSource

                            SwitchForm.accountSelect
                                "DataHubSwitchDestinationAccount"
                                "Destination account"
                                destinations
                                destinationId
                                setDestination

                            match loaded with
                            | None -> Html.p "Loading project owners…"
                            | Some(Error error) -> SwitchForm.warning "DataHubSwitchOwnersError" error
                            | Some(Ok choices) -> SwitchForm.ownerSelect choices ownerKey setOwnerKey

                            SwitchForm.field
                                "Project name"
                                (Html.input [
                                    prop.testId "DataHubSwitchProjectName"
                                    prop.className "swt:input swt:w-full"
                                    prop.value projectName
                                    prop.onChange setProjectName
                                ])
                    ]
                ]

        BaseModal.Modal(
            isOpen = true,
            setIsOpen =
                (fun value ->
                    if not value then
                        close ()
                ),
            header = Html.text "Switch DataHUB",
            description = Html.text "Future syncs will use a new private project. The original project stays unchanged.",
            children = content,
            footer =
                Html.div [
                    prop.className "swt:flex swt:w-full swt:justify-end swt:gap-2"
                    prop.children [
                        Html.button [
                            prop.testId "DataHubSwitchCancel"
                            prop.className "swt:btn swt:btn-ghost"
                            prop.text "Cancel"
                            prop.onClick (fun _ -> close ())
                        ]
                        Html.button [
                            prop.testId "DataHubSwitchConfirm"
                            prop.className "swt:btn swt:btn-primary"
                            prop.disabled selection.IsNone
                            prop.text "Create project and switch"
                            prop.onClick (fun _ ->
                                selection
                                |> Option.iter (fun request ->
                                    close ()
                                    onSwitch request
                                )
                            )
                        ]
                    ]
                ],
            debug = "DataHubSwitch"
        )

    [<ReactComponent>]
    static member Main(authState: AuthStateDto, isBusy: bool, onSwitch: DataHubSwitchRequestDto -> unit) =
        let isOpen, setOpen = React.useState false

        React.Fragment [
            GitSidebar.ActionButton(
                "Switch DataHUB",
                "swt:fluent--cloud-arrow-right-24-regular",
                isBusy,
                (fun () -> setOpen true),
                testId = "DataHubSwitchButton",
                tooltipText =
                    "Switch DataHUB\nCopy the current branch and its history to a new private project under another account."
            )
            if isOpen then
                DataHubSwitch.Dialog(authState, isBusy, onSwitch, fun () -> setOpen false)
        ]
