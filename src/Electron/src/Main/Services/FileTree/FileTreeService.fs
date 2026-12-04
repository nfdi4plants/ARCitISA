namespace Main.Services.FileTree

open Fable.Core
open Fable.Electron.Main
open Main
open Main.Bindings
open Main.IndexedFileTree
open Main.FileTreeCreator
open Main.Bindings.Filesystem
open Main.Bindings.Path
open Main.Helper.ArcErrors
open Main.Helper.WindowLog
open Main.Services.FileWatcher
open Main.Services.FileTree.FileTreeContracts
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.IPCTypes
open Arcitisa.Electron.Shared.IPCTypes.MainToRendererIpc

/// Owns the main-process file tree of one vault: the single writer with its queue, and the scans, reconciles,
/// directory loads and file stats on top of it. The vault state comes in through the context. The constructor
/// stores the window and the context and builds the writer from the given case flag. It calls no callback, because
/// the vault finishes its own setup afterwards.
type FileTreeService(window: BrowserWindow, initialCaseInsensitive: bool, context: FileTreeContext) =

    let writer =
        FileTreeWriter(
            initialCaseInsensitive,
            (fun message -> arcitisalogfn window.id "%s" message),
            (fun change ->
                match context.GetPath() with
                | Some root ->
                    // A directory that left the tree has nothing to send. Its parent is in the same change.
                    let directories =
                        change.ChangedDirectories
                        |> Array.choose (fun directory ->
                            match
                                toTreeRelativePath change.Tree.CaseInsensitive root directory,
                                change.Tree.Children directory
                            with
                            | Some relativeDirectory, Some children ->
                                let entry: FileTreeDirectoryChildrenDto = {|
                                    directoryPath = relativeDirectory
                                    children = toRendererEntries change.Tree.CaseInsensitive root children
                                |}

                                Some entry
                            | _ -> None
                        )

                    if directories.Length > 0 then
                        let update: FileTreeDirectoryUpdateDto = {|
                            treeVersion = change.TreeVersion
                            directories = directories
                        |}

                        WindowSend.send<IFileTreeRendererApi> window (fun api -> api.fileTreeDirectoryUpdate update)
                | None -> ()
            )
        )

    /// Every change of the main-process file tree runs through this writer. After a job with changes it sends
    /// one fileTreeDirectoryUpdate that lists every changed directory, parents first, with the version of the job.
    member _.Writer: FileTreeWriter = writer

    /// Queues a structural scan of the ARC folder. The scanned tree replaces the current one.
    member _.EnqueueFileTreeScan() : JS.Promise<unit> =
        match context.GetPath() with
        | Some arcPath ->
            let caseInsensitive = context.GetCaseInsensitive()
            writer.EnqueueReplace(fun () -> scanStructuralFileTreeAsync arcPath caseInsensitive)
        | None -> promise { return () }

    /// Queues one writer job that reconciles several directories, each through its nearest loaded ancestor.
    member _.EnqueueFileTreeDirectoriesReconcile(directoryPaths: string[]) : JS.Promise<unit> =
        match context.GetPath() with
        | Some arcPath ->
            writer.Enqueue(fun tree ->
                reconcileDirtyDirectoriesAsync
                    arcPath
                    tree
                    (fun directory error ->
                        arcitisalogfn
                            window.id
                            "Unable to reconcile file tree directory '%s': %s"
                            directory
                            error.Message
                    )
                    directoryPaths
            )
        | None -> promise { return () }

    /// Like EnqueueFileTreeDirectoriesReconcile, but the job runs only while the root token is still the given one.
    /// The check and the path read happen inside the writer job, so the job does nothing when the root token changed
    /// between this call and its turn in the writer.
    member internal _.EnqueueFileTreeDirectoriesReconcileIfCurrent
        (rootToken: int, directoryPaths: string[])
        : JS.Promise<unit> =
        writer.Enqueue(fun tree -> promise {
            match context.GetPath() with
            | Some arcPath when rootToken = context.GetRootToken() ->
                return!
                    reconcileDirtyDirectoriesAsync
                        arcPath
                        tree
                        (fun directory error ->
                            arcitisalogfn
                                window.id
                                "Unable to update file tree directory '%s': %s"
                                directory
                                error.Message
                        )
                        directoryPaths
            | _ -> return [||]
        })

    /// Queues a reconcile of one directory, or of its nearest loaded ancestor.
    member this.EnqueueFileTreeDirectoryReconcile(directoryPath: string) : JS.Promise<unit> =
        this.EnqueueFileTreeDirectoriesReconcile [| directoryPath |]

    /// Queues one writer job that reconciles the root and every loaded directory, from the root down.
    /// It makes no LFS call, because the renderer joins LFS state by path from the large object index. An empty tree gets a structural scan.
    member this.EnqueueFileTreeRevalidateLoaded() : JS.Promise<unit> =
        if writer.Tree.Count = 0 then
            this.EnqueueFileTreeScan()
        else
            match context.GetPath() with
            | Some arcPath ->
                writer.Enqueue(fun tree ->
                    reconcileLoadedDirectoriesAsync
                        arcPath
                        tree
                        (fun directory error ->
                            arcitisalogfn
                                window.id
                                "Unable to revalidate file tree directory '%s': %s"
                                directory
                                error.Message
                        )
                        tree.LoadedDirectories
                )
            | None -> promise { return () }

    /// True when a directory may load. A root rename or a close replaces the tree anyway.
    member private _.CanLoadDirectory =
        (context.GetPath()).IsSome && context.LifecycleAllowsDirectoryLoad()

    /// Queues one writer job over the given ARC-relative directories. Unloaded directories are skipped. After
    /// the job, a content check of the large objects in those directories runs without holding the writer.
    member _.RevalidateDirectories(relativeDirectories: string[]) : JS.Promise<unit> =
        match context.GetPath() with
        | Some arcPath when context.CanRevalidateFileTree() ->
            let absolute =
                relativeDirectories
                |> Array.map (fun relative ->
                    join [| arcPath; relative |] |> PathHelpers.normalizePathKeepingWhitespace
                )

            promise {
                do!
                    writer.Enqueue(fun tree ->
                        reconcileLoadedDirectoriesAsync
                            arcPath
                            tree
                            (fun directory error ->
                                arcitisalogfn
                                    window.id
                                    "Unable to revalidate file tree directory '%s': %s"
                                    directory
                                    error.Message
                            )
                            absolute
                    )

                context.CheckLfsContentOf relativeDirectories
                |> Promise.catch (fun error -> arcitisalogfn window.id "The lfs content check failed: %s" error.Message)
                |> Promise.start
            }
        | _ -> promise { return () }

    /// Reconciles one ARC-relative directory, loads it when it was not loaded and answers with its current
    /// children and the writer version after the job, also when nothing changed. A path outside the ARC and
    /// a missing directory are errors.
    member this.LoadDirectory(relativeDirectory: string) : JS.Promise<Result<FileTreeDirectoryUpdateDto, exn>> = promise {
        match context.GetPath() with
        | None -> return Error(arcNotOpenError ())
        | Some _ when not this.CanLoadDirectory ->
            return Error(exn "The ARC is renaming or closing. Try again in a moment.")
        | Some arcPath ->
            let absolute =
                join [| arcPath; relativeDirectory |]
                |> PathHelpers.normalizePathKeepingWhitespace

            match toTreeRelativePath (context.GetCaseInsensitive()) arcPath absolute with
            | None -> return Error(exn $"The path '{relativeDirectory}' is outside the ARC.")
            | Some relativePath ->
                let! outcome =
                    writer.EnqueueWithResult(fun tree -> promise {
                        let! changed = reconcileFileTreeDirectoryAsync arcPath tree absolute

                        match tree.Children absolute with
                        | Some children -> return changed, Ok(toRendererEntries tree.CaseInsensitive arcPath children)
                        | None -> return changed, Error(exn $"The directory '{relativePath}' does not exist.")
                    })

                match outcome with
                | Error error -> return Error error
                | Ok(Error error, _) -> return Error error
                | Ok(Ok children, treeVersion) ->
                    return
                        Ok {|
                            treeVersion = treeVersion
                            directories = [|
                                {|
                                    directoryPath = relativePath
                                    children = children
                                |}
                            |]
                        |}
    }

    /// Stats one ARC-relative file. None when it is missing or not a file.
    member _.StatFile(relativePath: string) : JS.Promise<Result<FileStatDto option, exn>> = promise {
        match context.GetPath() with
        | None -> return Error(arcNotOpenError ())
        | Some arcPath ->
            let absolute =
                join [| arcPath; relativePath |] |> PathHelpers.normalizePathKeepingWhitespace

            match
                toTreeRelativePath (context.GetCaseInsensitive()) arcPath absolute
                |> Option.filter (fun relative -> relative <> "")
            with
            | None -> return Error(exn $"The path '{relativePath}' is outside the ARC.")
            | Some _ ->
                try
                    let! stats = statAsync absolute

                    if stats.isFile () then
                        return
                            Ok(
                                Some {|
                                    sizeBytes = float stats.size
                                    mtimeMs = stats.mtimeMs
                                |}
                            )
                    else
                        return Ok None
                with error ->
                    match tryGetNodeErrorCode error with
                    | Some "ENOENT"
                    | Some "ENOTDIR" -> return Ok None
                    | _ -> return Error error
    }

    /// Tells the renderer about files that changed in place. The watcher only sees ARC structure files, so
    /// payload files never come through here. A file that cannot be stat-ed is skipped.
    member internal _.PublishFileContentChanges(events: ArcVaultFileSystemEvent list) = promise {
        match context.GetPath() with
        | None -> ()
        | Some root ->
            let changedFiles =
                events
                |> List.filter (fun event -> WatcherHelpers.eventNameEquals Chokidar.Events.Change event.EventName)
                |> List.map _.AbsolutePath
                |> List.distinctBy (PathKey.ofPath (context.GetCaseInsensitive()))

            for absolutePath in changedFiles do
                try
                    let! stats = statAsync absolutePath

                    match
                        toTreeRelativePath (context.GetCaseInsensitive()) root absolutePath
                        |> Option.filter (fun relative -> relative <> "")
                    with
                    | Some relativePath when stats.isFile () ->
                        WindowSend.send<IFileTreeRendererApi>
                            window
                            (fun api ->
                                api.fileContentChanged {|
                                    path = relativePath
                                    sizeBytes = float stats.size
                                    mtimeMs = stats.mtimeMs
                                |}
                            )
                    | _ -> ()
                with _ ->
                    ()
    }

    /// The structural file tree for the renderer pull. While the ARC initializes the snapshot is empty. The
    /// renderer pulls again when pathChange announces the installed tree.
    member this.GetFileTreeSnapshot() : JS.Promise<FileTreeSnapshotDto> = promise {
        match context.GetPath() with
        | Some arcPath when not (context.IsInitializingArc()) ->
            if writer.Tree.Count = 0 then
                do! this.EnqueueFileTreeScan()

            // Read inside the writer queue, so a job that is still running is never seen half done.
            let! outcome =
                writer.EnqueueWithResult(fun tree -> promise {
                    let entries = toRendererEntries tree.CaseInsensitive arcPath tree.Entries

                    let loaded =
                        tree.LoadedDirectories
                        |> Array.choose (toTreeRelativePath tree.CaseInsensitive arcPath)

                    return [||], (entries, loaded)
                })

            match outcome with
            | Ok((entries, loaded), treeVersion) ->
                return {|
                    treeVersion = treeVersion
                    entries = entries
                    loadedDirectories = loaded
                    caseInsensitive = context.GetCaseInsensitive()
                    fileWatcher = context.GetFileWatcherStateDto()
                |}
            | Error _ ->
                // A reset dropped the job. The renderer pulls again when pathChange announces the new tree.
                return {|
                    treeVersion = writer.TreeVersion
                    entries = [||]
                    loadedDirectories = [||]
                    caseInsensitive = context.GetCaseInsensitive()
                    fileWatcher = context.GetFileWatcherStateDto()
                |}
        | _ ->
            return {|
                treeVersion = writer.TreeVersion
                entries = [||]
                loadedDirectories = [||]
                caseInsensitive = context.GetCaseInsensitive()
                fileWatcher = context.GetFileWatcherStateDto()
            |}
    }
