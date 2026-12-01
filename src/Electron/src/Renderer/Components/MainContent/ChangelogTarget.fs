module Renderer.Components.MainContent.ChangelogTarget

open Feliz
open Renderer.Components.MainContent.ClosablePage

let private fetchReleases () =
    Arcitisa.Components.Api.GitHubReleases.loadAll Arcitisa.Electron.Shared.IPCTypes.arcitisaReleaseRepository

[<ReactComponent(true)>]
let ChangelogTarget (version: string) =
    ClosablePage("Close changelog", Arcitisa.Components.Page.Changelog.Changelog.Changelog(fetchReleases, version))
