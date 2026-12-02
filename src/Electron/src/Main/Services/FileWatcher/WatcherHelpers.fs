module Main.Services.FileWatcher.WatcherHelpers

open System
open System.Collections.Generic
open Fable.Electron
open Main.Bindings
open Main.Bindings.Filesystem
open Main.Services.FileWatcher.FileWatcherTypes
open Main.Bindings.Path
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.FileIOHelper
open Arcitisa.Electron.Shared.FileIOTypes

let eventNameEquals (expected: Chokidar.Events) (actual: string) =
    String.Equals(actual, expected.ToString(), StringComparison.OrdinalIgnoreCase)

/// Builds an ARC-root-relative watcher event from the raw chokidar payload.
let buildWatcherEvent (arcPath: string) (eventName: string) (path: string) =
    let normalizedPath = PathHelpers.normalizePath path
    let normalizedArcPath = PathHelpers.normalizePath arcPath

    let relativePath =
        match tryGetRepoRelativePath arcPath normalizedPath with
        | Some path -> PathHelpers.normalizePath path
        | None ->
            if PathHelpers.isSameOrDescendantPath normalizedPath normalizedArcPath then
                let prefix = normalizedArcPath + "/"

                if normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) then
                    normalizedPath.Substring(prefix.Length)
                else
                    ""
            else
                normalizedPath

    let absolutePath =
        if PathHelpers.isSameOrDescendantPath normalizedPath normalizedArcPath then
            normalizedPath
        else
            $"{normalizedArcPath}/{relativePath}" |> PathHelpers.normalizePath

    {
        EventName = eventName
        RelativePath = relativePath
        AbsolutePath = absolutePath
    }

/// The directories a batch of watcher events marks dirty, without duplicates. The parent of every event path is
/// dirty. An added directory is dirty too, because its children are new. A removed directory only dirties its parent.
let dirtyDirectoriesOfEvents (caseInsensitive: bool) (events: ArcVaultFileSystemEvent list) : string[] =
    let dirty = Dictionary<string, string>()

    let mark (path: string) =
        let key = PathKey.ofPath caseInsensitive path |> PathKey.value

        if not (dirty.ContainsKey key) then
            dirty.[key] <- PathHelpers.normalizePath path

    for event in events do
        PathHelpers.tryGetParentPath event.AbsolutePath |> Option.iter mark

        if eventNameEquals Chokidar.Events.AddDir event.EventName then
            mark event.AbsolutePath

    dirty.Values |> Seq.toArray
