namespace Renderer.Components

open Feliz
open Renderer.Components.Helper.ArcVaultHelper
open Arcitisa.Components
open Arcitisa.Components.Shared
open Arcitisa.Components.Composite.Layout
open Arcitisa.Components.Composite.Authentication.Types
open Arcitisa.Components.Composite.Actionbar
open Arcitisa.Components.Composite.Actionbar.Types
open Arcitisa.Components.Primitive.BaseModal
open Arcitisa.Components.Primitive.ErrorModal.Context
open Arcitisa.Components.Primitive.ErrorModal.Types
open Arcitisa.Electron.Shared.IPCTypes.MainToRendererIpc
open Arcitisa.Electron.Shared.IPCTypes
open Renderer.Types

type private Selector =

    [<ReactComponent>]
    static member Actionbar
        (setNewArcModalIsOpen: bool -> unit, onArcError: string -> unit, setSelectorIsOpen: bool -> unit)
        =
        let pageStateCtx = Renderer.Context.PageStateContext.usePageStateCtx ()

        Actionbar.Main(
            [|
                ButtonInfo.create (
                    "swt:fluent--folder-add-24-regular swt:size-5",
                    "Create a new ARC",
                    fun _ ->
                        setNewArcModalIsOpen true
                        setSelectorIsOpen false
                )
                ButtonInfo.create (
                    "swt:fluent--folder-open-24-regular swt:size-5",
                    "Open an existing ARC",
                    fun _ ->
                        openArc onArcError |> Promise.start
                        setSelectorIsOpen false
                )
                ButtonInfo.create (
                    "swt:fluent--cloud-beaker-24-regular swt:size-5",
                    "Download ARC from DataHUB",
                    fun _ ->
                        pageStateCtx.setState (Some PageState.DataHubBrowser)
                        setSelectorIsOpen false
                )
            |],
            3,
            keepContextMenuPortalLocal = true
        )

    [<ReactComponent>]
    static member Main(onArcError: string -> unit, setNewArcModalIsOpen: bool -> unit) =

        let selectorIsOpen, setSelectorIsOpen = React.useState false

        let recentArcs =
            Renderer.MainSyncedState.useMainSyncedState {
                initial = [||]
                load = fun () -> Api.ipcArcVaultApi.getRecentARCs ()
                subscribe =
                    fun setRecentArcs ->
                        Renderer.IpcReceiver.subscribeProxyReceiver<IRecentArcsRendererApi> {
                            recentARCsUpdate = setRecentArcs
                        }
                onError = fun ex -> console.error ("Failed to load recent ARCs.", ex.Message)
                dependencies = [||]
            }

        let changeSelectorIsOpen =
            fun (isOpen: bool) ->
                setSelectorIsOpen isOpen

                if isOpen then
                    recentArcs.refresh ()

        let removeRecentArc pointer =
            promise {
                match! Api.ipcArcVaultApi.removeRecentARC pointer with
                | Ok _ -> ()
                | Error exn -> onArcError exn.Message
            }
            |> Promise.start

        Arcitisa.Components.Composite.ArcSelector.ArcSelector.Main(
            recentArcs.state,
            (fun clickedARC -> openArcByPath onArcError clickedARC.path |> Promise.start),
            selectorIsOpen,
            changeSelectorIsOpen,
            rmvRecentArc = removeRecentArc,
            actionbar = Selector.Actionbar(setNewArcModalIsOpen, onArcError, changeSelectorIsOpen),
            isLoading = recentArcs.isLoading,
            ?currentlyOpenArcPath = Renderer.Context.AppStateContext.useAppStateCtx ()
        )

module private Authentication =

    open Arcitisa.Components.Composite.Authentication.Types
    open Arcitisa.Electron.Shared.AuthTypes

    [<ReactComponent>]
    let UserAvatar () =
        let isLoading, setIsLoading = React.useState false
        let authStateCtx = Renderer.Context.AuthStateContext.useAuthStateCtx ()
        let errorModalCtx = useErrorModalCtx ()
        let pageStateCtx = Renderer.Context.PageStateContext.usePageStateCtx ()

        let dataHubUrls =
            Renderer.MainSyncedState.useMainSyncedState {
                initial = Arcitisa.Components.Composite.Authentication.Helper.Default_DataHub_Urls
                load =
                    fun () -> promise {
                        let! defaults = Api.ipcUserDefaultsApi.getUserDefaults ()
                        return defaults.Effective.DataHubUrls
                    }
                subscribe =
                    fun update ->
                        Renderer.IpcReceiver.subscribeProxyReceiver<IUserDefaultsRendererApi> {
                            userDefaultsChanged = fun defaults -> update defaults.Effective.DataHubUrls
                        }
                onError = fun ex -> console.warn ("Could not load the DataHUB addresses.", ex.Message)
                dependencies = [||]
            }

        let onSignIn (signInInfo: SignInInformation) =
            promise {
                setIsLoading true

                let request: AuthSignInRequest = {
                    GitLabBaseUrl = signInInfo.GitLabBaseUrl
                    PersonalAccessToken = signInInfo.PersonalAccessToken
                }

                let! result = Api.ipcAuthApi.signIn request

                match result with
                | Ok authResult when authResult.Success -> ()
                | Ok authResult ->
                    let msg = authResult.Message |> Option.defaultValue "Authentication failed."
                    signInInfo.OnErrorCallback(exn msg)
                | Error ex -> signInInfo.OnErrorCallback ex

                setIsLoading false
            }
            |> Promise.start

        let onSwitchAccount (localArcitisaAccountId: string) =
            promise {
                match! Api.ipcAuthApi.setActiveAccount localArcitisaAccountId with
                | Ok _ ->
                    match! Api.ipcAuthApi.revalidate () with
                    | Ok _ -> ()
                    | Error ex ->
                        errorModalCtx.enqueue (
                            ErrorModalRequest.create (ex.Message, title = "Error revalidating account")
                        )
                | Error ex ->
                    errorModalCtx.enqueue (ErrorModalRequest.create (ex.Message, title = "Error switching account"))
            }
            |> Promise.start

        let onRemoveAccounts (request: RemoveAccountsRequest) =
            promise {
                match! Api.ipcAuthApi.removeAccounts request with
                | Ok(TokenDeletionOutcome.Failed reason) ->
                    let title =
                        if request.LocalArcitisaAccountIds.Length = 1 then
                            "Could not delete the token"
                        else
                            "Could not delete all tokens"

                    errorModalCtx.enqueue (ErrorModalRequest.create (reason, title = title))
                | Ok _ -> ()
                | Error ex ->
                    errorModalCtx.enqueue (ErrorModalRequest.create (ex.Message, title = "Error removing accounts"))
            }
            |> Promise.start

        let onRotateToken (localArcitisaAccountId: string) =
            promise {
                match! Api.ipcAuthApi.rotatePersonalAccessToken localArcitisaAccountId with
                | Ok _ -> Browser.Dom.console.log $"Token rotation successful for account {localArcitisaAccountId}"
                | Error ex ->
                    errorModalCtx.enqueue (ErrorModalRequest.create (ex.Message, title = "Error rotating token"))
            }
            |> Promise.start

        Arcitisa.Components.Composite.Authentication.Authentication.UserAvatar(
            authStateCtx,
            onSignIn,
            isLoading = isLoading,
            dropdownClassName = "swt:dropdown-bottom swt:dropdown-end swt:h-8",
            onRotateToken = onRotateToken,
            onSwitchAccount = onSwitchAccount,
            onRemoveAccounts = onRemoveAccounts,
            dataHubUrls = dataHubUrls.state,
            onManageDataHubs =
                (fun () ->
                    pageStateCtx.setState (
                        Some(
                            PageState.SettingsPage(
                                Some Arcitisa.Components.PageComponents.SettingsPage.Types.SettingsCategory.DataHub,
                                System.Guid.NewGuid().ToString()
                            )
                        )
                    )
                )
        )

/// What the save button of the navbar shows.
[<RequireQualifiedAccess>]
type SaveArcButtonStatus =
    | Ready
    | NothingToSave
    | Saving
    /// External changes load. The main process refuses a save until they have loaded.
    | LoadingExternalChanges

module SaveArcButtonStatus =

    /// A running save wins over a load, because the user started it and waits for it.
    let create (isSaving: bool) (isSyncing: bool) (hasUnsavedChanges: bool) : SaveArcButtonStatus =
        if isSaving then
            SaveArcButtonStatus.Saving
        elif isSyncing then
            SaveArcButtonStatus.LoadingExternalChanges
        elif hasUnsavedChanges then
            SaveArcButtonStatus.Ready
        else
            SaveArcButtonStatus.NothingToSave

    let canSave (status: SaveArcButtonStatus) = status = SaveArcButtonStatus.Ready

    let isBusy (status: SaveArcButtonStatus) =
        match status with
        | SaveArcButtonStatus.Saving
        | SaveArcButtonStatus.LoadingExternalChanges -> true
        | SaveArcButtonStatus.Ready
        | SaveArcButtonStatus.NothingToSave -> false

    /// The tooltip, which also tells screen readers why the button is disabled.
    let title (status: SaveArcButtonStatus) =
        match status with
        | SaveArcButtonStatus.Ready
        | SaveArcButtonStatus.NothingToSave -> "Save ARC"
        | SaveArcButtonStatus.Saving -> "Saving ARC…"
        | SaveArcButtonStatus.LoadingExternalChanges -> "Loading external changes…"

type Navbar =

    [<ReactComponent>]
    static member private UpdateButton() =
        let pageStateCtx = Renderer.Context.PageStateContext.usePageStateCtx ()
        let errorCtx = useErrorModalCtx ()
        let shownChangelog = React.useRef<string option> None

        let showReleaseNotes current =
            pageStateCtx.setState (Some(PageState.Changelog(current, System.Guid.NewGuid().ToString())))

        Renderer.IpcReceiver.useProxyReceiver<IReleaseNotesRendererApi> (
            (fun () -> { showReleaseNotes = showReleaseNotes }),
            [||]
        )

        let version =
            Renderer.MainSyncedState.useMainSyncedState {
                initial = {
                    CurrentVersion = ""
                    UpdateVersion = None
                    ChangelogVersion = None
                }
                load = Api.ipcAppVersionApi.getAppVersion
                subscribe =
                    fun setVersion ->
                        Renderer.IpcReceiver.subscribeProxyReceiver<IAppVersionRendererApi> {
                            appVersionChanged = setVersion
                        }
                onError = fun error -> console.warn ("Could not load app version", error.Message)
                dependencies = [||]
            }

        React.useEffect (
            (fun () ->
                match version.state.ChangelogVersion with
                | Some current when shownChangelog.current <> Some current ->
                    shownChangelog.current <- Some current
                    showReleaseNotes current
                | _ -> ()
            ),
            [| box version.state.ChangelogVersion |]
        )

        match version.state.UpdateVersion with
        | None -> Html.none
        | Some available ->
            Html.button [
                prop.type'.button
                prop.className "swt:btn swt:btn-primary swt:btn-sm swt:mr-2"
                prop.title $"Download ARCitISA {available}"
                prop.text "Update"
                prop.onClick (fun _ ->
                    promise {
                        try
                            match! Api.ipcAppVersionApi.openUpdate () with
                            | Ok() -> ()
                            | Error error -> raise error
                        with error ->
                            errorCtx.enqueue (
                                ErrorModalRequest.create (error.Message, title = "Could not open update")
                            )
                    }
                    |> Promise.start
                )
            ]

    [<ReactComponent>]
    static member private Separator() =
        Html.div [
            prop.className "swt:divider swt:divider-horizontal swt:mx-0"
        ]

    [<ReactComponent>]
    static member private SettingsButton() =
        let pageStateCtx = Renderer.Context.PageStateContext.usePageStateCtx ()
        let navigation = Renderer.Components.Helper.FileNavigation.useFileNavigation ()

        let isActive =
            match pageStateCtx.state with
            | Some(PageState.SettingsPage _) -> true
            | _ -> false

        let onToggleSettings _ =
            if isActive then
                navigation.CloseFile() |> Promise.start
            else
                pageStateCtx.setState (Some(PageState.SettingsPage(None, System.Guid.NewGuid().ToString())))

        Html.button [
            prop.type'.button
            prop.className [
                "swt:btn swt:btn-outline swt:btn-square swt:btn-sm"
                if isActive then
                    "swt:btn-active"
            ]
            prop.onClick onToggleSettings
            prop.title "Settings"
            prop.ariaLabel "Settings"
            prop.testId "navbar-settings-button"
            prop.children [
                Html.i [
                    prop.className "swt:iconify swt:fluent--settings-24-regular swt:size-5"
                ]
            ]
        ]

    [<ReactComponent>]
    static member private SaveArcButton() =

        let errorCtx = useErrorModalCtx ()
        let isSaving, setIsSaving = React.useState false

        let hasUnsavedChanges =
            Renderer.MainSyncedState.useMainSyncedState {
                initial = false
                load =
                    fun () -> promise {
                        match! Api.ipcArcVaultApi.getHasUnsavedArcChanges () with
                        | Ok hasUnsavedChanges -> return hasUnsavedChanges
                        | Error _ -> return false
                    }
                subscribe =
                    fun setHasUnsavedChanges ->
                        Renderer.IpcReceiver.subscribeProxyReceiver<IHasUnsavedArcChangesRendererApi> {
                            arcUnsavedChangesUpdate = setHasUnsavedChanges
                        }
                onError =
                    fun ex ->
                        errorCtx.enqueue (
                            ErrorModalRequest.create (ex.Message, title = "Error checking for unsaved changes")
                        )
                dependencies = [||]
            }

        let sync = Renderer.Context.ArcSyncContext.useArcSyncCtx ()

        let status =
            SaveArcButtonStatus.create isSaving sync.state.IsSyncing hasUnsavedChanges.state

        let onSaveArc _ =
            if SaveArcButtonStatus.canSave status then
                setIsSaving true

                promise {
                    try
                        match! Api.ipcArcVaultApi.saveArcFile () with
                        | Ok _ -> ()
                        | Error ex ->
                            errorCtx.enqueue (ErrorModalRequest.create (ex.Message, title = "Error saving ARC"))
                    finally
                        setIsSaving false
                }
                |> Promise.catch (fun ex ->
                    errorCtx.enqueue (ErrorModalRequest.create (ex.Message, title = "Error saving ARC"))
                )
                |> Promise.start

        // Every state shows a square of the same size, so the navbar does not move when the state changes.
        Html.button [
            prop.type'.button
            prop.disabled (not (SaveArcButtonStatus.canSave status))
            prop.className "swt:btn swt:btn-square swt:btn-info swt:btn-sm"
            prop.onClick onSaveArc
            prop.title (SaveArcButtonStatus.title status)
            prop.ariaLabel "Save ARC"
            prop.ariaBusy (SaveArcButtonStatus.isBusy status)
            prop.children [
                match status with
                | SaveArcButtonStatus.Saving ->
                    Html.span [
                        prop.className "swt:loading swt:loading-spinner swt:size-5"
                        prop.ariaHidden true
                    ]
                | SaveArcButtonStatus.LoadingExternalChanges ->
                    Html.i [
                        prop.className "swt:iconify swt:arcitisa--arc-sync swt:size-5 swt:animate-pulse"
                        prop.ariaHidden true
                    ]
                | SaveArcButtonStatus.Ready
                | SaveArcButtonStatus.NothingToSave ->
                    Html.i [
                        prop.className "swt:iconify swt:fluent--save-16-filled swt:size-5"
                    ]
            ]
        ]

    [<ReactComponent>]
    static member Main() =

        let appStateCtx = Renderer.Context.AppStateContext.useAppStateCtx ()
        let newArcModalIsOpen, setNewArcModalIsOpen = React.useState false
        let errorCtx = useErrorModalCtx ()

        let onArcError =
            createErrorModalCallback errorCtx.enqueue "ARC action failed" appStateCtx

        let left =
            Html.div [
                prop.className "swt:flex swt:items-center swt:gap-2"
                prop.children [
                    Navbar.SettingsButton()
                    Selector.Main(onArcError, setNewArcModalIsOpen)
                    Navbar.SaveArcButton()
                ]
            ]

        let right =
            Html.div [
                prop.className "swt:flex swt:items-center"
                prop.children [
                    Navbar.UpdateButton()
                    Authentication.UserAvatar()
                    if appStateCtx.IsSome then
                        Navbar.Separator()
                        Layout.LeftSidebarToggleBtn()
                ]
            ]

        React.Fragment [
            BaseModal.BaseModal(
                newArcModalIsOpen,
                setNewArcModalIsOpen,
                Renderer.Components.InitState.CreateNewArcModalContent(fun () -> setNewArcModalIsOpen false)
            )
            Arcitisa.Components.Primitive.Navbar.Navbar.Main(left = left, right = right)
        ]
