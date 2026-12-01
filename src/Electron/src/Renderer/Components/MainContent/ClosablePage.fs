module Renderer.Components.MainContent.ClosablePage

open Feliz
open Renderer.Components.Helper

/// A page without a file, with a Close button above it. Close empties the main area and leaves the explorer selection
/// as it is.
[<ReactComponent>]
let ClosablePage (closeLabel: string, content: ReactElement) =
    let pageStateCtx = Renderer.Context.PageStateContext.usePageStateCtx ()

    Html.div [
        prop.className "swt:flex swt:size-full swt:min-h-0 swt:min-w-0 swt:flex-col"
        prop.children [
            Html.div [
                prop.className
                    "swt:flex swt:items-center swt:justify-end swt:shrink-0 swt:border-b swt:border-base-content/10 swt:bg-base-100 swt:px-4 swt:py-2"
                prop.children [
                    Html.button [
                        prop.type'.button
                        prop.className "swt:btn swt:btn-ghost swt:btn-sm swt:gap-2 swt:normal-case"
                        prop.ariaLabel closeLabel
                        prop.onClick (fun _ -> pageStateCtx.setState None)
                        prop.children [
                            Html.span [
                                prop.className "swt:iconify swt:fluent--dismiss-24-regular swt:size-4"
                                prop.ariaHidden true
                            ]
                            Html.span "Close"
                        ]
                    ]
                ]
            ]
            Html.div [
                prop.className "swt:flex swt:flex-1 swt:min-h-0 swt:min-w-0 swt:justify-center"
                prop.children [ content ]
            ]
        ]
    ]

/// A file page without a viewer, with the Close file button of the file viewers. Closing asks about unsaved edits and
/// clears the selection, like closing a text file.
[<ReactComponent>]
let ClosableFilePage (toolbarLabel: string, content: ReactElement) =
    let navigation = FileNavigation.useFileNavigation ()

    Html.div [
        prop.className "swt:flex swt:size-full swt:min-h-0 swt:min-w-0 swt:flex-col"
        prop.children [
            Arcitisa.Components.Composite.EditorToolbar.EditorToolbar.EditorToolbar(
                ariaLabel = toolbarLabel,
                onClose = (fun () -> navigation.CloseFile() |> Promise.start)
            )
            Html.div [
                prop.className "swt:flex swt:flex-1 swt:min-h-0 swt:min-w-0 swt:justify-center"
                prop.children [ content ]
            ]
        ]
    ]
