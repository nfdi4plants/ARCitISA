namespace Arcitisa.Components.Page.FileViewer

open Feliz
open Fable.Core.JsInterop
open Fable.Core
open Arcitisa.Components.Primitive
open Arcitisa.Components.Primitive.LoadingSpinner
open Arcitisa.Components.Composite.EditorToolbar

module private PDFData =

    [<Emit("new Uint8Array([...atob($0)].map(c => c.charCodeAt(0)))")>]
    let fromBase64 (value: string) : obj = jsNative

    [<Emit("URL.createObjectURL(new Blob([$0], { type: 'application/pdf' }))")>]
    let createUrl (data: obj) : string = jsNative

    [<Emit("URL.revokeObjectURL($0)")>]
    let revokeUrl (url: string) : unit = jsNative

[<Erase; Mangle(false)>]
type PDFViewer =
    /// <summary>Shows a PDF file from its base64 content.</summary>
    /// <param name="onClose">Shows a toolbar with a close button above the PDF. The host decides what closing means.</param>
    [<ReactComponent(true)>]
    static member Main(filehtml, _path: string, ?onClose: unit -> unit) =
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
            prop.className "swt:w-full swt:h-full swt:min-h-0 swt:flex swt:flex-col"
            prop.children [
                match onClose with
                | Some close -> EditorToolbar.EditorToolbar(ariaLabel = "PDF file", onClose = close)
                | None -> Html.none

                match pdfUrl with
                | Some(Ok url) ->
                    Html.iframe [
                        prop.src url
                        prop.className "swt:w-full swt:min-h-0 swt:flex-1"
                    ]
                | Some(Error _) ->
                    Html.div [
                        prop.role.alert
                        prop.className "swt:badge swt:badge-error swt:text-error-content"
                        prop.text "This file is broken or corrupted."
                    ]
                | None -> LoadingSpinner.LoadingSpinner("Loading PDF", size = DaisyuiSize.XL)
            ]
        ]
