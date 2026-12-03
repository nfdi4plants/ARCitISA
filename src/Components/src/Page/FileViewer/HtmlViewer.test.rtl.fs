module internal Arcitisa.Components.Page.FileViewer.HtmlViewerRtlTests

open Browser.Dom
open Vitest

let private content = "PHA+SGk8L3A+"

let private largeContent = window.btoa (String.replicate 3072 "a")

Vitest.afterEach (fun () -> RTL.cleanup ())

Vitest.test (
    "with onClose the viewer has a Close page button that runs onClose",
    fun () ->
        let mutable closed = 0

        RTL.render (HtmlViewer.Main(content, "a.html", onClose = (fun () -> closed <- closed + 1)))
        |> ignore

        RTL.fireEvent.click (RTL.screen.getByRole ("button", ByRoleOptions(name = Text "Close page")))
        Vitest.expect(closed).toBe 1
)

Vitest.test (
    "without onClose the viewer has no Close page button",
    fun () ->
        RTL.render (HtmlViewer.Main(content, "a.html")) |> ignore

        Vitest.expect(RTL.screen.queryByRole("button", ByRoleOptions(name = Text "Close page")).IsNone).toBe true
)

Vitest.test (
    "shows the decoded page in the preview frame",
    fun () ->
        RTL.render (HtmlViewer.Main(content, "a.html")) |> ignore

        Vitest.expect((RTL.screen.getByTitle "HTML preview").getAttribute "srcdoc").toContain "<p>Hi</p>"
)

Vitest.test (
    "content that is not base64 shows an error instead of a frame",
    fun () ->
        RTL.render (HtmlViewer.Main("%%%", "a.html")) |> ignore

        Vitest.expect(RTL.screen.getByRole("alert").textContent).toBe "This file is broken or corrupted."
        Vitest.expect(RTL.screen.queryByTitle("HTML preview").IsNone).toBe true
)

Vitest.test (
    "lists the file in the metadata",
    fun () ->
        let rendered = RTL.render (HtmlViewer.Main(largeContent, "a.html"))
        let text = rendered.container.querySelector("pre").textContent

        Vitest.expect(text).toContain "File: a.html"
        Vitest.expect(text).toContain "MIME type: text/html"
        Vitest.expect(text).toContain "File size: 3 kB"
)
