namespace Arcitisa.Components.Page.FileViewer

open Feliz
open Fable.Core.JsInterop
open Fable.Core
open Arcitisa.Components.Primitive
open Arcitisa.Components.Primitive.LoadingSpinner
open Arcitisa.Components.Composite.EditorToolbar

module private PDFData =

    [<Emit("atob($0).length")>]
    let byteLength (base64Content: string) : int = jsNative

    [<Emit("new Uint8Array([...atob($0)].map(c => c.charCodeAt(0)))")>]
    let fromBase64 (value: string) : obj = jsNative

    [<Emit("URL.createObjectURL(new Blob([$0], { type: 'application/pdf' }))")>]
    let createUrl (data: obj) : string = jsNative

    [<Emit("URL.revokeObjectURL($0)")>]
    let revokeUrl (url: string) : unit = jsNative

[<Erase; Mangle(false)>]
type PDFViewer =
    /// <summary>Shows a PDF file from its base64 content.</summary>
    /// <param name="onClose">Shows a toolbar with a Close file button above the PDF. The host decides what closing means.</param>
    [<ReactComponent(true)>]
    static member Main(filehtml, _path: string, ?onClose: unit -> unit) =
        let pdfUrl, setPdfUrl = React.useState<string option> (None)

        React.useEffect (
            (fun () ->
                let data = PDFData.fromBase64 filehtml
                let url = PDFData.createUrl data

                setPdfUrl (Some url)
                fun () -> PDFData.revokeUrl url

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
                | Some url ->
                    Html.iframe [
                        prop.src url
                        prop.className "swt:w-full swt:min-h-0 swt:flex-1"
                    ]

                | None -> LoadingSpinner.LoadingSpinner("Loading PDF", size = DaisyuiSize.XL)
            ]
        ]
