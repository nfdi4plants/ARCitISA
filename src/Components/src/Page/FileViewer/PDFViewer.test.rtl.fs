module internal Arcitisa.Components.Page.FileViewer.PDFViewerRtlTests

open Browser.Types
open Fable.Core
open Vitest

[<Global("URL")>]
let private urlStatics: obj = jsNative

let private frameOf (rendered: RenderResult) =
    rendered.container.querySelector "iframe" :?> HTMLIFrameElement

let private content = "JVBERi0xLjQK"

Vitest.afterEach (fun () ->
    RTL.cleanup ()
    Vitest.vi.restoreAllMocks ()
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
        let spy = Vitest.vi.spyOn (urlStatics, "revokeObjectURL")
        let rendered = RTL.render (PDFViewer.Main(content, "a.pdf"))
        let url = (frameOf rendered).src

        Vitest.expect(spy).not.toHaveBeenCalled ()

        rendered.unmount ()

        Vitest.expect(spy).toHaveBeenCalledWith [| box url |]
)

Vitest.test (
    "new content gets a new object URL and revokes the old one",
    fun () ->
        let spy = Vitest.vi.spyOn (urlStatics, "revokeObjectURL")
        let rendered = RTL.render (PDFViewer.Main(content, "a.pdf"))
        let oldUrl = (frameOf rendered).src

        rendered.rerender (PDFViewer.Main("JVBERi0xLjUK", "a.pdf"))

        let newUrl = (frameOf rendered).src
        Vitest.expect(newUrl).not.toBe oldUrl
        Vitest.expect(spy).toHaveBeenCalledWith [| box oldUrl |]
        Vitest.expect(spy).not.toHaveBeenCalledWith [| box newUrl |]
)

Vitest.test (
    "content that is not base64 shows an error until other content arrives",
    fun () ->
        let rendered = RTL.render (PDFViewer.Main("%%%", "a.pdf"))

        Vitest.expect(RTL.screen.getByRole("alert").textContent).toBe "This file is broken or corrupted."
        Vitest.expect(rendered.container.querySelector ("iframe") = null).toBe true

        rendered.rerender (PDFViewer.Main(content, "a.pdf"))

        Vitest.expect((frameOf rendered).src).toContain "blob:"
        Vitest.expect(RTL.screen.queryByRole("alert").IsNone).toBe true
)
