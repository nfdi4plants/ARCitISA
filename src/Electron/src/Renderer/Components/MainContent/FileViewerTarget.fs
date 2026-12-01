module Renderer.Components.MainContent.FileViewerTarget

open Feliz
open Renderer.Types
open Swate.Electron.Shared.FileIOTypes
open Renderer.Components.Helper

[<ReactComponent>]
let FileViewerTarget (pageState: PageState) =
    let navigation = FileNavigation.useFileNavigation ()
    let close () = navigation.CloseFile() |> Promise.start

    match pageState with
    | PageState.PDFPage(content, path) ->
        Swate.Components.Page.FileViewer.PDFViewer.Main(content, path, onClose = close)
    | PageState.ImagePage(fileType, content, path) ->
        let mimeType =
            match fileType with
            | FileContentType.PNG -> "image/png"
            | FileContentType.JPG -> "image/jpeg"
            | FileContentType.SVG -> "image/svg+xml"
            | FileContentType.GIF -> "image/gif"
            | _ -> "application/octet-stream"

        Swate.Components.Page.FileViewer.ImageViewer.Main(mimeType, content, path, onClose = close)
    | PageState.HtmlPage(content, path) ->
        Swate.Components.Page.FileViewer.HtmlViewer.Main(content, path, onClose = close)
    | _ -> Html.div [ prop.text "Unsupported file type." ]
