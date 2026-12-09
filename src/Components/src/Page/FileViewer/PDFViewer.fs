namespace Arcitisa.Components.Page.FileViewer

open Feliz
open Fable.Core.JsInterop
open Fable.Core
open Arcitisa.Components.JsBindings
open Arcitisa.Components.Primitive
open Arcitisa.Components.Primitive.LoadingSpinner

module private PDFData =

    [<Emit("new Uint8Array([...atob($0)].map(c => c.charCodeAt(0)))")>]
    let fromBase64 (value: string) : obj = jsNative

    [<Emit("URL.createObjectURL(new Blob([$0], { type: 'application/pdf' }))")>]
    let createUrl (data: obj) : string = jsNative

[<Erase; Mangle(false)>]
type PDFViewer =
    [<ReactComponent(true)>]
    static member Main(filehtml, _path: string) =
        // None while loading.
        let pdfUrl, setPdfUrl = React.useState<string option> (None)

        React.useEffect (
            (fun () ->
                let url = PDFData.createUrl (PDFData.fromBase64 filehtml)

                setPdfUrl (Some url)
                fun () -> Dom.revokeObjectUrl url
            ),
            [| box filehtml |]
        )

        Html.div [
            prop.className "swt:w-full"
            prop.children [
                match pdfUrl with
                | Some url -> Html.iframe [ prop.src url; prop.className "swt:w-full swt:h-full" ]
                | None -> LoadingSpinner.LoadingSpinner("Loading PDF", size = DaisyuiSize.XL)
            ]
        ]
