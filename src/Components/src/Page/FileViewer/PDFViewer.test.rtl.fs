module internal Arcitisa.Components.Page.FileViewer.PDFViewerRtlTests

open Browser.Types
open Fable.Core
open Vitest

[<Global("URL")>]
let private urlStatics: obj = jsNative

let private spyOnRevoke () =
    Vitest.vi.spyOn (urlStatics, "revokeObjectURL")

let private frameOf (rendered: RenderResult) =
    rendered.container.querySelector "iframe" :?> HTMLIFrameElement

let private content = "JVBERi0xLjQK"

Vitest.afterEach (fun () ->
    RTL.cleanup ()
    Vitest.vi.restoreAllMocks ()
)

Vitest.test (
    "with onClose the viewer has a Close file button that runs onClose",
    fun () ->
        let mutable closed = 0

        RTL.render (PDFViewer.Main(content, "a.pdf", onClose = (fun () -> closed <- closed + 1)))
        |> ignore

        let button =
            RTL.screen.getByRole ("button", ByRoleOptions(name = Text "Close file")) :?> HTMLButtonElement

        RTL.fireEvent.click button
        Vitest.expect(closed).toBe 1
)

Vitest.test (
    "without onClose the viewer has no Close file button",
    fun () ->
        RTL.render (PDFViewer.Main(content, "a.pdf")) |> ignore

        Vitest.expect(RTL.screen.queryByRole("button", ByRoleOptions(name = Text "Close file")).IsNone).toBe true
)

Vitest.test (
    "shows the PDF in a frame from an object URL",
    fun () ->
        let rendered = RTL.render (PDFViewer.Main(content, "a.pdf"))

        Vitest.expect((frameOf rendered).src).toContain "blob:"
)

Vitest.test (
    "revokes the object URL when it unmounts",
    fun () ->
        let spy = spyOnRevoke ()
        let rendered = RTL.render (PDFViewer.Main(content, "a.pdf"))
        let url = (frameOf rendered).src

        Vitest.expect(spy).not.toHaveBeenCalled ()

        rendered.unmount ()

        Vitest.expect(spy).toHaveBeenCalledWith [| box url |]
)

Vitest.test (
    "new content gets a new object URL and revokes the old one",
    fun () ->
        let spy = spyOnRevoke ()
        let rendered = RTL.render (PDFViewer.Main(content, "a.pdf"))
        let oldUrl = (frameOf rendered).src

        rendered.rerender (PDFViewer.Main("JVBERi0xLjUK", "a.pdf"))

        let newUrl = (frameOf rendered).src
        Vitest.expect(newUrl).not.toBe oldUrl
        Vitest.expect(spy).toHaveBeenCalledWith [| box oldUrl |]
        Vitest.expect(spy).not.toHaveBeenCalledWith [| box newUrl |]
)
