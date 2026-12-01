module ElectronRenderer.ClosablePageRtlTests

open Browser.Types
open Feliz
open Renderer.Components.MainContent.ClosablePage
open Renderer.Context.FileStateContext
open Renderer.Context.PageStateContext
open Renderer.Types
open Arcitisa.Components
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

let private button (name: string) =
    RTL.screen.getByRole ("button", ByRoleOptions(name = Text name)) :?> HTMLButtonElement

/// Provides a page state and a selection setter that record what the page under test does.
[<ReactComponent>]
let private Harness (pages: ResizeArray<PageState option>, selections: ResizeArray<ArcSelection>, child: ReactElement) =
    let fileState = useFileStateCtx ()

    let pageState: StateContext<PageState option> = {
        state = Some PageState.UnknownPage
        setState = fun page -> pages.Add page
    }

    let fileController: FileStateController = {
        fileState with
            setSelection = fun selection -> selections.Add selection
    }

    FileStateCtx.Provider(fileController, PageStateCtx.Provider(pageState, child))

Vitest.test (
    "ClosablePage shows its content and its close button empties the page",
    fun () ->
        let pages = ResizeArray<PageState option>()

        RTL.render (Harness(pages, ResizeArray(), ClosablePage("Close settings", Html.p "Body")))
        |> ignore

        Vitest.expect(RTL.screen.getByText("Body").textContent).toBe "Body"
        RTL.fireEvent.click (button "Close settings")

        Vitest.expect(pages.Count).toBe 1
        Vitest.expect(pages.[0].IsNone).toBe true
)

Vitest.test (
    "ClosableFilePage has a Close file button that clears the selection and empties the page",
    fun () -> promise {
        let pages = ResizeArray<PageState option>()
        let selections = ResizeArray<ArcSelection>()

        RTL.render (Harness(pages, selections, ClosableFilePage("File", Html.p "Body")))
        |> ignore

        RTL.fireEvent.click (button "Close file")
        do! waitUntil ((fun () -> pages.Count > 0), 200)

        Vitest.expect(selections.Count).toBe 1
        Vitest.expect(selections.[0] = ArcSelection.empty).toBe true
        Vitest.expect(pages.[0].IsNone).toBe true
    }
)
