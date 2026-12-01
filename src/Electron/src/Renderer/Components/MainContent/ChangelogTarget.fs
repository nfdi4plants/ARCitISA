module Renderer.Components.MainContent.ChangelogTarget

open Feliz
open Renderer.Components.MainContent.ClosablePage

let private fetchReleases () =
    Swate.Components.Api.GitHubReleases.loadAll Swate.Electron.Shared.IPCTypes.swateReleaseRepository

[<ReactComponent(true)>]
let ChangelogTarget (version: string) =
    ClosablePage("Close changelog", Swate.Components.Page.Changelog.Changelog.Changelog(fetchReleases, version))
