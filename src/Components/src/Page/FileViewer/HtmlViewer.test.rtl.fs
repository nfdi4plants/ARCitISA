module internal Arcitisa.Components.Page.FileViewer.HtmlViewerRtlTests

open Browser.Types
open Browser.Dom
open Vitest

let private content = "PHA+SGk8L3A+"

let private largeContent = window.btoa (String.replicate 3072 "a")

let private metadata (rendered: RenderResult) =
    rendered.container.querySelector("pre").textContent

Vitest.afterEach (fun () -> RTL.cleanup ())

Vitest.test (
    "with onClose the viewer has a Close file button that runs onClose",
    fun () ->
        let mutable closed = 0

        RTL.render (HtmlViewer.Main(content, "a.html", onClose = (fun () -> closed <- closed + 1)))
        |> ignore

        let button =
            RTL.screen.getByRole ("button", ByRoleOptions(name = Text "Close file")) :?> HTMLButtonElement

        RTL.fireEvent.click button
        Vitest.expect(closed).toBe 1
)

Vitest.test (
    "without onClose the viewer has no Close file button",
    fun () ->
        RTL.render (HtmlViewer.Main(content, "a.html")) |> ignore

        Vitest.expect(RTL.screen.queryByRole("button", ByRoleOptions(name = Text "Close file")).IsNone).toBe true
)

Vitest.test (
    "shows the decoded page in a sandboxed frame",
    fun () ->
        RTL.render (HtmlViewer.Main(content, "a.html")) |> ignore

        let frame = RTL.screen.getByTitle "HTML preview"

        Vitest.expect(frame.getAttribute "srcdoc").toContain """<base href="about:srcdoc"><p>Hi</p>"""
        Vitest.expect(frame.getAttribute "sandbox").toBe "allow-scripts"
)

Vitest.test (
    "lists the file in the metadata",
    fun () ->
        let rendered = RTL.render (HtmlViewer.Main(largeContent, "a.html"))
        let text = metadata rendered

        Vitest.expect(text).toContain "File: a.html"
        Vitest.expect(text).toContain "MIME type: text/html"
        Vitest.expect(text).toContain "File size: 3 kB"
)
