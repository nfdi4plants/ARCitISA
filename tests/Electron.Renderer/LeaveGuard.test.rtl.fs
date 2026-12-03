module ElectronRenderer.LeaveGuardRtlTests

open Browser.Types
open Fable.Core
open Feliz
open Renderer.Components.LeaveGuard
open Renderer.Context.LeaveGuardContext
open Vitest

Vitest.afterEach (fun () -> RTL.cleanup ())

let rec private waitUntil (predicate: unit -> bool, attempts: int) = promise {
    if predicate () then
        return ()
    elif attempts <= 0 then
        failwith "Timed out waiting."
    else
        do! Promise.sleep 5
        return! waitUntil (predicate, attempts - 1)
}

[<ReactComponent>]
let private Harness (expose: LeaveGuardController -> unit) =
    let controller, dialog = useLeaveGuard ()
    expose controller
    dialog

let private renderGuard () =
    let controllers = ResizeArray<LeaveGuardController>()
    RTL.render (Harness controllers.Add) |> ignore
    controllers.[0]

let private findButton label =
    RTL.screen.queryByRole ("button", ByRoleOptions(name = Text label))

let private button label =
    RTL.screen.getByRole ("button", ByRoleOptions(name = Text label)) :?> HTMLButtonElement

let private registration (action: LeaveAction) : LeaveGuardRegistration = {
    documentPath = None
    displayName = "a.txt"
    isDirty = fun () -> true
    leaveAction = action
    isSaving = fun () -> false
    discard = ignore
    onRemovedFromDisk = ignore
}

let private handOver (blockedReason: unit -> string option) (runs: ResizeArray<string>) =
    HandOver {
        label = "Confirm Merge"
        description = "Confirm Merge continues the merge. You stay on this page."
        blockedReason = blockedReason
        run = fun () -> runs.Add "run"
    }

/// The renderer tests have no preload bridge, so reporting the dirty state fails and opens a notice that makes the
/// other dialogs inert. This marks the page dirty and closes that notice.
let private markDirty (controller: LeaveGuardController) = promise {
    controller.setDirty true
    do! waitUntil ((fun () -> (findButton "OK").IsSome), 200)
    RTL.fireEvent.click (button "OK")
    do! waitUntil ((fun () -> (findButton "OK").IsNone), 200)
}

/// Registers, marks the page dirty and opens the dialog. Returns the pending navigation in an array, because a
/// promise returned from a promise would be awaited here.
let private openDialog (controller: LeaveGuardController) (registered: LeaveGuardRegistration) = promise {
    controller.register registered |> ignore
    do! markDirty controller
    let navigation = controller.confirmLeave ()
    do! waitUntil ((fun () -> (findButton "Cancel").IsSome), 200)
    return [| navigation |]
}

Vitest.test (
    "a hand-over runs once, resolves the navigation false and keeps the page dirty",
    fun () -> promise {
        let controller = renderGuard ()
        let runs = ResizeArray<string>()
        let! navigations = openDialog controller (registration (handOver (fun () -> None) runs))

        Vitest.expect(RTL.screen.getByText "Confirm Merge continues the merge. You stay on this page.").toBeTruthy ()
        RTL.fireEvent.click (button "Confirm Merge")
        let! left = navigations.[0]

        Vitest.expect(left).toBe false
        Vitest.expect(runs.Count).toBe 1
        Vitest.expect(controller.isDirty ()).toBe true
        do! waitUntil ((fun () -> (findButton "Cancel").IsNone), 200)
    }
)

Vitest.test (
    "a blocked hand-over shows the reason and disables the button",
    fun () -> promise {
        let controller = renderGuard ()
        let runs = ResizeArray<string>()
        let! navigations = openDialog controller (registration (handOver (fun () -> Some "Resolve the markers.") runs))

        Vitest.expect(RTL.screen.getByRole("alert").textContent).toBe "Resolve the markers."
        Vitest.expect((button "Confirm Merge").disabled).toBe true
        RTL.fireEvent.click (button "Cancel")
        let! left = navigations.[0]

        Vitest.expect(left).toBe false
        Vitest.expect(runs.Count).toBe 0
    }
)

Vitest.test (
    "a reason that appears after the dialog opened is shown at the click and nothing runs",
    fun () -> promise {
        let controller = renderGuard ()
        let runs = ResizeArray<string>()
        let blocked = ResizeArray<string>()

        let reason () =
            if blocked.Count > 0 then Some blocked.[0] else None

        let! navigations = openDialog controller (registration (handOver reason runs))

        Vitest.expect((button "Confirm Merge").disabled).toBe false
        blocked.Add "A Git operation is running."
        RTL.fireEvent.click (button "Confirm Merge")
        do! waitUntil ((fun () -> (RTL.screen.queryByRole "alert").IsSome), 200)

        Vitest.expect(RTL.screen.getByRole("alert").textContent).toBe "A Git operation is running."
        Vitest.expect(runs.Count).toBe 0
        Vitest.expect((findButton "Cancel").IsSome).toBe true
        RTL.fireEvent.click (button "Cancel")
        let! _ = navigations.[0]
        ()
    }
)

Vitest.test (
    "Discard drops the edits and resolves the navigation true",
    fun () -> promise {
        let controller = renderGuard ()
        let discarded = ResizeArray<string>()

        let registered = {
            registration (handOver (fun () -> None) (ResizeArray())) with
                discard = fun () -> discarded.Add "discard"
        }

        let! navigations = openDialog controller registered
        RTL.fireEvent.click (button "Discard")
        let! left = navigations.[0]

        Vitest.expect(left).toBe true
        Vitest.expect(discarded.Count).toBe 1
        Vitest.expect(controller.isDirty ()).toBe false
    }
)

Vitest.test (
    "unregistering closes the dialog and resolves the navigation false",
    fun () -> promise {
        let controller = renderGuard ()

        let unregister =
            controller.register (registration (handOver (fun () -> None) (ResizeArray())))

        do! markDirty controller
        let navigation = controller.confirmLeave ()
        do! waitUntil ((fun () -> (findButton "Cancel").IsSome), 200)

        unregister ()
        let! left = navigation

        Vitest.expect(left).toBe false
        do! waitUntil ((fun () -> (findButton "Cancel").IsNone), 200)
    }
)

Vitest.test (
    "a replaced registration closes its dialog and its old cleanup leaves the newer dialog open",
    fun () -> promise {
        let controller = renderGuard ()

        let unregisterFirst =
            controller.register (registration (handOver (fun () -> None) (ResizeArray())))

        do! markDirty controller
        let navigation = controller.confirmLeave ()
        do! waitUntil ((fun () -> (findButton "Cancel").IsSome), 200)

        controller.register (registration (handOver (fun () -> None) (ResizeArray())))
        |> ignore

        let! left = navigation

        Vitest.expect(left).toBe false
        do! waitUntil ((fun () -> (findButton "Cancel").IsNone), 200)

        let secondNavigation = controller.confirmLeave ()
        do! waitUntil ((fun () -> (findButton "Cancel").IsSome), 200)
        unregisterFirst ()

        Vitest.expect((findButton "Cancel").IsSome).toBe true
        RTL.fireEvent.click (button "Cancel")
        let! _ = secondNavigation
        ()
    }
)

Vitest.test (
    "saveForClose refuses a dirty hand-over before anything runs",
    fun () -> promise {
        let controller = renderGuard ()
        let runs = ResizeArray<string>()
        controller.register (registration (handOver (fun () -> None) runs)) |> ignore
        do! markDirty controller

        match! controller.saveForClose () with
        | Error e -> Vitest.expect(e.Message).toContain "Confirm or discard"
        | Ok() -> failwith "Expected an error."

        Vitest.expect(runs.Count).toBe 0
    }
)

Vitest.test (
    "save and leave resolves true after a saved document and stays open after a failed save",
    fun () -> promise {
        let controller = renderGuard ()
        let dirty = ResizeArray<bool>([ true ])
        let outcomes = ResizeArray<bool>([ false; true ])

        let save () = promise {
            let saved = outcomes.[0]
            outcomes.RemoveAt 0

            if saved then
                dirty.[0] <- false

            return saved
        }

        let registered = {
            registration (SaveAndLeave save) with
                isDirty = fun () -> dirty.[0]
        }

        let! navigations = openDialog controller registered
        RTL.fireEvent.click (button "Save")

        do!
            waitUntil (
                (fun () ->
                    (RTL.screen.queryByText
                        "Saving failed. The changes are still unsaved. The message at the top of the text page says why.")
                        .IsSome
                ),
                200
            )

        Vitest.expect((findButton "Cancel").IsSome).toBe true
        RTL.fireEvent.click (button "Save")
        let! left = navigations.[0]

        Vitest.expect(left).toBe true
    }
)
