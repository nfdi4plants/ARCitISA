/// The leave guard of the window: the controller behind LeaveGuardCtx and its Save / Discard / Cancel dialog.
module Renderer.Components.LeaveGuard

open Browser.Types
open Fable.Core
open Feliz
open Arcitisa.Components.Primitive.BaseModal
open Arcitisa.Electron.Shared
open Renderer.Context.LeaveGuardContext

module private LeaveGuardHelpers =

    /// A beforeunload handler that sets returnValue cancels a reload in Electron. Main then gets
    /// 'will-prevent-unload' and decides (see ArcVault.OnCloseWindow).
    [<Emit("$0.returnValue = false")>]
    let blockUnload (event: Event) : unit = jsNative

    let notSavedForClose =
        exn
            "The text file was not saved. The message at the top of its page says why. The window stays open so you can resolve it."

    let mergeNotConfirmedForClose =
        exn
            "The merge edits are not confirmed. Confirm or discard them on the merge conflict page first. The window stays open."

open LeaveGuardHelpers

type private DialogState = {
    /// The registration the dialog was opened for.
    Registration: LeaveGuardRegistration
    /// Why a hand-over cannot run, as read when the dialog opened or at the last click.
    Blocked: string option
    Saving: bool
    SaveFailed: bool
    SaveRunning: bool
}

/// Returns the controller for LeaveGuardCtx and the dialog element to render once in the window.
[<Hook>]
let useLeaveGuard () : LeaveGuardController * ReactElement =
    let registrationRef = React.useRef<LeaveGuardRegistration option> None
    let dirtyRef = React.useRef false
    let closeSaveRunningRef = React.useRef false
    let pushChainRef = React.useRef<JS.Promise<unit>> (Promise.lift ())
    let resolverRef = React.useRef<(bool -> unit) option> None
    let dialogRegistrationRef = React.useRef<LeaveGuardRegistration option> None
    let dialog, setDialog = React.useState (None: DialogState option)
    let pushError, setPushError = React.useState (None: string option)

    let controller =
        React.useMemo (
            (fun () ->
                // Main decides about closing the window from this flag. Pushes are chained so they arrive in order.
                // A failed push is shown, because Main then closes the window without asking about the edits.
                let pushDirty (value: bool) : JS.Promise<unit> =
                    let next =
                        pushChainRef.current
                        |> Promise.bind (fun () ->
                            Api.ipcArcVaultApi.setHasUnsavedTextChanges value
                            |> Promise.catch (fun e -> Error e)
                            |> Promise.map (fun result ->
                                match result with
                                | Ok() -> ()
                                | Error e -> setPushError (Some e.Message)
                            )
                        )

                    pushChainRef.current <- next
                    next

                let setDirty (value: bool) =
                    if value <> dirtyRef.current then
                        dirtyRef.current <- value
                        pushDirty value |> ignore

                let finish (result: bool) =
                    let resolve = resolverRef.current
                    resolverRef.current <- None
                    dialogRegistrationRef.current <- None
                    setDialog None
                    resolve |> Option.iter (fun r -> r result)

                let confirmLeave () : JS.Promise<bool> =
                    match registrationRef.current with
                    | Some registration when dirtyRef.current ->
                        if resolverRef.current.IsSome then
                            Promise.lift false
                        else
                            Promise.create (fun resolve _ ->
                                resolverRef.current <- Some resolve
                                dialogRegistrationRef.current <- Some registration

                                setDialog (
                                    Some {
                                        Registration = registration
                                        Blocked =
                                            match registration.leaveAction with
                                            | HandOver handOver -> handOver.blockedReason ()
                                            | SaveAndLeave _ -> None
                                        Saving = false
                                        SaveFailed = false
                                        SaveRunning = false
                                    }
                                )
                            )
                    | _ -> Promise.lift true

                let isRegistered (path: string) =
                    registrationRef.current
                    |> Option.exists (fun r ->
                        r.documentPath
                        |> Option.exists (fun documentPath -> TextDocumentHelper.isSameDocumentPath documentPath path)
                    )

                let saveForClose () : JS.Promise<Result<unit, exn>> =
                    match registrationRef.current with
                    | Some { leaveAction = HandOver _ } when dirtyRef.current ->
                        Promise.lift (Error mergeNotConfirmedForClose)
                    | Some({ leaveAction = SaveAndLeave save } as registration) when dirtyRef.current ->
                        closeSaveRunningRef.current <- true

                        promise {
                            let! saved = save () |> Promise.catch (fun _ -> false)

                            if saved && not (registration.isDirty ()) then
                                dirtyRef.current <- false
                                do! pushDirty false
                                closeSaveRunningRef.current <- false
                                return Ok()
                            else
                                closeSaveRunningRef.current <- false
                                return Error notSavedForClose
                        }
                    | _ -> Promise.lift (Ok())

                {
                    register =
                        fun registration ->
                            // A dialog of the registration that this one replaces closes with it.
                            dialogRegistrationRef.current
                            |> Option.iter (fun shown ->
                                if not (obj.ReferenceEquals(shown, registration)) then
                                    finish false
                            )

                            registrationRef.current <- Some registration
                            setDirty (registration.isDirty ())

                            fun () ->
                                match registrationRef.current with
                                | Some current when obj.ReferenceEquals(current, registration) ->
                                    registrationRef.current <- None
                                    setDirty false

                                    if
                                        dialogRegistrationRef.current
                                        |> Option.exists (fun shown -> obj.ReferenceEquals(shown, registration))
                                    then
                                        finish false
                                | _ -> ()
                    setDirty = setDirty
                    isDirty = fun () -> dirtyRef.current
                    confirmLeave = confirmLeave
                    isDirtyDocument = fun path -> dirtyRef.current && isRegistered path
                    documentPath = fun () -> registrationRef.current |> Option.bind _.documentPath
                    notifyRemoved =
                        fun path ->
                            if isRegistered path then
                                registrationRef.current |> Option.iter (fun r -> r.onRemovedFromDisk ())
                    saveForClose = saveForClose
                },
                finish
            ),
            [||]
        )

    let controller, finish = controller

    // Reload (View > Reload, Ctrl+R) skips the close flow, so the window itself refuses to unload while text is
    // unsaved or a close save runs.
    React.useEffect (
        (fun () ->
            let handler (event: Event) =
                if dirtyRef.current || closeSaveRunningRef.current then
                    blockUnload event

            Browser.Dom.window.addEventListener ("beforeunload", handler)

            { new System.IDisposable with
                member _.Dispose() =
                    Browser.Dom.window.removeEventListener ("beforeunload", handler)
            }
        ),
        [||]
    )

    let save () =
        match dialog with
        | Some({
                   Registration = {
                                      leaveAction = SaveAndLeave saveDocument
                                  }
               } as state) when not state.Saving ->
            setDialog (
                Some {
                    state with
                        Saving = true
                        SaveFailed = false
                        SaveRunning = false
                }
            )

            promise {
                let! saved = saveDocument () |> Promise.catch (fun _ -> false)

                if saved && not (state.Registration.isDirty ()) then
                    finish true
                else
                    setDialog (
                        Some {
                            state with
                                Saving = false
                                SaveFailed = true
                                SaveRunning = false
                        }
                    )
            }
            |> Promise.start
        | _ -> ()

    let handOver () =
        match dialog with
        | Some({
                   Registration = { leaveAction = HandOver action }
               } as state) ->
            match action.blockedReason () with
            | Some reason -> setDialog (Some { state with Blocked = Some reason })
            | None ->
                // The dirty state stays. The process has only started and the page reports its end.
                action.run ()
                finish false
        | _ -> ()

    let discard () =
        match dialog with
        | Some state when state.Registration.isSaving () -> setDialog (Some { state with SaveRunning = true })
        | _ ->
            dialog |> Option.iter (fun state -> state.Registration.discard ())
            controller.setDirty false
            finish true

    let saving = dialog |> Option.exists _.Saving

    let pushErrorElement =
        BaseModal.Modal(
            isOpen = pushError.IsSome,
            setIsOpen =
                (fun isOpen ->
                    if not isOpen then
                        setPushError None
                ),
            header = Html.text "Unsaved changes are not tracked",
            description =
                Html.text (
                    "The app could not record whether the text file has unsaved changes"
                    + (pushError |> Option.map (fun m -> $" ({m})") |> Option.defaultValue "")
                    + ". Closing the window may not ask you to save. Save the file before you close the window."
                ),
            children = Html.none,
            footer =
                Html.button [
                    prop.className "swt:btn swt:btn-primary swt:ml-auto"
                    prop.text "OK"
                    prop.onClick (fun _ -> setPushError None)
                ]
        )

    let leaveElement =
        BaseModal.Modal(
            isOpen = dialog.IsSome,
            setIsOpen =
                (fun isOpen ->
                    if not isOpen && not saving then
                        finish false
                ),
            header = Html.text "Unsaved changes",
            // BaseModal renders the description inside a <p>, so it gets text only. Block content goes in children.
            description =
                Html.text
                    $"""{dialog
                         |> Option.map _.Registration.displayName
                         |> Option.defaultValue "The file"} has unsaved changes.""",
            children =
                Html.div [
                    match dialog |> Option.map _.Registration.leaveAction with
                    | Some(HandOver action) ->
                        Html.p action.description

                        match dialog |> Option.bind _.Blocked with
                        | Some reason ->
                            Html.p [
                                prop.role "alert"
                                prop.className "swt:text-error"
                                prop.text reason
                            ]
                        | None -> ()
                    | _ -> ()
                    if dialog |> Option.exists _.SaveFailed then
                        Html.p [
                            prop.role "alert"
                            prop.className "swt:text-error"
                            prop.text
                                "Saving failed. The changes are still unsaved. The message at the top of the text page says why."
                        ]
                    if dialog |> Option.exists _.SaveRunning then
                        Html.p [
                            prop.role "alert"
                            prop.className "swt:text-error"
                            prop.text "A save is still running. Wait until it finishes, then choose again."
                        ]
                ],
            footer =
                Html.div [
                    prop.className "swt:flex swt:gap-2 swt:w-full"
                    prop.children [
                        Html.button [
                            prop.className "swt:btn swt:btn-neutral"
                            prop.text "Cancel"
                            prop.disabled saving
                            prop.onClick (fun _ -> finish false)
                        ]
                        Html.button [
                            prop.className "swt:btn swt:ml-auto"
                            prop.text "Discard"
                            prop.disabled saving
                            prop.onClick (fun _ -> discard ())
                        ]
                        match dialog |> Option.map _.Registration.leaveAction with
                        | Some(HandOver action) ->
                            Html.button [
                                prop.className "swt:btn swt:btn-primary"
                                prop.text action.label
                                prop.disabled (dialog |> Option.exists _.Blocked.IsSome)
                                prop.onClick (fun _ -> handOver ())
                            ]
                        | _ ->
                            Html.button [
                                prop.className "swt:btn swt:btn-primary"
                                prop.text (if saving then "Saving..." else "Save")
                                prop.disabled saving
                                prop.onClick (fun _ -> save ())
                            ]
                    ]
                ]
        )

    controller, React.Fragment [ leaveElement; pushErrorElement ]
