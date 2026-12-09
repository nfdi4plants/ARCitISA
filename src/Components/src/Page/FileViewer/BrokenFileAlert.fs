namespace Arcitisa.Components.Page.FileViewer

open Feliz
open Fable.Core

[<Erase; Mangle(false)>]
type BrokenFileAlert =
    /// The error the file viewers show for content they cannot decode.
    [<ReactComponent>]
    static member BrokenFileAlert() =
        Html.div [
            prop.role.alert
            prop.className "swt:badge swt:badge-error swt:text-error-content"
            prop.text "This file is broken or corrupted."
        ]
