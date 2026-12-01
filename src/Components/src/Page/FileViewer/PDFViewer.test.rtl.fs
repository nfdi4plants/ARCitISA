module internal Arcitisa.Components.Page.FileViewer.PDFViewerRtlTests

open Browser.Types
open Vitest

let private content = "JVBERi0xLjQK"

Vitest.afterEach (fun () -> RTL.cleanup ())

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
