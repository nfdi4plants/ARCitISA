namespace Main.Services.LargeObjects

open Fable.Core
open Fable.Electron.Main
open Main
open Main.Bindings.Filesystem
open Main.Bindings.Path
open Main.GitStateStamp
open Main.Helper.WindowLog
open Main.Services.VaultContext
open Main.Services.LargeObjects.LargeObjectsHelpers
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.IPCTypes
open Arcitisa.Electron.Shared.IPCTypes.MainToRendererIpc

/// Owns the large object index of one vault and the state around it, including the Git state baseline of the focus
/// check. canRevalidateFileTree is the lifecycle check of the vault, which the content check and the focus check share.
/// The constructor only stores its arguments.
type LargeObjectsService(window: BrowserWindow, vault: VaultContext, canRevalidateFileTree: unit -> bool) =

    /// The size of a file, or None when it is gone or not a file.
    static let statFileSize (path: string) : JS.Promise<float option> = promise {
        try
            let! stats = statAsync path
            return (if stats.isFile () then Some stats.size else None)
        with _ ->
            return None
    }

    /// Files are stat-ed in groups of this size.
    static let lfsContentStatConcurrency = 8

    let mutable largeObjectIndex: Main.LargeObjectIndex.LargeObjectIndex option = None

    /// Memoized LFS state of the open ARC. None while no ARC is open.
    member internal _.LargeObjectIndex = largeObjectIndex

    /// Lists the LFS objects of a repository. Tests replace it to avoid a real session.
    member val internal LargeObjectListing: string
        -> VersionControlService.Abstractions.OperationContext
        -> JS.Promise<Result<Arcitisa.Electron.Shared.VersionControlTypes.ObjectStateDto[], string>> =
        Main.LargeObjectIndex.listObjectsFromSession with get, set

    /// Invalidations within this window cause one listing.
    member val internal LargeObjectInvalidationDebounceMs: int = 500 with get, set

    /// True while a content check of the large objects runs, so checks do not overlap.
    member val private LfsContentCheckRunning: bool = false with get, set

    /// Reads the size of a file for the content check of the large object index. Tests replace it to count calls.
    member val internal LargeObjectContentStat: string -> JS.Promise<float option> = statFileSize with get, set

    member val private LargeObjectInvalidationTimeout: int option = None with get, set
    /// The Git state at the start of the last listing or at the previous focus check. None when it could not be read.
    member val private GitStateStamp: GitStateStamp option = None with get, set
    member val private ResolvedGitDir: (string * string) option = None with get, set
    /// The next index starts here, so versions never fall below what the renderer has applied.
    member val private LargeObjectVersionFloor: int = 0 with get, set
    member val private GitStateCheckErrorLogged: bool = false with get, set

    member private this.PushLargeObjectIndex(index: Main.LargeObjectIndex.LargeObjectIndex) =
        match this.LargeObjectIndex with
        | Some current when obj.ReferenceEquals(current, index) ->
            let snapshot = index.Snapshot(vault.GetCaseInsensitive())
            WindowSend.send<IFileTreeRendererApi> window (fun api -> api.largeObjectIndexUpdate snapshot)
        | _ -> ()

    /// Answers the pull of the renderer. A vault without an index is not loaded.
    member this.GetLargeObjectIndexSnapshot() : LargeObjectIndexSnapshot =
        match this.LargeObjectIndex with
        | Some index -> index.Snapshot(vault.GetCaseInsensitive())
        | None -> {|
            version = 0
            state = LargeObjectIndexStatus.NotLoaded
            caseInsensitive = vault.GetCaseInsensitive()
            entries = [||]
          |}

    /// Cancels a running listing and removes the index. The renderer receives no further updates from it.
    member this.DisposeLargeObjectIndex() =
        this.LargeObjectInvalidationTimeout |> Option.iter JS.clearTimeout
        this.LargeObjectInvalidationTimeout <- None

        this.LargeObjectIndex
        |> Option.iter (fun index ->
            this.LargeObjectVersionFloor <- max this.LargeObjectVersionFloor (index.Version + 1)
            index.Dispose()
        )

        largeObjectIndex <- None
        this.GitStateStamp <- None
        this.ResolvedGitDir <- None
        this.GitStateCheckErrorLogged <- false

    /// Disposes the index for a root rename and waits up to 3 s until a running listing has returned, because a
    /// running git ls-files can hold the ARC folder on Windows. Returns the ready state to seed the next index with.
    member internal this.SuspendForRootRename() : JS.Promise<Main.LargeObjectIndex.ReadyIndex option> =
        let previousIndex = this.LargeObjectIndex

        let previousReady =
            previousIndex
            |> Option.bind (fun index ->
                match index.State with
                | Main.LargeObjectIndex.Ready ready -> Some ready
                | _ -> None
            )

        this.DisposeLargeObjectIndex()

        match previousIndex with
        | Some index -> index.CancelAndWaitAsync 3000 |> Promise.map (fun () -> previousReady)
        | None -> Promise.lift previousReady

    /// Replaces the index with a new one for the current root and builds it in the background. A seed keeps
    /// the previous ready state and version visible while the new listing runs.
    member internal this.StartLargeObjectIndex(?seed: Main.LargeObjectIndex.ReadyIndex) =
        this.DisposeLargeObjectIndex()

        match vault.GetPath() with
        | Some root when not (window.isDestroyed ()) ->
            let index =
                Main.LargeObjectIndex.LargeObjectIndex(
                    (fun listingContext -> this.LargeObjectListing root listingContext),
                    vault.GetCaseInsensitive,
                    (fun message -> arcitisalogfn window.id "%s" message),
                    Main.LargeObjectIndex.DefaultTimeLimitMs,
                    (match seed with
                     | Some ready -> ready.Version
                     | None -> this.LargeObjectVersionFloor),
                    seed
                )

            largeObjectIndex <- Some index

            index.Subscribe(fun () -> this.PushLargeObjectIndex index) |> ignore

            // The Git state is recorded first, so a change made while or after the listing runs is seen by the next focus check.
            promise {
                do! this.RecordGitStateStamp index

                match this.LargeObjectIndex with
                | Some current when obj.ReferenceEquals(current, index) ->
                    if seed.IsSome then
                        index.Invalidate()
                    else
                        index.EnsureBuilt()
                | _ -> ()
            }
            |> Promise.start
        | _ -> ()

    /// Resolves the git directory of the open root. A found directory is kept. A missing one is looked up again,
    /// because the ARC can be initialized later.
    member private this.ResolveGitDirAsync(root: string) : JS.Promise<string option> = promise {
        match this.ResolvedGitDir with
        | Some(resolvedRoot, resolved) when resolvedRoot = root -> return Some resolved
        | _ ->
            let! found = tryResolveGitDirAsync root
            this.ResolvedGitDir <- found |> Option.map (fun dir -> root, dir)
            return found
    }

    /// Stores the current Git state as the baseline of the next focus check. A failed read or a missing git directory
    /// leaves no baseline, so the first focus check records one.
    member private this.RecordGitStateStamp(index: Main.LargeObjectIndex.LargeObjectIndex) : JS.Promise<unit> = promise {
        let! stamp = promise {
            match vault.GetPath() with
            | Some root ->
                try
                    match! this.ResolveGitDirAsync root with
                    | Some directory ->
                        let! read = readGitStateStampAsync directory
                        return Some read
                    | None -> return None
                with _ ->
                    return None
            | None -> return None
        }

        match this.LargeObjectIndex with
        | Some current when obj.ReferenceEquals(current, index) -> this.GitStateStamp <- stamp
        | _ -> ()
    }

    /// Marks the index stale. Calls within the debounce window cause one rebuild.
    member this.InvalidateLargeObjectIndex() =
        if this.LargeObjectIndex.IsSome then
            this.LargeObjectInvalidationTimeout |> Option.iter JS.clearTimeout

            this.LargeObjectInvalidationTimeout <-
                JS.setTimeout
                    (fun () ->
                        this.LargeObjectInvalidationTimeout <- None

                        match this.LargeObjectIndex with
                        | Some index ->
                            promise {
                                do! this.RecordGitStateStamp index

                                match this.LargeObjectIndex with
                                | Some current when obj.ReferenceEquals(current, index) -> index.Invalidate()
                                | _ -> ()
                            }
                            |> Promise.start
                        | None -> ()
                    )
                    this.LargeObjectInvalidationDebounceMs
                |> Some

    /// True when a window focus should compare the Git state with the previous check.
    member this.CanCheckGitStateOnFocus =
        this.LargeObjectIndex.IsSome && canRevalidateFileTree ()

    /// Invalidates the index when HEAD or the index file of the repository changed since the previous check.
    /// Without a baseline from the start of the last listing, the check only records the state. Errors are logged once.
    member this.CheckGitStateOnFocus() : JS.Promise<unit> = promise {
        match vault.GetPath(), this.LargeObjectIndex with
        | Some root, Some index ->
            try
                let! gitDir = this.ResolveGitDirAsync root

                match gitDir with
                | None -> ()
                | Some directory ->
                    let! stamp = readGitStateStampAsync directory

                    match this.LargeObjectIndex with
                    | Some current when obj.ReferenceEquals(current, index) ->
                        let previous = this.GitStateStamp
                        this.GitStateStamp <- Some stamp
                        this.GitStateCheckErrorLogged <- false

                        match previous with
                        | Some before when before <> stamp ->
                            let signals =
                                [
                                    if before.Head <> stamp.Head then
                                        "HEAD"
                                    if before.IndexMtimeMs <> stamp.IndexMtimeMs then
                                        "index"
                                ]
                                |> String.concat " and "

                            arcitisalogfn
                                window.id
                                "The Git state changed after window focus (%s), so the large object index is rebuilt."
                                signals

                            this.InvalidateLargeObjectIndex()
                        | _ -> ()
                    | _ -> ()
            with error ->
                if not this.GitStateCheckErrorLogged then
                    this.GitStateCheckErrorLogged <- true
                    arcitisalogfn window.id "Unable to check the Git state after window focus: %s" error.Message
        | _ -> ()
    }

    /// Compares the large objects of the index that sit directly in the given ARC-relative directories with their
    /// files. A mismatch means that content changed outside the app, for example by git lfs checkout or pull,
    /// and invalidates the index once. Only the files of those directories are stat-ed, a few at a time. The check
    /// stays out of the way of a rebuild that is pending or running, and one check runs at a time.
    member internal this.CheckLfsContentOf(relativeDirectories: string[]) : JS.Promise<unit> = promise {
        let isRebuildUnderWay (index: Main.LargeObjectIndex.LargeObjectIndex) =
            this.LargeObjectInvalidationTimeout.IsSome || index.IsListing

        match vault.GetPath(), this.LargeObjectIndex with
        | Some root, Some index when not this.LfsContentCheckRunning && not (isRebuildUnderWay index) ->
            match index.State with
            | Main.LargeObjectIndex.LargeObjectIndexState.Ready ready ->
                this.LfsContentCheckRunning <- true

                try
                    let caseInsensitive = vault.GetCaseInsensitive()

                    let directoryKeys =
                        relativeDirectories |> Array.map (PathKey.ofPath caseInsensitive) |> Set.ofArray

                    let parentKeyOf (path: string) =
                        match path.LastIndexOf '/' with
                        | -1 -> PathKey.ofPath caseInsensitive ""
                        | position -> PathKey.ofPath caseInsensitive (path.Substring(0, position))

                    let candidates =
                        ready.Entries
                        |> Array.filter (fun entry -> directoryKeys.Contains(parentKeyOf entry.Path))

                    let mutable mismatch = false
                    let mutable position = 0

                    while not mismatch && position < candidates.Length && canRevalidateFileTree () do
                        let group =
                            candidates |> Array.skip position |> Array.truncate lfsContentStatConcurrency

                        position <- position + group.Length

                        let! sizes =
                            group
                            |> Array.map (fun entry ->
                                this.LargeObjectContentStat(join [| root; entry.Path |])
                                |> Promise.map (fun size -> entry, size)
                            )
                            |> Promise.all

                        mismatch <-
                            sizes
                            |> Array.exists (fun (entry, size) ->
                                size |> Option.exists (lfsContentMismatch entry.IsMaterialized entry.SizeBytes)
                            )

                    // The result counts only for the index state that was checked. A rebuild that started or
                    // finished meanwhile has seen the files itself.
                    let sameReadyState =
                        match this.LargeObjectIndex with
                        | Some current when obj.ReferenceEquals(current, index) ->
                            match current.State with
                            | Main.LargeObjectIndex.LargeObjectIndexState.Ready now ->
                                now.Version = ready.Version && not (isRebuildUnderWay current)
                            | _ -> false
                        | _ -> false

                    if mismatch && sameReadyState then
                        arcitisalogfn
                            window.id
                            "A Git LFS file no longer matches the large object index after window focus, so the index is rebuilt."

                        this.InvalidateLargeObjectIndex()
                finally
                    this.LfsContentCheckRunning <- false
            | _ -> ()
        | _ -> ()
    }
