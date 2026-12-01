module Renderer.Components.MainContent.UnknownPreviewTarget

open Feliz
open Renderer.Components.MainContent.ClosablePage

[<ReactComponent>]
let UnknownPreviewTarget () =
    ClosableFilePage(
        "File",
        Html.div [
            prop.className "swt:size-full swt:flex swt:justify-center swt:items-center"
            prop.children [| Html.h1 "Unknown file type" |]
        ]
    )
