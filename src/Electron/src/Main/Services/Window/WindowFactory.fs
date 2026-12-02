/// Creates and loads the app's BrowserWindow and keeps links and navigation out of it.
module Main.Services.Window.WindowFactory

open System
open Fable.Electron
open Fable.Core
open Fable.Core.JsInterop
open Main
open Main.Bindings
open Node.Api

/// True for the URLs that go to the system handler. Only http, https and mailto URLs pass. The caller drops every
/// other URL, for example a relative Markdown link that resolved against the app's file: URL. In development the app
/// runs on an http URL, so its own URLs pass this check too.
let isExternalUrlAllowed (url: string) : bool =
    [ "http:"; "https:"; "mailto:" ]
    |> List.exists (fun scheme -> url.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))

let createWindow () =
    printfn "[ARCitISA] Creating new window"
    let screenSize = screen.getPrimaryDisplay().workAreaSize

    let windowIconPath = Helper.Assets.getIcon ()

    let mainWindowOptions =
        BrowserWindowConstructorOptions(
            title = Arcitisa.Electron.Shared.ApplicationVersion.windowTitle None,
            icon = (windowIconPath |> U2.Case2),
            width = int screenSize.width,
            height = int screenSize.height,
            show = false,
            webPreferences =
                WebPreferences(preload = path.join (__dirname, "preload.fs.js"), zoomFactor = UiSettings.getScale ())
        )

    let window = BrowserWindow(mainWindowOptions)

    UiSettings.registerWindow window

    // Prevent links from opening new Electron windows
    window.webContents.setWindowOpenHandler (fun details ->
        if isExternalUrlAllowed details.url then
            Fable.Electron.Main.shell.openExternal details.url |> Promise.start

        WindowOpenHandlerResponse(Enums.Types.WindowOpenHandlerResponse.Action.Deny)
    )

    // Prevent navigation inside current Electron window
    window.webContents.onWillNavigate (fun event url _ _ _ _ ->
        let currentUrl = window.webContents.getURL ()

        if url <> currentUrl then
            event.preventDefault ()

            if isExternalUrlAllowed url then
                Fable.Electron.Main.shell.openExternal url |> Promise.start
    )

    // A reload starts a renderer that knows none of the diff handles the old one opened.
    let windowId = window.id

    window.webContents.onDidNavigate (fun _ _ _ _ -> Main.VersionControl.TextDiffHandles.windowReloaded windowId)

    window

let loadWindow (window: BrowserWindow) = promise {
    if isNullOrUndefined MAIN_WINDOW_VITE_DEV_SERVER_URL then
        do! window.loadFile (path.join (__dirname, $"../renderer/{MAIN_WINDOW_VITE_NAME}/index.html"))
    else
        window.webContents.openDevTools Enums.WebContents.OpenDevTools.Options.Mode.Right
        do! window.loadURL MAIN_WINDOW_VITE_DEV_SERVER_URL

    window.show ()
}
