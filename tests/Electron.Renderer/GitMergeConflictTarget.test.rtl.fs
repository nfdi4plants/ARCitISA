module ElectronRenderer.GitMergeConflictTargetRtlTests

open Browser.Types
open Fable.Core
open Feliz
open Arcitisa.Components
open Renderer.Components.LeaveGuard
open Renderer.Components.MainContent
open Renderer.Context.FileStateContext
open Renderer.Context.GitStateContext
open Renderer.Context.GitWorkflow
open Renderer.Context.LeaveGuardContext
open Renderer.Context.PageStateContext
open Renderer.Types
open Vitest

Vitest.afterEach (fun () -> RTL.cleanup ())

/// jsdom has no ResizeObserver, and the page's toolbar hooks need one to mount.
[<Emit("globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} }")>]
let private stubResizeObserver () : unit = jsNative

stubResizeObserver ()

let rec private waitUntil (predicate: unit -> bool, attempts: int) = promise {
    if predicate () then
        return ()
    elif attempts <= 0 then
        failwith "Timed out waiting."
    else
        do! Promise.sleep 5
        return! waitUntil (predicate, attempts - 1)
}

let private conflictText = "<<<<<<< HEAD\nours\n=======\ntheirs\n>>>>>>> other\n"

let private pageOf (content: string) : VersionControlConflictPage = {
    Path = "a.txt"
    ConflictContent = content
    Handle = { SessionId = "s"; Version = "1" }
    WorkspaceVersion = "w"
}

[<ReactComponent>]
let private Harness (pages: ResizeArray<PageState option>, update: GitState -> GitState, child: ReactElement) =
    let fileState = useFileStateCtx ()
    let git = useGitStateCtx ()
    let leaveGuard, dialog = useLeaveGuard ()

    let pageState: StateContext<PageState option> = {
        state = Some PageState.UnknownPage
        setState = fun page -> pages.Add page
    }

    FileStateCtx.Provider(
        fileState,
        PageStateCtx.Provider(
            pageState,
            GitStateCtx.Provider(
                { git with state = update git.state },
                LeaveGuardCtx.Provider(leaveGuard, React.Fragment [ child; dialog ])
            )
        )
    )

let private render (content: string) (update: GitState -> GitState) =
    let pages = ResizeArray<PageState option>()

    RTL.render (Harness(pages, update, GitMergeConflictTarget.Main(pageOf content)))
    |> ignore

    pages

let private editor () =
    RTL.screen.getByTestId "renderer-git-merge-resolved-editor" :?> HTMLTextAreaElement

let private button label =
    RTL.screen.getByRole ("button", ByRoleOptions(name = Text label)) :?> HTMLButtonElement

/// The renderer tests have no preload bridge, so reporting the dirty state fails and opens a notice that makes the
/// other dialogs inert. The test closes it first.
let private edit () = promise {
    RTL.fireEvent.change (editor (), {| target = {| value = "edited\n" |} |})
    do! waitUntil ((fun () -> (RTL.screen.queryByRole ("button", ByRoleOptions(name = Text "OK"))).IsSome), 200)
    RTL.fireEvent.click (button "OK")
}

let private isLocked (element: HTMLElement) = element.matches ":disabled"

Vitest.test (
    "unchanged text closes without a dialog",
    fun () -> promise {
        let pages = render conflictText id

        RTL.fireEvent.click (button "Close")
        do! waitUntil ((fun () -> pages.Count > 0), 200)

        Vitest.expect(pages.[0].IsNone).toBe true
        Vitest.expect((RTL.screen.queryByText "a.txt has unsaved changes.").IsNone).toBe true
    }
)

Vitest.test (
    "edited text asks first, Cancel keeps the text and Discard closes",
    fun () -> promise {
        let pages = render conflictText id
        do! edit ()
        RTL.fireEvent.click (button "Close")
        do! waitUntil ((fun () -> (RTL.screen.queryByText "a.txt has unsaved changes.").IsSome), 200)

        Vitest.expect(pages.Count).toBe 0
        RTL.fireEvent.click (button "Cancel")
        do! waitUntil ((fun () -> (RTL.screen.queryByText "a.txt has unsaved changes.").IsNone), 200)

        Vitest.expect((editor ()).value).toBe "edited\n"
        Vitest.expect(pages.Count).toBe 0

        RTL.fireEvent.click (button "Close")
        do! waitUntil ((fun () -> (RTL.screen.queryByText "a.txt has unsaved changes.").IsSome), 200)
        RTL.fireEvent.click (button "Discard")
        do! waitUntil ((fun () -> pages.Count > 0), 200)

        Vitest.expect(pages.[0].IsNone).toBe true
    }
)

Vitest.test (
    "conflict content with CRLF line endings starts clean",
    fun () -> promise {
        let pages = render "one\r\ntwo\r\n" id

        Vitest.expect((editor ()).value).toBe "one\ntwo\n"
        RTL.fireEvent.click (button "Close")
        do! waitUntil ((fun () -> pages.Count > 0), 200)

        Vitest.expect((RTL.screen.queryByText "a.txt has unsaved changes.").IsNone).toBe true
    }
)

Vitest.test (
    "the controls are locked while this path is confirmed and open for other Git operations",
    fun () -> promise {
        render
            conflictText
            (fun state -> {
                state with
                    MergeResolutionPendingPath = Some "a.txt"
            })
        |> ignore

        Vitest.expect(isLocked (editor ())).toBe true
        Vitest.expect(isLocked (button "Take current")).toBe true
        RTL.cleanup ()

        render
            conflictText
            (fun state -> {
                state with
                    BusyOperation = Some GitBusyOperation.Refreshing
            })
        |> ignore

        Vitest.expect(isLocked (editor ())).toBe false
        Vitest.expect(isLocked (button "Take current")).toBe false
    }
)
