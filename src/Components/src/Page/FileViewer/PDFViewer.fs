namespace Arcitisa.Components.Page.FileViewer

open Feliz
open Fable.Core.JsInterop
open Fable.Core
open Arcitisa.Components.Primitive
open Arcitisa.Components.Primitive.LoadingSpinner

module private PDFData =

    [<Emit("new Uint8Array([...atob($0)].map(c => c.charCodeAt(0)))")>]
    let fromBase64 (value: string) : obj = jsNative

    [<Emit("URL.createObjectURL(new Blob([$0], { type: 'application/pdf' }))")>]
    let createUrl (data: obj) : string = jsNative

    [<Emit("URL.revokeObjectURL($0)")>]
    let revokeUrl (url: string) : unit = jsNative

[<Erase; Mangle(false)>]
type PDFViewer =
    [<ReactComponent(true)>]
    static member Main(filehtml, _path: string) =
        // None while loading. atob throws on content that is not base64.
        let pdfUrl, setPdfUrl = React.useState<Result<string, string> option> (None)

        React.useEffect (
            (fun () ->
                try
                    let url = PDFData.createUrl (PDFData.fromBase64 filehtml)

                    setPdfUrl (Some(Ok url))
                    fun () -> PDFData.revokeUrl url
                with e ->
                    setPdfUrl (Some(Error e.Message))
                    ignore
            ),
            [| box filehtml |]
        )

        Html.div [
            prop.className "swt:w-full"
            prop.children [
                match pdfUrl with
                | Some(Ok url) -> Html.iframe [ prop.src url; prop.className "swt:w-full swt:h-full" ]
                | Some(Error _) ->
                    Html.div [
                        prop.role.alert
                        prop.className "swt:badge swt:badge-error swt:text-error-content"
                        prop.text "This file is broken or corrupted."
                    ]
                | None -> LoadingSpinner.LoadingSpinner("Loading PDF", size = DaisyuiSize.XL)
            ]
        ]
