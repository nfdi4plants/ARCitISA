/// The guard against losing unsaved text edits when the page, the selection or the file changes.
/// The open text document or the merge conflict page registers here, and code that would leave it asks first.
module Renderer.Context.LeaveGuardContext

open Fable.Core
open Feliz

/// A page whose unsaved edits a running process takes over, such as the confirm of a merge.
type HandOver = {
    /// The label of the dialog's primary button.
    label: string
    /// One sentence that tells the user what confirming does and that the user stays on the page.
    description: string
    /// Why the edits cannot be handed over right now, if they cannot.
    blockedReason: unit -> string option
    /// Starts the process with the edits. The dirty state stays until the page reports otherwise.
    run: unit -> unit
}

/// What the dialog's primary button does with the unsaved edits.
type LeaveAction =
    /// Saves, then leaves. Resolves true only when the document was saved and is clean.
    | SaveAndLeave of save: (unit -> JS.Promise<bool>)
    /// Hands the edits to a running process and stays.
    | HandOver of HandOver

type LeaveGuardRegistration = {
    /// ARC-relative path of the open document. None when the page is no text document.
    documentPath: string option
    /// The name the dialog shows: "{displayName} has unsaved changes."
    displayName: string
    isDirty: unit -> bool
    leaveAction: LeaveAction
    /// True while a save of the document runs.
    isSaving: unit -> bool
    /// Drops the unsaved edits. The caller leaves the page right after.
    discard: unit -> unit
    /// The file of the document is gone from disk while it has unsaved edits.
    onRemovedFromDisk: unit -> unit
}

type LeaveGuardController = {
    /// Registers the open page. The returned function unregisters it, unless a newer registration replaced it.
    register: LeaveGuardRegistration -> (unit -> unit)
    /// The editor reports every change of its dirty state here.
    setDirty: bool -> unit
    /// True when the registered document has unsaved edits.
    isDirty: unit -> bool
    /// Resolves true at once when nothing is dirty. Otherwise asks Save, Discard or Cancel. Save resolves true only
    /// when the save succeeded, Discard drops the edits and resolves true, Cancel resolves false. A hand-over page
    /// shows its own button instead of Save. It starts the process and resolves false. A request while
    /// the dialog is open resolves false. The dialog refuses Discard while a save runs.
    confirmLeave: unit -> JS.Promise<bool>
    /// True when the registered document has this path and unsaved edits.
    isDirtyDocument: string -> bool
    /// The path of the registered document, if any.
    documentPath: unit -> string option
    /// Tells the registered document that its file is gone, when the path matches.
    notifyRemoved: string -> unit
    /// Saves for "Save and Close". Ok when nothing is dirty or the save succeeded. A dirty hand-over page is an Error.
    saveForClose: unit -> JS.Promise<Result<unit, exn>>
}

module LeaveGuardContextHelper =

    /// The value without a provider: nothing is guarded.
    let passThrough: LeaveGuardController = {
        register = fun _ -> ignore
        setDirty = ignore
        isDirty = fun () -> false
        confirmLeave = fun () -> Promise.lift true
        isDirtyDocument = fun _ -> false
        documentPath = fun () -> None
        notifyRemoved = ignore
        saveForClose = fun () -> Promise.lift (Ok())
    }

let LeaveGuardCtx =
    React.createContext<LeaveGuardController> (LeaveGuardContextHelper.passThrough)

[<Hook>]
let useLeaveGuardCtx () = React.useContext LeaveGuardCtx
