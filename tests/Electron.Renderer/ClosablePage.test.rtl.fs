module ElectronRenderer.ClosablePageRtlTests

open Fable.Core.JsInterop
open Feliz
open Renderer.Components.MainContent.ClosablePage
open Renderer.Components.MainContent.FileViewerTarget
open Renderer.Components.MainContent
open Renderer.Context.FileStateContext
open Renderer.Context.PageStateContext
open Renderer.Types
open Arcitisa.Components
open Vitest

Vitest.afterEach (fun () -> RTL.cleanup ())

// jsdom has no ResizeObserver, and the merge conflict page needs one to mount.
emitJsStatement () "globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} }"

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
    "ClosablePage, the file viewer page and the Git unsupported page show their content, and Close page clears the selection and empties the page",
    fun () -> promise {
        let entries = [
            {|
                Page = ClosablePage(Html.p "Body")
                Text = "Body"
            |}
            {|
                Page = FileViewerTarget(PageState.HtmlPage("PHA+SGk8L3A+", "a.html"))
                Text = "Metadata"
            |}
            {|
                Page = GitUnsupportedTarget.Main { Path = "a.bin"; Reason = None }
                Text = "Preview not available"
            |}
        ]

        for entry in entries do
            let pages = ResizeArray<PageState option>()
            let selections = ResizeArray<ArcSelection>()

            RTL.render (Harness(pages, selections, entry.Page)) |> ignore

            RTL.screen.getByText entry.Text |> ignore
            RTL.fireEvent.click (RTL.screen.getByRole ("button", ByRoleOptions(name = Text "Close page")))
            do! RTL.waitFor (fun () -> Vitest.expect(pages.Count).toBe 1)

            Vitest.expect(selections.Count).toBe 1
            Vitest.expect(selections.[0] = ArcSelection.empty).toBe true
            Vitest.expect(pages.[0].IsNone).toBe true
            RTL.cleanup ()
    }
)

Vitest.test (
    "the Git merge pages have no close button",
    fun () ->
        let version: FileChoiceVersion = {
            CandidateId = "c"
            SizeBytes = None
            IsDownloaded = None
            Revision = None
            IsDeleted = false
        }

        let choicePage: VersionControlFileChoicePage = {
            Path = "a.txt"
            Handle = { SessionId = "s"; Version = "v" }
            WorkspaceVersion = "w"
            Mine = version
            Online = version
        }

        let pagesUnderTest = [
            GitFileChoiceConflictTarget.Main choicePage
            GitMergeConflictTarget.Main {
                Path = "a.txt"
                ConflictContent = "<<<<<<< HEAD\nours\n=======\ntheirs\n>>>>>>> other\n"
                Handle = { SessionId = "s"; Version = "v" }
                WorkspaceVersion = "w"
            }
        ]

        for page in pagesUnderTest do
            let rendered = RTL.render page
            Vitest.expect(rendered.container.textContent).not.toBe ""
            Vitest.expect(RTL.screen.queryByRole("button", ByRoleOptions(name = Text "Close page")).IsNone).toBe true
            RTL.cleanup ()
)
