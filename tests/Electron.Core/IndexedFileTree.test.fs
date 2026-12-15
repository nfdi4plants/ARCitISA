module ElectronCore.IndexedFileTreeTests

open Fable.Core
open Main
open Main.ARCtrlExtensions
open Main.ArcVault
open Main.ArcVaultState
open Main.Services.FileWatcher
open Main.Bindings.Filesystem
open Main.Bindings.Path
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.FileIOTypes
open Vitest

module FileTreeCreator = Main.FileTreeCreator

let private entry (name: string) (directory: string) (isDirectory: bool) =
    FileEntry.create (name, $"{directory}/{name}", isDirectory)

let private names (entries: FileEntry[]) = entries |> Array.map _.name

let private mkdirAsync' (path: string) = promise {
    let! _ = mkdirAsync path (MkdirOptions(recursive = true))
    return ()
}

let private writeAsync (path: string) =
    writeFileAsync path "x" TextEncoding.Utf8

let private withTempFolder (body: string -> JS.Promise<unit>) = promise {
    let! created = TestHelpers.createTempDirectoryAsync "arcitisa-indexed-tree-"
    let root = FileTreeCreator.normalizeRootPath created

    try
        do! body root
    finally
        TestHelpers.removeDirectoryAsync root |> ignore
}

[<Emit("process.platform === 'win32'")>]
let private isWindows: bool = jsNative

let private treePaths (tree: IndexedFileTree) =
    tree.Entries |> Seq.map (fun e -> e.path) |> Seq.sort |> Seq.toArray

Vitest.describe (
    "IndexedFileTree.ReplaceChildren",
    fun () ->
        Vitest.test (
            "an unchanged child keeps its instance and nothing is reported",
            fun () ->
                let tree = IndexedFileTree(false)
                let child = entry "a.txt" "/arc" false
                Vitest.expect(tree.ReplaceChildren("/arc", [| child |])).toEqual ([| "/arc" |])
                let stored = (tree.TryFind "/arc/a.txt").Value
                Vitest.expect(tree.ReplaceChildren("/arc", [| { child with path = child.path } |])).toEqual ([||])
                Vitest.expect(obj.ReferenceEquals((tree.TryFind "/arc/a.txt").Value, stored)).toBe (true)
        )

        Vitest.test (
            "a removed child drops its whole subtree",
            fun () ->
                let tree = IndexedFileTree(false)

                tree.ReplaceChildren("/arc", [| entry "keep.txt" "/arc" false; entry "dir" "/arc" true |])
                |> ignore

                tree.ReplaceChildren("/arc/dir", [| entry "inner" "/arc/dir" true |]) |> ignore

                tree.ReplaceChildren("/arc/dir/inner", [| entry "deep.txt" "/arc/dir/inner" false |])
                |> ignore

                Vitest.expect(tree.ReplaceChildren("/arc", [| entry "keep.txt" "/arc" false |])).toEqual ([| "/arc" |])
                Vitest.expect(treePaths tree).toEqual ([| "/arc/keep.txt" |])
                Vitest.expect(tree.IsLoaded "/arc/dir").toBe (false)
        )

        Vitest.test (
            "children are sorted by PathOrder.compareNames",
            fun () ->
                let tree = IndexedFileTree(false)

                tree.ReplaceChildren(
                    "/arc",
                    [|
                        entry "b.txt" "/arc" false
                        entry "a.txt" "/arc" false
                        entry "A.txt" "/arc" false
                    |]
                )
                |> ignore

                Vitest.expect(names (tree.Children "/arc").Value).toEqual ([| "A.txt"; "a.txt"; "b.txt" |])
        )

        Vitest.test (
            "a case-insensitive tree treats A.txt and a.txt as one path",
            fun () ->
                let insensitive = IndexedFileTree(true)
                let sensitive = IndexedFileTree(false)
                let children = [| entry "A.txt" "/arc" false; entry "a.txt" "/arc" false |]
                insensitive.ReplaceChildren("/arc", children) |> ignore
                sensitive.ReplaceChildren("/arc", children) |> ignore

                Vitest.expect(insensitive.Count).toBe 1
                Vitest.expect((insensitive.TryFind "/ARC/a.txt").IsSome).toBe (true)
                Vitest.expect(sensitive.Count).toBe 2
        )
)

Vitest.describe (
    "reconcileFileTreeDirectoryAsync",
    fun () ->
        Vitest.test (
            "applies added files, removed folders and new subdirectories",
            fun () ->
                withTempFolder (fun root -> promise {
                    do! mkdirAsync' (join [| root; "old"; "inner" |])
                    do! writeAsync (join [| root; "old"; "inner"; "f.txt" |])

                    let! tree = TestHelpers.loadWholeTreeAsync root false
                    Vitest.expect((tree.TryFind(root + "/old/inner/f.txt")).IsSome).toBe (true)

                    do! rmAsync (join [| root; "old" |]) (RmOptions(recursive = true, force = true))
                    do! mkdirAsync' (join [| root; "fresh"; "nested" |])
                    do! writeAsync (join [| root; "fresh"; "nested"; "n.txt" |])
                    do! writeAsync (join [| root; "added.txt" |])

                    let! changed = FileTreeCreator.reconcileFileTreeDirectoryAsync root tree root

                    Vitest.expect(changed).toEqual ([| root |])

                    // A new payload folder is an entry of its parent and stays unloaded.
                    Vitest.expect(treePaths tree).toEqual ([| root; root + "/added.txt"; root + "/fresh" |])

                    Vitest.expect(tree.IsLoaded(root + "/fresh")).toBe (false)

                    let! unchanged = FileTreeCreator.reconcileFileTreeDirectoryAsync root tree root
                    Vitest.expect(unchanged).toEqual ([||])
                })
        )

        Vitest.test (
            "a missing directory removes its subtree",
            fun () ->
                withTempFolder (fun root -> promise {
                    do! mkdirAsync' (join [| root; "gone" |])
                    do! writeAsync (join [| root; "gone"; "f.txt" |])
                    let! tree = TestHelpers.loadWholeTreeAsync root false

                    do! rmAsync (join [| root; "gone" |]) (RmOptions(recursive = true, force = true))
                    let! changed = FileTreeCreator.reconcileFileTreeDirectoryAsync root tree (root + "/gone")

                    Vitest.expect(changed).toEqual ([| root |])
                    Vitest.expect(treePaths tree).toEqual ([| root |])
                })
        )

        Vitest.test (
            "ignored inventory entries never appear",
            fun () ->
                withTempFolder (fun root -> promise {
                    do! mkdirAsync' (join [| root; ".git" |])
                    do! writeAsync (join [| root; ".git"; "config" |])
                    do! writeAsync (join [| root; "~$x.xlsx" |])
                    do! writeAsync (join [| root; "keep.txt" |])

                    let! scanned = TestHelpers.loadWholeTreeAsync root false
                    let reconciled = IndexedFileTree(false)
                    let! _ = FileTreeCreator.reconcileFileTreeDirectoryAsync root reconciled root

                    Vitest.expect(treePaths scanned).toEqual ([| root; root + "/keep.txt" |])
                    Vitest.expect(treePaths reconciled).toEqual ([| root + "/keep.txt" |])
                })
        )
)

Vitest.describe (
    "FileTreeWriter",
    fun () ->
        let createWriter () =
            let published = ResizeArray<FileTreeChange>()

            let writer = FileTreeWriter(false, ignore, published.Add)

            writer, published

        Vitest.test (
            "jobs run in order and TreeVersion counts only changed jobs",
            fun () -> promise {
                let writer, published = createWriter ()
                let order = ResizeArray<int>()

                let job (id: int) (delay: int) (changed: bool) =
                    writer.Enqueue(fun _ -> promise {
                        do! Promise.sleep delay
                        order.Add id
                        return (if changed then [| "/arc" |] else [||])
                    })

                let first = job 1 60 true
                let second = job 2 0 false
                let third = job 3 0 true
                do! first
                do! second
                do! third

                Vitest.expect(order |> Seq.map string |> String.concat ",").toBe "1,2,3"
                Vitest.expect(writer.TreeVersion).toBe 2
                Vitest.expect(published.Count).toBe 2
            }
        )

        Vitest.test (
            "a throwing job does not stop the next job",
            fun () -> promise {
                let writer, _ = createWriter ()
                let mutable ran = false
                do! writer.Enqueue(fun _ -> promise { return (failwith "boom": string[]) })

                do!
                    writer.Enqueue(fun _ -> promise {
                        ran <- true
                        return [| "/arc" |]
                    })

                Vitest.expect(ran).toBe (true)
                Vitest.expect(writer.TreeVersion).toBe 1
            }
        )

        Vitest.test (
            "a job enqueued before Reset is skipped",
            fun () -> promise {
                let writer, published = createWriter ()
                let gate, release = TestHelpers.deferred ()
                let mutable laterRan = false

                let running =
                    writer.Enqueue(fun _ -> promise {
                        do! gate
                        return [| "/arc" |]
                    })

                let later =
                    writer.Enqueue(fun _ -> promise {
                        laterRan <- true
                        return [| "/arc" |]
                    })

                writer.Reset false
                release ()
                do! running
                do! later

                Vitest.expect(laterRan).toBe (false)
                Vitest.expect(writer.TreeVersion).toBe 0
                Vitest.expect(published.Count).toBe 0
            }
        )

        Vitest.test (
            "a slow full scan cannot overwrite a later directory reconcile",
            fun () ->
                withTempFolder (fun root -> promise {
                    let writer, published = createWriter ()
                    do! writeAsync (join [| root; "a.txt" |])

                    let scanned, signalScanned = TestHelpers.deferred ()

                    let slowScan =
                        writer.EnqueueReplace(fun () -> promise {
                            let! stale = TestHelpers.loadWholeTreeAsync root false
                            signalScanned ()
                            do! Promise.sleep 150
                            return stale
                        })

                    do! scanned
                    do! writeAsync (join [| root; "b.txt" |])

                    let reconcile =
                        writer.Enqueue(fun tree -> FileTreeCreator.reconcileFileTreeDirectoryAsync root tree root)

                    do! slowScan
                    do! reconcile

                    let expected = [| root; root + "/a.txt"; root + "/b.txt" |]
                    Vitest.expect(treePaths writer.Tree).toEqual (expected)
                    // The replace bumps the version without a publish, so only the reconcile publishes.
                    Vitest.expect(writer.TreeVersion).toBe 2
                    Vitest.expect(published.Count).toBe 1
                    Vitest.expect(published.[0].TreeVersion).toBe 2
                    Vitest.expect(published.[0].ChangedDirectories).toEqual ([| root |])
                })
        )
)

Vitest.describe (
    "ApplyWatcherFileTreeEvents",
    fun () ->
        Vitest.test (
            "a batch reconciles its dirty directories and publishes once",
            fun () ->
                withTempFolder (fun root -> promise {
                    do! mkdirAsync' (join [| root; "studies" |])
                    do! mkdirAsync' (join [| root; "assays"; "A1" |])
                    let vault = ArcVault(TestHelpers.testWindow ())
                    vault.path <- Some root
                    do! vault.FileTree.EnqueueScan()

                    let mutable publishCount = 0
                    vault.FileTree.Writer.Publish <- fun _ -> publishCount <- publishCount + 1

                    do! mkdirAsync' (join [| root; "studies"; "S1" |])
                    do! mkdirAsync' (join [| root; "studies"; "S2" |])
                    do! writeAsync (join [| root; "studies"; "S1"; "isa.study.xlsx" |])
                    do! writeAsync (join [| root; "assays"; "A1"; "isa.assay.xlsx" |])

                    let event name relative : FileWatcherEvent = {
                        EventName = name
                        RelativePath = relative
                        AbsolutePath = join [| root; relative |]
                    }

                    // The batch changes two loaded directories, studies and assays/A1. One writer job per dirty
                    // directory would publish once for each of them.
                    let events = [
                        event "add" "studies/S1/isa.study.xlsx"
                        event "addDir" "studies/S2"
                        event "add" "assays/A1/isa.assay.xlsx"
                    ]

                    Vitest
                        .expect(WatcherHelpers.dirtyDirectoriesOfEvents false events |> Array.sort)
                        .toEqual (
                            [|
                                root + "/assays/A1"
                                root + "/studies"
                                root + "/studies/S1"
                                root + "/studies/S2"
                            |]
                        )

                    do! vault.FileWatcher.ApplyWatcherFileTreeEvents events

                    Vitest
                        .expect((vault.FileTree.Writer.Tree.TryFind(root + "/studies/S1/isa.study.xlsx")).IsSome)
                        .toBe (true)

                    Vitest
                        .expect((vault.FileTree.Writer.Tree.TryFind(root + "/assays/A1/isa.assay.xlsx")).IsSome)
                        .toBe (true)

                    Vitest.expect(vault.FileTree.Writer.Tree.IsLoaded(root + "/studies/S2")).toBe (true)
                    Vitest.expect(publishCount).toBe 1
                })
        )
)

Vitest.describe (
    "SaveArc and EnqueueRevalidateLoaded",
    fun () ->
        let withTempArc =
            TestHelpers.withTempArcWith "arcitisa-indexed-save-" "IndexedSaveArc"

        let openVault (arcPath: string) = promise {
            let vault = ArcVault(TestHelpers.testWindow ())
            vault.path <- Some arcPath
            do! vault.LoadArc()
            do! vault.FileTree.EnqueueScan()
            return vault
        }

        Vitest.test (
            "WriteArc lists the file of a renamed study",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddStudy(ARCtrl.ArcStudy("S1")))
                    (fun arcPath -> promise {
                        let! vault = openVault arcPath
                        vault.arc.Value.RenameStudy("S1", "S2")

                        match! vault.WriteArc() with
                        | Error error -> failwith error.Message
                        | Ok paths -> Vitest.expect(paths |> Array.contains "studies/S2/isa.study.xlsx").toBe (true)

                        let! exists =
                            TestHelpers.pathExistsAsync (join [| arcPath; "studies"; "S2"; "isa.study.xlsx" |])

                        Vitest.expect(exists).toBe (true)
                    })
        )

        Vitest.test (
            "SaveArc adds the renamed study to the tree without a full scan",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddStudy(ARCtrl.ArcStudy("S1")))
                    (fun arcPath -> promise {
                        let! vault = openVault arcPath
                        let root = FileTreeCreator.normalizeRootPath arcPath
                        let tree = vault.FileTree.Writer.Tree
                        let investigationBefore = tree.TryFind(root + "/isa.investigation.xlsx")
                        Vitest.expect(investigationBefore.IsSome).toBe (true)

                        let mutable publishCount = 0
                        vault.FileTree.Writer.Publish <- fun _ -> publishCount <- publishCount + 1
                        vault.arc.Value.RenameStudy("S1", "S2")

                        match! vault.SaveArc() with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        Vitest.expect((tree.TryFind(root + "/studies/S2/isa.study.xlsx")).IsSome).toBe (true)
                        Vitest.expect(publishCount).toBe 1

                        Vitest
                            .expect(
                                obj.ReferenceEquals(
                                    (tree.TryFind(root + "/isa.investigation.xlsx")).Value,
                                    investigationBefore.Value
                                )
                            )
                            .toBe (true)
                    })
        )

        Vitest.test (
            "revalidating the loaded directories finds deep changes with one publish",
            fun () ->
                withTempArc
                    (fun arc -> arc.AddAssay(ARCtrl.ArcAssay("A1")))
                    (fun arcPath -> promise {
                        let dataset = join [| arcPath; "assays"; "A1"; "dataset" |]
                        do! mkdirAsync' (join [| dataset; "sub" |])
                        do! mkdirAsync' (join [| dataset; "old" |])
                        do! mkdirAsync' (join [| dataset; "keep" |])
                        do! writeAsync (join [| dataset; "sub"; "first.txt" |])
                        do! writeAsync (join [| dataset; "old"; "gone.txt" |])
                        do! writeAsync (join [| dataset; "keep"; "kept.txt" |])

                        let! vault = openVault arcPath
                        let root = FileTreeCreator.normalizeRootPath arcPath
                        let tree = vault.FileTree.Writer.Tree

                        // The payload folders are not loaded by the structural scan.
                        for folder in [ "dataset"; "dataset/sub"; "dataset/old"; "dataset/keep" ] do
                            let! loaded = vault.FileTree.LoadDirectory $"assays/A1/{folder}"
                            Vitest.expect(loaded.IsOk).toBe (true)

                        let keptBefore = tree.TryFind(root + "/assays/A1/dataset/keep/kept.txt")
                        Vitest.expect(keptBefore.IsSome).toBe (true)

                        let mutable publishCount = 0
                        vault.FileTree.Writer.Publish <- fun _ -> publishCount <- publishCount + 1

                        do! writeAsync (join [| dataset; "sub"; "second.txt" |])
                        do! rmAsync (join [| dataset; "old" |]) (RmOptions(recursive = true, force = true))

                        do! vault.FileTree.EnqueueRevalidateLoaded()

                        Vitest.expect((tree.TryFind(root + "/assays/A1/dataset/sub/second.txt")).IsSome).toBe (true)
                        Vitest.expect((tree.TryFind(root + "/assays/A1/dataset/old")).IsSome).toBe (false)
                        Vitest.expect((tree.TryFind(root + "/assays/A1/dataset/old/gone.txt")).IsSome).toBe (false)
                        Vitest.expect(publishCount).toBe 1

                        Vitest
                            .expect(
                                obj.ReferenceEquals(
                                    (tree.TryFind(root + "/assays/A1/dataset/keep/kept.txt")).Value,
                                    keptBefore.Value
                                )
                            )
                            .toBe (true)
                    })
        )
)

Vitest.describe (
    "replaced directories and path keys",
    fun () ->
        Vitest.test (
            "a case-only rename reports the replaced directory as new",
            fun () ->
                let tree = IndexedFileTree(true)
                tree.ReplaceChildren("/arc", [| entry "assays" "/arc" true |]) |> ignore

                tree.ReplaceChildren("/arc/assays", [| entry "A" "/arc/assays" true |])
                |> ignore

                tree.ReplaceChildren("/arc/assays/A", [| entry "x.txt" "/arc/assays/A" false |])
                |> ignore

                let changed, newDirectories, replacedLoaded =
                    tree.ReplaceChildrenReportingNew("/arc/assays", [| entry "a" "/arc/assays" true |])

                Vitest.expect(changed).toEqual ([| "/arc/assays" |])
                Vitest.expect(newDirectories |> Array.map _.path).toEqual ([| "/arc/assays/a" |])
                Vitest.expect(replacedLoaded |> Array.map _.path).toEqual ([| "/arc/assays/a" |])
                Vitest.expect(tree.IsLoaded "/arc/assays/a").toBe (false)
                Vitest.expect((tree.TryFind "/arc/assays/a/x.txt").IsSome).toBe (false)
        )

        Vitest.test (
            "reconcile keeps the content of a folder that was renamed by case only",
            fun () ->
                withTempFolder (fun root -> promise {
                    do! mkdirAsync' (join [| root; "assays"; "A" |])
                    do! writeAsync (join [| root; "assays"; "A"; "x.txt" |])
                    let! tree = TestHelpers.loadWholeTreeAsync root true

                    do! rmAsync (join [| root; "assays"; "A" |]) (RmOptions(recursive = true, force = true))
                    do! mkdirAsync' (join [| root; "assays"; "a" |])
                    do! writeAsync (join [| root; "assays"; "a"; "x.txt" |])

                    let! changed = FileTreeCreator.reconcileFileTreeDirectoryAsync root tree (root + "/assays")

                    Vitest.expect(changed).toEqual ([| root + "/assays"; root + "/assays/a" |])
                    Vitest.expect((tree.TryFind(root + "/assays/a/x.txt")).IsSome).toBe (true)
                    Vitest.expect(tree.IsLoaded(root + "/assays/a")).toBe (true)
                })
        )

        Vitest.test (
            "a directory that replaced a file becomes an unloaded entry",
            fun () ->
                withTempFolder (fun root -> promise {
                    do! writeAsync (join [| root; "item" |])
                    let! tree = TestHelpers.loadWholeTreeAsync root false

                    do! rmAsync (join [| root; "item" |]) (RmOptions(force = true))
                    do! mkdirAsync' (join [| root; "item" |])
                    do! writeAsync (join [| root; "item"; "inner.txt" |])

                    let! _ = FileTreeCreator.reconcileFileTreeDirectoryAsync root tree root

                    Vitest.expect((tree.TryFind(root + "/item")).Value.isDirectory).toBe (true)
                    Vitest.expect(tree.IsLoaded(root + "/item")).toBe (false)
                })
        )

        Vitest.test (
            "path keys keep whitespace in names",
            fun () ->
                let key (value: string) =
                    PathKey.ofPath false value |> PathKey.value

                Vitest.expect(key "/arc/data " <> key "/arc/data").toBe (true)
                Vitest.expect(key "/arc/data/").toBe (key "/arc/data")
        )

        Vitest.test (
            "contractWrittenPaths lists deleted paths and rename targets",
            fun () ->
                let paths =
                    ARCtrl.Contract.Contract.createDelete "studies/S1/old.txt"
                    |> fun deleted ->
                        contractWrittenPaths [|
                            deleted
                            ARCtrl.Contract.Contract.createRename ("assays/A", "assays/B")
                            ARCtrl.Contract.Contract.createDelete "studies/S1/old.txt"
                        |]

                Vitest.expect(paths |> String.concat ",").toBe ("studies/S1/old.txt,assays/A,assays/B")
        )
)

Vitest.describe (
    "app-initiated file operations update the tree",
    fun () ->
        let withRegisteredVault (windowId: int) (body: ArcVault -> JS.Promise<unit>) =
            TestHelpers.withTempArcWith
                "arcitisa-ipc-tree-"
                "IpcTreeArc"
                (fun arc -> arc.AddAssay(ARCtrl.ArcAssay("A1")))
                (fun arcPath -> promise {
                    do! mkdirAsync' (join [| arcPath; "assays"; "A1"; "dataset" |])
                    do! writeAsync (join [| arcPath; "assays"; "A1"; "dataset"; "move-me.txt" |])
                    let vault = TestHelpers.registerVault windowId arcPath
                    do! vault.LoadArc()
                    do! vault.FileTree.EnqueueScan()

                    try
                        do! body vault
                    finally
                        ARC_VAULTS.Vaults.Remove windowId |> ignore
                })

        Vitest.test (
            "creating a file in a payload folder adds it to the tree",
            fun () ->
                withRegisteredVault
                    71
                    (fun vault -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 71)
                        let! loaded = api.loadDirectory "assays/A1/dataset"
                        Vitest.expect(loaded.IsOk).toBe (true)

                        let! created =
                            api.createFileSystemItem {
                                parentPath = "assays/A1/dataset"
                                name = "created.txt"
                                kind = FileSystemItemKind.File
                            }

                        Vitest.expect(created.IsOk).toBe (true)
                        let root = FileTreeCreator.normalizeRootPath vault.path.Value

                        Vitest
                            .expect(
                                (vault.FileTree.Writer.Tree.TryFind(root + "/assays/A1/dataset/created.txt")).IsSome
                            )
                            .toBe (true)
                    })
        )

        Vitest.test (
            "a failed nested create still adds the folders it made to the tree",
            fun () ->
                withRegisteredVault
                    73
                    (fun vault -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 73)
                        let! loaded = api.loadDirectory "assays/A1/dataset"
                        Vitest.expect(loaded.IsOk).toBe (true)
                        // No file system accepts a name of 300 characters, so the file write fails after the folder.
                        let longName = String.replicate 300 "a"

                        let! created =
                            api.createFileSystemItem {
                                parentPath = "assays/A1/dataset"
                                name = $"kept/{longName}.txt"
                                kind = FileSystemItemKind.File
                            }

                        match created with
                        | Ok createdPath -> failwith $"Expected the create to fail: {createdPath}"
                        | Error error -> Vitest.expect(error.Message).toContain "'assays/A1/dataset/kept'"

                        let root = FileTreeCreator.normalizeRootPath vault.path.Value

                        Vitest
                            .expect((vault.FileTree.Writer.Tree.TryFind(root + "/assays/A1/dataset/kept")).IsSome)
                            .toBe (true)
                    })
        )

        Vitest.test (
            "moving a file between payload folders updates both sides",
            fun () ->
                withRegisteredVault
                    72
                    (fun vault -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 72)
                        let! loaded = api.loadDirectory "assays/A1/dataset"
                        Vitest.expect(loaded.IsOk).toBe (true)

                        let! moved =
                            api.movePath {
                                sourceRelativePath = "assays/A1/dataset/move-me.txt"
                                targetRelativePath = "assays/A1/other/move-me.txt"
                                overwrite = false
                            }

                        Vitest.expect(moved.IsOk).toBe (true)
                        let root = FileTreeCreator.normalizeRootPath vault.path.Value
                        let tree = vault.FileTree.Writer.Tree
                        Vitest.expect((tree.TryFind(root + "/assays/A1/dataset/move-me.txt")).IsSome).toBe (false)
                        // The new target folder is an entry of the entity folder and loads on demand.
                        Vitest.expect((tree.TryFind(root + "/assays/A1/other")).IsSome).toBe (true)
                        Vitest.expect(tree.IsLoaded(root + "/assays/A1/other")).toBe (false)

                        let! otherLoaded = api.loadDirectory "assays/A1/other"
                        Vitest.expect(otherLoaded.IsOk).toBe (true)
                        Vitest.expect((tree.TryFind(root + "/assays/A1/other/move-me.txt")).IsSome).toBe (true)
                    })
        )
)

Vitest.describe (
    "structural file tree",
    fun () ->
        Vitest.test (
            "the structural scan loads the root, zone folders and entity folders only",
            fun () ->
                withTempFolder (fun root -> promise {
                    do! mkdirAsync' (join [| root; "assays"; "A1"; "dataset"; "deep" |])
                    do! mkdirAsync' (join [| root; "studies"; "S1" |])
                    do! mkdirAsync' (join [| root; "notes"; "2026" |])
                    do! writeAsync (join [| root; "assays"; "A1"; "isa.assay.xlsx" |])
                    do! writeAsync (join [| root; "assays"; "A1"; "dataset"; "raw.bin" |])
                    do! writeAsync (join [| root; "isa.investigation.xlsx" |])

                    let! tree = FileTreeCreator.scanStructuralFileTreeAsync root false

                    let loaded = tree.LoadedDirectories |> Array.sort

                    Vitest
                        .expect(loaded)
                        .toEqual (
                            [|
                                root
                                root + "/assays"
                                root + "/assays/A1"
                                root + "/studies"
                                root + "/studies/S1"
                            |]
                        )

                    // The payload folder is an entry of its entity folder. Nothing below it is known.
                    Vitest.expect((tree.TryFind(root + "/assays/A1/dataset")).IsSome).toBe (true)
                    Vitest.expect((tree.TryFind(root + "/assays/A1/dataset/raw.bin")).IsSome).toBe (false)
                    Vitest.expect((tree.TryFind(root + "/notes")).IsSome).toBe (true)
                    Vitest.expect(tree.IsLoaded(root + "/notes")).toBe (false)
                })
        )

        Vitest.test (
            "a new entity folder gets its direct children and a new payload folder stays unloaded",
            fun () ->
                withTempFolder (fun root -> promise {
                    do! mkdirAsync' (join [| root; "assays"; "A1" |])
                    let! tree = FileTreeCreator.scanStructuralFileTreeAsync root false

                    do! mkdirAsync' (join [| root; "assays"; "A2"; "dataset" |])
                    do! writeAsync (join [| root; "assays"; "A2"; "isa.assay.xlsx" |])
                    do! writeAsync (join [| root; "assays"; "A2"; "dataset"; "raw.bin" |])

                    let! changed = FileTreeCreator.reconcileFileTreeDirectoryAsync root tree (root + "/assays")

                    Vitest.expect(tree.IsLoaded(root + "/assays/A2")).toBe (true)
                    Vitest.expect((tree.TryFind(root + "/assays/A2/isa.assay.xlsx")).IsSome).toBe (true)
                    Vitest.expect((tree.TryFind(root + "/assays/A2/dataset")).IsSome).toBe (true)
                    Vitest.expect(tree.IsLoaded(root + "/assays/A2/dataset")).toBe (false)
                    Vitest.expect((tree.TryFind(root + "/assays/A2/dataset/raw.bin")).IsSome).toBe (false)
                    Vitest.expect(changed).toEqual ([| root + "/assays"; root + "/assays/A2" |])
                })
        )

        Vitest.test (
            "a new zone folder loads together with its entity folders",
            fun () ->
                withTempFolder (fun root -> promise {
                    let! tree = FileTreeCreator.scanStructuralFileTreeAsync root false
                    do! mkdirAsync' (join [| root; "workflows"; "W1" |])
                    do! writeAsync (join [| root; "workflows"; "W1"; "isa.workflow.xlsx" |])

                    let! _ = FileTreeCreator.reconcileFileTreeDirectoryAsync root tree root

                    Vitest.expect(tree.IsLoaded(root + "/workflows")).toBe (true)
                    Vitest.expect(tree.IsLoaded(root + "/workflows/W1")).toBe (true)
                    Vitest.expect((tree.TryFind(root + "/workflows/W1/isa.workflow.xlsx")).IsSome).toBe (true)
                })
        )

        Vitest.test (
            "a writer job publishes the changed directories once, including the parent of a removed directory",
            fun () ->
                withTempFolder (fun root -> promise {
                    do! mkdirAsync' (join [| root; "sub"; "gone" |])
                    let! scanned = TestHelpers.loadWholeTreeAsync root false
                    let published = ResizeArray<FileTreeChange>()
                    let writer = FileTreeWriter(false, ignore, published.Add)
                    do! writer.EnqueueReplace(fun () -> promise { return scanned })

                    // The replace bumps the version and publishes nothing.
                    Vitest.expect(writer.TreeVersion).toBe 1
                    Vitest.expect(published.Count).toBe 0

                    do! rmAsync (join [| root; "sub"; "gone" |]) (RmOptions(recursive = true, force = true))
                    do! writeAsync (join [| root; "added.txt" |])

                    do!
                        writer.Enqueue(fun tree ->
                            FileTreeCreator.reconcileDirtyDirectoriesAsync
                                root
                                tree
                                (fun _ error -> failwith error.Message)
                                [| root; root + "/sub/gone" |]
                        )

                    Vitest.expect(published.Count).toBe 1
                    Vitest.expect(published.[0].TreeVersion).toBe 2
                    Vitest.expect(published.[0].ChangedDirectories).toEqual ([| root; root + "/sub" |])
                })
        )
)

Vitest.describe (
    "lazy file tree IPC",
    fun () ->
        let withRegisteredArc (windowId: int) (body: ArcVault -> JS.Promise<unit>) =
            TestHelpers.withTempArcWith
                "arcitisa-lazy-tree-"
                "LazyTreeArc"
                (fun arc -> arc.AddAssay(ARCtrl.ArcAssay("A1")))
                (fun arcPath -> promise {
                    do! mkdirAsync' (join [| arcPath; "assays"; "A1"; "dataset"; "sub" |])
                    do! writeAsync (join [| arcPath; "assays"; "A1"; "dataset"; "raw.txt" |])
                    let vault = TestHelpers.registerVault windowId arcPath
                    do! vault.LoadArc()
                    do! vault.FileTree.EnqueueScan()

                    try
                        do! body vault
                    finally
                        ARC_VAULTS.Vaults.Remove windowId |> ignore
                })

        Vitest.test (
            "the snapshot lists the loaded directories with ARC-relative paths",
            fun () ->
                withRegisteredArc
                    81
                    (fun vault -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 81)

                        match! api.getFileTreeSnapshot () with
                        | Error error -> failwith error.Message
                        | Ok snapshot ->
                            Vitest.expect(snapshot.treeVersion).toBe vault.FileTree.Writer.TreeVersion
                            Vitest.expect(snapshot.loadedDirectories |> Array.contains "").toBe true
                            Vitest.expect(snapshot.loadedDirectories |> Array.contains "assays/A1").toBe true
                            Vitest.expect(snapshot.loadedDirectories |> Array.contains "assays/A1/dataset").toBe false

                            Vitest
                                .expect(snapshot.entries |> Array.exists (fun e -> e.path = "assays/A1/dataset"))
                                .toBe
                                true

                            Vitest.expect(snapshot.entries |> Array.exists (fun e -> e.path = "")).toBe true
                    })
        )

        Vitest.test (
            "the snapshot reports a watcher state that changed while it waited for the writer",
            fun () ->
                withRegisteredArc
                    90
                    (fun vault -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 90)
                        let gate, release = TestHelpers.deferred ()

                        // GetSnapshot queues its read behind this job, so the watcher state changes while it waits.
                        let blocking =
                            vault.FileTree.Writer.Enqueue(fun _ -> promise {
                                do! gate
                                return [||]
                            })

                        let pending = api.getFileTreeSnapshot ()
                        vault.FileWatcher.State <- FileWatcherState.Degraded "watcher test failure"
                        release ()
                        do! blocking

                        match! pending with
                        | Error error -> failwith error.Message
                        | Ok snapshot ->
                            Vitest.expect(snapshot.fileWatcher.state).toEqual
                                Arcitisa.Electron.Shared.IPCTypes.FileWatcherStatus.Degraded

                            Vitest.expect(snapshot.fileWatcher.reason).toBe "watcher test failure"
                    })
        )

        Vitest.test (
            "loadDirectory loads a payload folder and answers again for a loaded folder with unchanged children",
            fun () ->
                withRegisteredArc
                    82
                    (fun vault -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 82)
                        let publishedUpdates = ResizeArray<FileTreeChange>()
                        vault.FileTree.Writer.Publish <- publishedUpdates.Add

                        let names (update: Arcitisa.Electron.Shared.IPCTypes.FileTreeDirectoryUpdateDto) =
                            update.directories
                            |> Array.collect (fun directory -> directory.children |> Array.map _.path)

                        let! first = api.loadDirectory "assays/A1/dataset"
                        let first = first |> Result.defaultWith (fun error -> failwith error.Message)

                        Vitest.expect(first.directories.[0].directoryPath).toBe "assays/A1/dataset"

                        Vitest
                            .expect(names first)
                            .toEqual (
                                [|
                                    "assays/A1/dataset/.gitkeep"
                                    "assays/A1/dataset/raw.txt"
                                    "assays/A1/dataset/sub"
                                |]
                            )

                        Vitest.expect(first.treeVersion).toBe vault.FileTree.Writer.TreeVersion
                        Vitest.expect(publishedUpdates.Count).toBe 1

                        let! second = api.loadDirectory "assays/A1/dataset"
                        let second = second |> Result.defaultWith (fun error -> failwith error.Message)

                        Vitest.expect(names second).toEqual (names first)
                        Vitest.expect(second.treeVersion).toBe first.treeVersion
                        Vitest.expect(publishedUpdates.Count).toBe 1
                    })
        )

        Vitest.test (
            "loadDirectory reports a missing directory and a path outside the ARC as errors",
            fun () ->
                withRegisteredArc
                    83
                    (fun _ -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 83)
                        let! missing = api.loadDirectory "assays/A1/nothing"
                        let! outside = api.loadDirectory "../elsewhere"
                        Vitest.expect(missing.IsError).toBe true
                        Vitest.expect(outside.IsError).toBe true
                    })
        )

        Vitest.test (
            "revalidateDirectories publishes only changed directories and skips unloaded ones",
            fun () ->
                withRegisteredArc
                    84
                    (fun vault -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 84)
                        let root = FileTreeCreator.normalizeRootPath vault.path.Value
                        let! _ = api.loadDirectory "assays/A1/dataset"
                        let! _ = api.loadDirectory "assays/A1/dataset/sub"

                        let published = ResizeArray<FileTreeChange>()
                        vault.FileTree.Writer.Publish <- published.Add

                        do!
                            writeAsync (
                                join [|
                                    vault.path.Value
                                    "assays"
                                    "A1"
                                    "dataset"
                                    "second.txt"
                                |]
                            )

                        do! mkdirAsync' (join [| vault.path.Value; "elsewhere" |])

                        let! result =
                            api.revalidateDirectories [|
                                ""
                                "assays/A1/dataset"
                                "assays/A1/dataset/sub"
                                "elsewhere"
                            |]

                        Vitest.expect(result.IsOk).toBe true
                        Vitest.expect(published.Count).toBe 1

                        // The new root entry "elsewhere" changes the root too.
                        Vitest
                            .expect(published.[0].ChangedDirectories)
                            .toEqual ([| root; root + "/assays/A1/dataset" |])

                        Vitest.expect(vault.FileTree.Writer.Tree.IsLoaded(root + "/elsewhere")).toBe false
                    })
        )

        Vitest.test (
            "revalidateDirectories does nothing while a write is running",
            fun () ->
                withRegisteredArc
                    85
                    (fun vault -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 85)
                        let! _ = api.loadDirectory "assays/A1/dataset"
                        let gate, release = TestHelpers.deferred ()
                        let write = vault.Sync.WithExternalOperationScope(false, fun () -> gate)

                        do!
                            writeAsync (
                                join [|
                                    vault.path.Value
                                    "assays"
                                    "A1"
                                    "dataset"
                                    "late.txt"
                                |]
                            )

                        let! result = api.revalidateDirectories [| "assays/A1/dataset" |]

                        Vitest.expect(result.IsOk).toBe true

                        Vitest
                            .expect(
                                (vault.FileTree.Writer.Tree.TryFind(
                                    FileTreeCreator.normalizeRootPath vault.path.Value
                                    + "/assays/A1/dataset/late.txt"
                                ))
                                    .IsSome
                            )
                            .toBe
                            false

                        release ()
                        do! write
                    })
        )

        Vitest.test (
            "statFile answers size and time for a file and None for a folder or a missing file",
            fun () ->
                withRegisteredArc
                    86
                    (fun _ -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 86)

                        match! api.statFile "assays/A1/dataset/raw.txt" with
                        | Ok(Some stat) ->
                            Vitest.expect(stat.sizeBytes).toBe 1.0
                            Vitest.expect(stat.mtimeMs > 0.0).toBe true
                        | other -> failwith $"Unexpected stat result: {other}"

                        let! folder = api.statFile "assays/A1/dataset"
                        let! missing = api.statFile "assays/A1/dataset/none.txt"
                        let! outside = api.statFile "../x"
                        Vitest.expect(folder).toEqual (Ok None)
                        Vitest.expect(missing).toEqual (Ok None)
                        Vitest.expect(outside.IsError).toBe true
                    })
        )

        Vitest.test (
            "readNotes finds a nested note without scanning the file tree",
            fun () ->
                withRegisteredArc
                    87
                    (fun vault -> promise {
                        let noteFolder = join [| vault.path.Value; "notes"; "2026-04-27"; "nested" |]
                        do! mkdirAsync' noteFolder

                        do!
                            writeFileAsync
                                (join [| noteFolder; "note.md" |])
                                "---\ntitle: Nested note\ndate: 2026-04-27T00:00:00.0000000\n---\n\nBody\n"
                                TextEncoding.Utf8

                        let treeCountBefore = vault.FileTree.Writer.Tree.Count
                        let versionBefore = vault.FileTree.Writer.TreeVersion
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 87)

                        match! api.readNotes () with
                        | Error error -> failwith error.Message
                        | Ok notes ->
                            Vitest.expect(notes.Length).toBe 1
                            Vitest.expect(notes.[0].RelativePath).toBe "notes/2026-04-27/nested/note.md"

                        Vitest.expect(vault.FileTree.Writer.Tree.Count).toBe treeCountBefore
                        Vitest.expect(vault.FileTree.Writer.TreeVersion).toBe versionBefore
                    })
        )

        Vitest.test (
            "an entity rename is visible in the tree when the handler returns",
            fun () ->
                withRegisteredArc
                    88
                    (fun vault -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 88)
                        let root = FileTreeCreator.normalizeRootPath vault.path.Value

                        let! renamed =
                            api.renamePath {
                                relativePath = "assays/A1"
                                newName = "A2"
                            }

                        Vitest.expect(renamed.IsOk).toBe true
                        let tree = vault.FileTree.Writer.Tree
                        Vitest.expect((tree.TryFind(root + "/assays/A1")).IsSome).toBe false
                        Vitest.expect(tree.IsLoaded(root + "/assays/A2")).toBe true
                        Vitest.expect((tree.TryFind(root + "/assays/A2/isa.assay.xlsx")).IsSome).toBe true
                    })
        )

        Vitest.test (
            "an entity delete is visible in the tree when the handler returns",
            fun () ->
                withRegisteredArc
                    89
                    (fun vault -> promise {
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 89)
                        let root = FileTreeCreator.normalizeRootPath vault.path.Value

                        let! deleted = api.deletePath "assays/A1"

                        Vitest.expect(deleted.IsOk).toBe true
                        Vitest.expect((vault.FileTree.Writer.Tree.TryFind(root + "/assays/A1")).IsSome).toBe false
                    })
        )
)

Vitest.describe (
    "final review fixes of the main file tree",
    fun () ->
        Vitest.test (
            "reconcile reloads a loaded payload folder that was renamed by case only",
            fun () ->
                withTempFolder (fun root -> promise {
                    let dataset = join [| root; "assays"; "A"; "dataset" |]
                    do! mkdirAsync' (join [| dataset; "Raw" |])
                    do! writeAsync (join [| dataset; "Raw"; "x.txt" |])
                    let! tree = TestHelpers.loadWholeTreeAsync root true
                    Vitest.expect(tree.IsLoaded(root + "/assays/A/dataset/Raw")).toBe true

                    do! rmAsync (join [| dataset; "Raw" |]) (RmOptions(recursive = true, force = true))
                    do! mkdirAsync' (join [| dataset; "raw" |])
                    do! writeAsync (join [| dataset; "raw"; "x.txt" |])

                    let! changed =
                        FileTreeCreator.reconcileFileTreeDirectoryAsync root tree (root + "/assays/A/dataset")

                    // The folder is loaded again in the same job, so the publish carries its children.
                    Vitest.expect(tree.IsLoaded(root + "/assays/A/dataset/raw")).toBe true
                    Vitest.expect((tree.TryFind(root + "/assays/A/dataset/raw/x.txt")).IsSome).toBe true

                    Vitest
                        .expect(changed)
                        .toEqual (
                            [|
                                root + "/assays/A/dataset"
                                root + "/assays/A/dataset/raw"
                            |]
                        )
                })
        )

        Vitest.test (
            "a folder that became a file reconciles its parent so the file appears",
            fun () ->
                withTempFolder (fun root -> promise {
                    do! mkdirAsync' (join [| root; "item" |])
                    do! writeAsync (join [| root; "item"; "inner.txt" |])
                    let! tree = TestHelpers.loadWholeTreeAsync root false

                    do! rmAsync (join [| root; "item" |]) (RmOptions(recursive = true, force = true))
                    do! writeAsync (join [| root; "item" |])

                    let! changed = FileTreeCreator.reconcileFileTreeDirectoryAsync root tree (root + "/item")

                    Vitest.expect((tree.TryFind(root + "/item")).Value.isDirectory).toBe false
                    Vitest.expect((tree.TryFind(root + "/item/inner.txt")).IsSome).toBe false
                    Vitest.expect(changed |> Array.contains root).toBe true
                })
        )

        Vitest.test (
            "the writer merges changed directories with the case rule of its tree",
            fun () -> promise {
                let published = ResizeArray<FileTreeChange>()
                // Built case-insensitive, then reset to the case-sensitive rule that the probe found.
                let writer = FileTreeWriter(true, ignore, published.Add)
                writer.Reset false

                do! writer.Enqueue(fun _ -> promise { return [| "/arc/x/Data"; "/arc/x/data" |] })

                Vitest.expect(published.Count).toBe 1

                Vitest
                    .expect(published.[0].ChangedDirectories |> Array.sort)
                    .toEqual ([| "/arc/x/Data"; "/arc/x/data" |])
            }
        )

        Vitest.test (
            "a folder name that ends in whitespace keeps it in tree paths",
            fun () ->
                let tree = IndexedFileTree(false)

                Vitest
                    .expect(tree.ReplaceChildren("/arc/data ", [| entry "x.txt" "/arc/data " false |]))
                    .toEqual ([| "/arc/data " |])

                Vitest
                    .expect(FileTreeCreator.toTreeRelativePath false "/arc" "/arc/assays/data ")
                    .toEqual (Some "assays/data ")

                Vitest.expect(tree.RemoveSubtree "/arc/data /x.txt").toEqual ([| "/arc/data " |])
        )
)

Vitest.describe (
    "toTreeRelativePath",
    fun () ->
        Vitest.test (
            "ignores the root's case only on a case-insensitive volume",
            fun () ->
                Vitest.expect(FileTreeCreator.toTreeRelativePath false "/data/ARC" "/data/arc/x").toEqual None
                Vitest.expect(FileTreeCreator.toTreeRelativePath true "/data/ARC" "/data/arc/x").toEqual (Some "x")
                Vitest.expect(FileTreeCreator.toTreeRelativePath false "/data/ARC" "/data/arc").toEqual None
                Vitest.expect(FileTreeCreator.toTreeRelativePath true "/data/ARC" "/data/arc").toEqual (Some "")
        )

        Vitest.test (
            "keeps a path with the exact root case under both flags",
            fun () ->
                for caseInsensitive in [ false; true ] do
                    Vitest
                        .expect(FileTreeCreator.toTreeRelativePath caseInsensitive "/data/ARC" "/data/ARC/x/y")
                        .toEqual (Some "x/y")

                    Vitest
                        .expect(FileTreeCreator.toTreeRelativePath caseInsensitive "/data/ARC" "/data/ARC")
                        .toEqual (Some "")
        )

        Vitest.test (
            "rejects traversal segments and paths outside the root under both flags",
            fun () ->
                for caseInsensitive in [ false; true ] do
                    Vitest
                        .expect(FileTreeCreator.toTreeRelativePath caseInsensitive "/data/ARC" "/data/ARC/../x")
                        .toEqual
                        None

                    Vitest.expect(FileTreeCreator.toTreeRelativePath caseInsensitive "/data/ARC" "/data/ARCx/y").toEqual
                        None

                    Vitest.expect(FileTreeCreator.toTreeRelativePath caseInsensitive "" "/data/ARC/x").toEqual None
        )

        Vitest.test (
            "LoadDirectory refuses a path that differs from the root only by case on a case-sensitive volume",
            fun () -> promise {
                let! parent = TestHelpers.createTempDirectoryAsync "arcitisa-case-root-"

                try
                    let root = join [| parent; "ARC" |]
                    do! mkdirAsync' root
                    do! mkdirAsync' (join [| parent; "arc"; "x" |])

                    let vault = ArcVault(TestHelpers.testWindow ())
                    vault.path <- Some root
                    vault.isCaseInsensitive <- false

                    match! vault.FileTree.LoadDirectory "../arc/x" with
                    | Ok _ -> failwith "Expected the path to be refused."
                    | Error error -> Vitest.expect(error.Message).toContain "outside the ARC"

                    do! TestHelpers.removeDirectoryAsync parent
                with error ->
                    do! TestHelpers.removeDirectoryAsync parent
                    return raise error
            }
        )
)

Vitest.describe (
    "final review fixes of the lazy file tree IPC",
    fun () ->
        let withRegisteredArc (windowId: int) (body: ArcVault -> JS.Promise<unit>) =
            TestHelpers.withTempArcWith
                "arcitisa-final-tree-"
                "FinalTreeArc"
                (fun arc -> arc.AddAssay(ARCtrl.ArcAssay("A1")))
                (fun arcPath -> promise {
                    let vault = TestHelpers.registerVault windowId arcPath
                    do! vault.LoadArc()
                    do! vault.FileTree.EnqueueScan()

                    try
                        do! body vault
                    finally
                        ARC_VAULTS.Vaults.Remove windowId |> ignore
                })

        Vitest.test (
            "AddArcFile puts a new entity folder and its file into the tree and publishes them",
            fun () ->
                withRegisteredArc
                    93
                    (fun vault -> promise {
                        let root = FileTreeCreator.normalizeRootPath vault.path.Value
                        let published = ResizeArray<FileTreeChange>()
                        vault.FileTree.Writer.Publish <- published.Add

                        let request =
                            Arcitisa.Electron.Shared.FileIOHelper.FileContentDTO.fromArcFile (
                                Arcitisa.Components.Shared.ARCtrlHelper.ArcFiles.Assay(ARCtrl.ArcAssay.init "Added")
                            )
                            |> Option.get

                        match! vault.AddArcFile request with
                        | Error error -> failwith error.Message
                        | Ok() -> ()

                        Vitest.expect(vault.FileTree.Writer.Tree.IsLoaded(root + "/assays/Added")).toBe true

                        Vitest
                            .expect((vault.FileTree.Writer.Tree.TryFind(root + "/assays/Added/isa.assay.xlsx")).IsSome)
                            .toBe
                            true

                        Vitest
                            .expect(
                                published
                                |> Seq.exists (fun change ->
                                    change.ChangedDirectories |> Array.contains (root + "/assays/Added")
                                )
                            )
                            .toBe
                            true
                    })
        )

        Vitest.test (
            "a folder name that ends in whitespace loads through loadDirectory",
            TestOptions(skip = isWindows),
            fun () ->
                withRegisteredArc
                    94
                    (fun vault -> promise {
                        let folder = join [| vault.path.Value; "assays"; "A1"; "data " |]
                        do! mkdirAsync' folder
                        do! writeAsync (join [| folder; "x.txt" |])
                        let api = Main.IPC.ArcVaultsApi.api (TestHelpers.ipcEvent 94)

                        let! loaded = api.loadDirectory "assays/A1/data "
                        let loaded = loaded |> Result.defaultWith (fun error -> failwith error.Message)

                        Vitest.expect(loaded.directories.[0].directoryPath).toBe "assays/A1/data "

                        Vitest
                            .expect(loaded.directories.[0].children |> Array.map _.path)
                            .toEqual ([| "assays/A1/data /x.txt" |])
                    })
        )
)
