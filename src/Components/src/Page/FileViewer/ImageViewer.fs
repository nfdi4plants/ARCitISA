namespace Arcitisa.Components.Page.FileViewer

open Feliz
open Fable.Core
open Fable.Core.JsInterop
open Arcitisa.Components.Composite.EditorToolbar

module private ImageMetadata =

    type Dimensions = {
        ImageUrl: string
        Width: int
        Height: int
    }

    [<Import("parse", "exifr")>]
    let parse (dataUrl: string) : JS.Promise<obj> = jsNative

    [<Emit("JSON.stringify($0, null, 2)")>]
    let stringify (value: obj) : string = jsNative

    [<Emit("$0 === undefined || $0 === null")>]
    let isEmpty (value: obj) : bool = jsNative

    [<Emit("$0.target.naturalWidth")>]
    let naturalWidth (event: Browser.Types.Event) : int = jsNative

    [<Emit("$0.target.naturalHeight")>]
    let naturalHeight (event: Browser.Types.Event) : int = jsNative

[<Erase; Mangle(false)>]
type ImageViewer =
    /// <summary>Shows an image file from its base64 content, with its metadata below.</summary>
    /// <param name="onClose">Shows a toolbar with a close button above the image. The host decides what closing means.</param>
    [<ReactComponent(true)>]
    static member Main(filetype: string, base64Content: string, path: string, ?onClose: unit -> unit) =
        let imageUrl =
            React.useMemo (
                (fun () -> "data:" + filetype + ";base64," + base64Content),
                [| box filetype; box base64Content |]
            )

        let failedImageUrl, setFailedImageUrl = React.useState<string option> (None)
        // Each value is kept with the imageUrl it belongs to and shown only for the current one.
        let exifState, setExifState = React.useState<(string * string) option> (None)

        let dimensionsState, setDimensionsState =
            React.useState<ImageMetadata.Dimensions option> (None)

        let exifMetadata =
            exifState |> Option.filter (fun (url, _) -> url = imageUrl) |> Option.map snd

        let dimensions =
            dimensionsState
            |> Option.filter (fun value -> value.ImageUrl = imageUrl)
            |> Option.map (fun value -> value.Width, value.Height)

        let fileSize = Helper.Base64.byteLength base64Content / 1024

        React.useEffect (
            (fun () ->
                // A parse that finishes after the content changed or the viewer closed must not set state.
                let cancelled = ref false

                promise {
                    try
                        let! parsedMetadata = ImageMetadata.parse imageUrl

                        if not cancelled.Value then
                            if ImageMetadata.isEmpty parsedMetadata then
                                setExifState (Some(imageUrl, "No additional info found."))
                            else
                                setExifState (Some(imageUrl, ImageMetadata.stringify parsedMetadata))
                    with ex ->
                        if not cancelled.Value then
                            setExifState (Some(imageUrl, $"No additional info available: {ex.Message}"))
                }
                |> Promise.start

                { new System.IDisposable with
                    member _.Dispose() = cancelled.Value <- true
                }
            ),
            [| box imageUrl |]
        )

        Html.div [
            prop.className "swt:w-full swt:h-full swt:min-h-0 swt:flex swt:flex-col"
            prop.children [
                match onClose with
                | Some close -> EditorToolbar.EditorToolbar(ariaLabel = "Image file", onClose = close)
                | None -> Html.none

                Html.div [
                    prop.className
                        "swt:w-full swt:min-h-0 swt:flex-1 swt:flex swt:flex-col swt:items-center swt:overflow-auto swt:p-4"
                    prop.children [
                        Html.div [
                            prop.className
                                "swt:flex swt:min-h-0 swt:w-full swt:flex-1 swt:flex-col swt:items-center swt:justify-center swt:gap-2"
                            prop.children [
                                Html.img [
                                    prop.src imageUrl
                                    prop.alt "Image preview"
                                    prop.className "swt:max-h-full swt:max-w-full swt:object-contain"
                                    prop.onLoad (fun event ->
                                        setDimensionsState (
                                            Some {
                                                ImageUrl = imageUrl
                                                Width = ImageMetadata.naturalWidth event
                                                Height = ImageMetadata.naturalHeight event
                                            }
                                        )
                                    )
                                    prop.onError (fun (_: Browser.Types.Event) -> setFailedImageUrl (Some imageUrl))
                                ]
                                if failedImageUrl = Some imageUrl then
                                    Html.div [
                                        prop.role.alert
                                        prop.className "swt:badge swt:badge-error swt:text-error-content"
                                        prop.text "This file is broken or corrupted."
                                    ]
                            ]

                        ]
                        Html.div [
                            prop.className "swt:w-full swt:max-w-full swt:rounded swt:bg-base-200 swt:p-3"
                            prop.children [
                                Html.p [
                                    prop.className "swt:font-bold swt:text-lg"
                                    prop.text "Metadata"
                                ]
                                Html.pre [
                                    prop.className "swt:max-h-[50vh] swt:overflow-auto swt:whitespace-pre-wrap"
                                    prop.text (
                                        [
                                            Some $"File: {path}"
                                            Some $"MIME type: {filetype}"
                                            Some $"File size: {fileSize} kB"
                                            dimensions
                                            |> Option.map (fun (width, height) ->
                                                $"Dimensions: {width} x {height} pixels"
                                            )
                                            exifMetadata |> Option.map (fun value -> $"Additional info:\n{value}")
                                        ]
                                        |> List.choose id
                                        |> String.concat "\n"
                                    )
                                ]
                            ]
                        ]
                    ]
                ]
            ]
        ]
