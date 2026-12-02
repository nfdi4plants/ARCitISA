module Renderer.Components.MainContent.ClosablePage

open Feliz
open Renderer.Components.Helper

/// A main-area page with the close button of the file pages above it. Close works like closing a file: it clears the
/// explorer selection and empties the main area.
[<ReactComponent>]
let ClosablePage (content: ReactElement) =
    let navigation = FileNavigation.useFileNavigation ()

    Html.div [
        prop.className "swt:flex swt:size-full swt:min-h-0 swt:min-w-0 swt:flex-col"
        prop.children [
            Arcitisa.Components.Composite.EditorToolbar.EditorToolbar.EditorToolbar(
                ariaLabel = "Page",
                onClose = (fun () -> navigation.CloseFile() |> Promise.start)
            )
            Html.div [
                prop.className "swt:flex swt:flex-1 swt:min-h-0 swt:min-w-0 swt:justify-center"
                prop.children [ content ]
            ]
        ]
    ]
