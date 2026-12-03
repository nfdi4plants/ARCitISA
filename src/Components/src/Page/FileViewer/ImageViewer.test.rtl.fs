module internal Arcitisa.Components.Page.FileViewer.ImageViewerRtlTests

open Browser.Types
open Browser.Dom
open Vitest

let private content =
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII="

let private otherContent = "R0lGODlhAQABAAAAACwAAAAAAQABAAA="

let private largeContent = window.btoa (String.replicate 3072 "a")

let private image () =
    RTL.screen.getByAltText "Image preview" :?> HTMLImageElement

let private metadata (rendered: RenderResult) =
    rendered.container.querySelector("pre").textContent

Vitest.afterEach (fun () -> RTL.cleanup ())

Vitest.test (
    "shows the content as a data URL image",
    fun () ->
        RTL.render (ImageViewer.Main("image/png", content, "a.png")) |> ignore

        Vitest.expect((image ()).getAttribute "src").toBe ("data:image/png;base64," + content)
)

Vitest.test (
    "lists the file in the metadata",
    fun () ->
        let rendered = RTL.render (ImageViewer.Main("image/png", largeContent, "a.png"))

        Vitest.expect(metadata rendered).toContain "File: a.png"
        Vitest.expect(metadata rendered).toContain "MIME type: image/png"
        Vitest.expect(metadata rendered).toContain "File size: 3 kB"
)

Vitest.test (
    "a broken image shows an error until other content arrives",
    fun () ->
        let rendered = RTL.render (ImageViewer.Main("image/png", content, "a.png"))

        RTL.fireEvent.custom ("error", image ())
        Vitest.expect(RTL.screen.getByRole("alert").textContent).toBe "This file is broken or corrupted."

        rendered.rerender (ImageViewer.Main("image/gif", otherContent, "a.gif"))
        Vitest.expect(RTL.screen.queryByRole("alert").IsNone).toBe true
)

Vitest.test (
    "content that is not base64 renders and shows the error",
    fun () ->
        RTL.render (ImageViewer.Main("image/png", "%%%", "a.png")) |> ignore

        RTL.fireEvent.custom ("error", image ())
        Vitest.expect(RTL.screen.getByRole("alert").textContent).toBe "This file is broken or corrupted."
)

Vitest.test (
    "new content does not show the dimensions of the old content",
    fun () ->
        let rendered = RTL.render (ImageViewer.Main("image/png", content, "a.png"))

        RTL.fireEvent.custom ("load", image ())
        Vitest.expect(metadata rendered).toContain "Dimensions:"

        rendered.rerender (ImageViewer.Main("image/gif", otherContent, "a.png"))
        Vitest.expect(metadata rendered).not.toContain "Dimensions:"
)

Vitest.test (
    "additional info belongs to the shown content",
    fun () -> promise {
        let rendered = RTL.render (ImageViewer.Main("image/png", content, "a.png"))
        do! RTL.waitFor (fun () -> Vitest.expect(metadata rendered).toContain "Additional info:")

        rendered.rerender (ImageViewer.Main("image/jpeg", content, "a.png"))
        do! RTL.waitFor (fun () -> Vitest.expect(metadata rendered).toContain "Additional info:")

        rendered.rerender (ImageViewer.Main("image/gif", otherContent, "a.png"))
        Vitest.expect(metadata rendered).not.toContain "Additional info:"
    }
)
