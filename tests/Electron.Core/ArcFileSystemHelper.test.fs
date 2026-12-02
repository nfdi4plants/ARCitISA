module ElectronCore.ArcFileSystemHelperTests

open System
open Fable.Core
open Fable.Core.JsInterop
open Main.Bindings.Path
open Main.Services.FileSystem
open Main.Services.FileSystem.FileSystemIO
open Main.Helper.ArcPathContainment
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.FileIOTypes
open Arcitisa.Electron.Shared.RenamePathRules
open Vitest

let private fsPromisesDynamic: obj = importAll "fs/promises"
let private newGuidN () = Guid.NewGuid().ToString("N")

[<Emit("Object.assign(new Error($0), { code: $1 })")>]
let private nodeError (message: string) (code: string) : exn = jsNative

[<Import("symlink", "fs/promises")>]
let private symlinkAsync (target: string, path: string) : JS.Promise<unit> = jsNative

/// File modes and special files behave differently on Windows, and root ignores file modes.
let private skipOnWindowsOrRoot () =
    TestHelpers.nodePlatform () = "win32" || TestHelpers.runsAsRoot ()

let private withAssayArc =
    TestHelpers.withTempArcWith
        "arcitisa-generic-fs-"
        "GenericFileSystemArc"
        (fun arc -> arc.InitAssay("AssayA") |> ignore)

let private renameRequest relativePath newName = {
    relativePath = relativePath
    newName = newName
}

let private moveRequest sourcePath targetPath overwrite = {
    sourceRelativePath = sourcePath
    targetRelativePath = targetPath
    overwrite = overwrite
}

let private createItemRequest parentPath name kind = {
    parentPath = parentPath
    name = name
    kind = kind
}

let private absoluteArcPath arcPath relativePath =
    relativePath
    |> PathHelpers.normalizePath
    |> fun path -> path.Split([| '/' |], StringSplitOptions.RemoveEmptyEntries)
    |> Array.append [| arcPath |]
    |> join

let private renameItemOrFail arcPath request = promise {
    match! ArcFileSystemHelper.renameGenericFileSystemItemOnDisk arcPath request with
    | Error error -> return failwith error.Message
    | Ok() -> return ()
}

/// The create without the folders that a failed create leaves behind.
let private createItem arcPath request =
    ArcFileSystemHelper.createFileSystemItemOnDisk arcPath request
    |> Promise.map (Result.mapError fst)

let private createItemOrFail arcPath request = promise {
    match! createItem arcPath request with
    | Error error -> return failwith error.Message
    | Ok createdPath -> return createdPath
}

let private moveItemOrFail arcPath request = promise {
    match! ArcFileSystemHelper.moveGenericFileSystemItemOnDisk arcPath request with
    | Error error -> return failwith error.Message
    | Ok() -> return ()
}

let private deleteItemOrFail arcPath relativePath = promise {
    match! ArcFileSystemHelper.deleteGenericFileSystemItemOnDisk arcPath relativePath with
    | Error error -> return failwith error.Message
    | Ok() -> return ()
}

let private expectRelativePathExists arcPath relativePath expected = promise {
    let! exists = TestHelpers.pathExistsAsync (absoluteArcPath arcPath relativePath)
    Vitest.expect(exists).toBe (expected)
}

let private expectPathExistsRequest arcPath relativePath expected = promise {
    match tryResolveArcRelativePath arcPath relativePath with
    | Error error -> return failwith error.Message
    | Ok absolutePath ->
        let! exists = pathExistsAsync absolutePath
        Vitest.expect(exists).toBe (expected)
}

let private writeRelativeFileAsync arcPath relativePath content = promise {
    let absolutePath = absoluteArcPath arcPath relativePath

    let! _ =
        fsPromisesDynamic?writeFile (absolutePath, content, "utf8")
        |> unbox<JS.Promise<obj>>

    return ()
}

let private createRelativeDirectoryAsync arcPath relativePath = promise {
    let absolutePath = absoluteArcPath arcPath relativePath

    let! _ =
        fsPromisesDynamic?mkdir (absolutePath, createObj [ "recursive" ==> true ])
        |> unbox<JS.Promise<obj>>

    return ()
}

let private acceptImportedFiles () = promise { return Ok() }

let private importWithoutCancellation arcPath targetRelativePath sourcePaths =
    ArcFileSystemHelper.importExternalFilesOnDisk
        arcPath
        targetRelativePath
        sourcePaths
        ignore
        (fun () -> false)
        ignore
        acceptImportedFiles

/// Imports without cancellation and fails unless the import completes.
let private importSuccessfully arcPath targetRelativePath sourcePaths = promise {
    match! importWithoutCancellation arcPath targetRelativePath sourcePaths with
    | Error error -> return failwith error.Message
    | Ok ImportExternalFilesResult.Cancelled -> return failwith "Expected import to complete."
    | Ok(ImportExternalFilesResult.Completed _) -> return ()
}

let private readRelativeFileAsync rootPath relativePath =
    Main.Bindings.Filesystem.readFileAsync
        (absoluteArcPath rootPath relativePath)
        Main.Bindings.Filesystem.TextEncoding.Utf8

let private expectNoTemporaryImportDirectory arcPath relativePath = promise {
    let! entries = Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath relativePath)
    Vitest.expect(entries |> Array.exists _.StartsWith(".arcitisa-import-")).toBe (false)
}

/// Creates `<temp root>/external/Run1` with nested files and an empty folder, and returns its path.
let private createExternalRunFolderAsync arcPath = promise {
    let sourceRoot = dirname arcPath
    do! createRelativeDirectoryAsync sourceRoot "external/Run1/raw"
    do! createRelativeDirectoryAsync sourceRoot "external/Run1/empty"
    do! writeRelativeFileAsync sourceRoot "external/Run1/notes.txt" "run notes"
    do! writeRelativeFileAsync sourceRoot "external/Run1/raw/results.csv" "a,b"
    return absoluteArcPath sourceRoot "external/Run1"
}

type private RejectedImport = {
    Description: string
    /// Prepares the ARC and the source, and returns the source file or folder to import.
    PrepareSource: string -> JS.Promise<string>
    TargetRelativePath: string
    ExpectedError: string
    /// Exists only if the import wrote something.
    AbsentRelativePath: string
}

let private rejectedImports = [
    {
        Description = "a folder named like a main ARC folder that exists in the target"
        PrepareSource =
            fun arcPath -> promise {
                let sourceRoot = dirname arcPath
                do! createRelativeDirectoryAsync sourceRoot "external/assays/raw"
                return absoluteArcPath sourceRoot "external/assays"
            }
        TargetRelativePath = ""
        ExpectedError = "Cannot import 'assays' because an item with that name already exists."
        AbsentRelativePath = "assays/raw"
    }
    {
        Description = "a folder named like a managed assay folder that exists in the target"
        PrepareSource =
            fun arcPath -> promise {
                let sourceRoot = dirname arcPath
                do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                do! createRelativeDirectoryAsync sourceRoot "external/dataset/raw"
                return absoluteArcPath sourceRoot "external/dataset"
            }
        TargetRelativePath = "assays/AssayA"
        ExpectedError = "Cannot import 'dataset' because an item with that name already exists."
        AbsentRelativePath = "assays/AssayA/dataset/raw"
    }
    {
        Description = "a folder into itself"
        PrepareSource =
            fun arcPath -> promise {
                do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                return absoluteArcPath arcPath "assays/AssayA"
            }
        TargetRelativePath = "assays/AssayA/dataset"
        ExpectedError = "Cannot import folder 'AssayA' into itself."
        AbsentRelativePath = "assays/AssayA/dataset/AssayA"
    }
    {
        Description = "a folder over an existing folder with the same name"
        PrepareSource =
            fun arcPath -> promise {
                do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset/Run1"
                return! createExternalRunFolderAsync arcPath
            }
        TargetRelativePath = "assays/AssayA/dataset"
        ExpectedError = "Cannot import 'Run1' because an item with that name already exists."
        AbsentRelativePath = "assays/AssayA/dataset/Run1/raw"
    }
]

let private expectErrorContaining (expectedMessagePart: string) (result: Result<'T, exn>) =
    match result with
    | Ok value -> failwith $"Expected an error containing '{expectedMessagePart}', but the operation returned {value}."
    | Error error -> Vitest.expect(error.Message).toContain (expectedMessagePart)

let private expectRoute (relativePath: string) expected actual =
    if actual <> expected then
        failwith $"Expected '{relativePath}' to route to {expected}, but it routed to {actual}."

let private expectDeleteRoute arcPath relativePath expected = promise {
    let! route = ArcFileSystemHelper.resolveDeletePathRouteAsync arcPath relativePath
    expectRoute relativePath expected route
}

let private expectGenericRename arcPath relativePath expected = promise {
    let! isGenericRename = ArcFileSystemHelper.isGenericRenamePathAsync arcPath relativePath
    expectRoute relativePath expected isGenericRename
}

Vitest.describe (
    "ArcFileSystemHelper generic filesystem operations",
    fun () ->

        Vitest.test (
            "temporary import directory name matches the watcher ignore convention",
            fun () ->
                let directoryName = ArcFileSystemHelper.createTemporaryImportDirectoryName ()
                let exactPattern = """^\.arcitisa-import-[0-9a-f]{32}$"""

                Vitest.expect(System.Text.RegularExpressions.Regex.IsMatch(directoryName, exactPattern)).toBe (true)

                Vitest
                    .expect(Main.ArcVaultHelper.isFileWatcherPathIgnored $"C:/arc/{directoryName}/file.txt")
                    .toBe (true)
        )

        Vitest.test (
            "ignores LFS backup paths while accepting regular files",
            fun () ->
                let guidSuffix = String.replicate 32 "a"
                let backupPath = $"C:/arc/data.bin.vcs-lfs-backup-{guidSuffix}"

                Vitest.expect(Main.ArcVaultHelper.isFileWatcherPathIgnored backupPath).toBe (true)

                Vitest.expect(Main.ArcVaultHelper.isFileWatcherPathIgnored "C:/arc/data.bin").toBe (false)
        )

        Vitest.test (
            "ignores the lock files of open Office and LibreOffice documents, but not regular files or folders",
            fun () ->
                // Excel writes `~$Book1.xlsx` next to an open `Book1.xlsx`; `.~$` is kept for older matches.
                for lockFilePath in
                    [
                        "C:/arc/~$Book1.xlsx"
                        "C:/arc/assays/AssayA/~$Report.docx"
                        "C:/arc/.~$Book1.xlsx"
                        "C:/arc/.~lock.Book1.xlsx#"
                    ] do
                    Vitest.expect(Main.ArcVaultHelper.isFileWatcherPathIgnored lockFilePath).toBe (true)

                for regularPath in
                    [
                        "C:/arc/Book1.xlsx"
                        "C:/arc/data~$1.xlsx"
                        "C:/arc/~$drafts"
                        "C:/arc/~$drafts/notes.md"
                    ] do
                    Vitest.expect(Main.ArcVaultHelper.isFileWatcherPathIgnored regularPath).toBe (false)
        )

        Vitest.test (
            "checks whether relative files and directories exist",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! createRelativeDirectoryAsync arcPath "notes/existing-note"
                    do! writeRelativeFileAsync arcPath "notes/existing-note/existing-note.md" "hello"

                    do! expectPathExistsRequest arcPath "notes/existing-note/existing-note.md" true
                    do! expectPathExistsRequest arcPath "notes/existing-note" true
                })
        )

        Vitest.test (
            "reports missing safe relative paths as absent",
            fun () ->
                withAssayArc (fun arcPath -> promise { do! expectPathExistsRequest arcPath "notes/missing-note" false })
        )

        Vitest.test (
            "rejects unsafe path existence requests",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    match tryResolveArcRelativePath arcPath "../outside" with
                    | Ok _ -> failwith "Expected traversal path to be rejected."
                    | Error error -> Vitest.expect(error.Message.Length > 0).toBe (true)

                    match tryResolveArcRelativePath arcPath arcPath with
                    | Ok _ -> failwith "Expected absolute path to be rejected."
                    | Error error -> Vitest.expect(error.Message.Length > 0).toBe (true)
                })
        )

        Vitest.test (
            "creates generic folders through the ARCtrl-backed create path",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    match!
                        createItem arcPath (createItemRequest "assays/AssayA" "attachments" FileSystemItemKind.Folder)
                    with
                    | Error error -> failwith error.Message
                    | Ok createdPath ->
                        Vitest.expect(createdPath).toBe ("assays/AssayA/attachments")

                        let! isDirectory =
                            ARCtrl.FileSystemHelper.directoryExistsAsync (absoluteArcPath arcPath createdPath)

                        Vitest.expect(isDirectory).toBe (true)
                })
        )

        Vitest.test (
            "creates the missing folders of a nested name and reuses the folders that exist",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! guidePath =
                        createItemOrFail arcPath (createItemRequest "" "docs/guide.md" FileSystemItemKind.File)

                    Vitest.expect(guidePath).toBe "docs/guide.md"
                    do! expectRelativePathExists arcPath "docs/guide.md" true

                    let! setupPath =
                        createItemOrFail arcPath (createItemRequest "" "docs/howto/setup.md" FileSystemItemKind.File)

                    Vitest.expect(setupPath).toBe "docs/howto/setup.md"
                    do! expectRelativePathExists arcPath "docs/howto/setup.md" true
                    do! expectRelativePathExists arcPath "docs/guide.md" true

                    let! folderPath =
                        createItemOrFail
                            arcPath
                            (createItemRequest "assays/AssayA" "attachments/raw/day1" FileSystemItemKind.Folder)

                    Vitest.expect(folderPath).toBe "assays/AssayA/attachments/raw/day1"

                    let! isDirectory =
                        ARCtrl.FileSystemHelper.directoryExistsAsync (absoluteArcPath arcPath folderPath)

                    Vitest.expect(isDirectory).toBe true
                })
        )

        Vitest.test (
            "refuses a nested name that breaks a rule on the way and writes no folder of it",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    // assays exists and is used as it is, but NewAssay would be a new entity folder.
                    let! entityResult =
                        createItem arcPath (createItemRequest "" "assays/NewAssay/notes.md" FileSystemItemKind.File)

                    Vitest.expect(entityResult.IsError).toBe true
                    do! expectRelativePathExists arcPath "assays/NewAssay" false

                    // docs would be new and is allowed, .git below it is not, so docs is not written either.
                    let! gitResult =
                        createItem arcPath (createItemRequest "" "docs/.git/notes.md" FileSystemItemKind.File)

                    expectErrorContaining "'.git'" gitResult
                    do! expectRelativePathExists arcPath "docs" false

                    let! _ = createItemOrFail arcPath (createItemRequest "" "readme.txt" FileSystemItemKind.File)

                    let! fileResult =
                        createItem arcPath (createItemRequest "" "readme.txt/notes.md" FileSystemItemKind.File)

                    expectErrorContaining "'readme.txt'" fileResult

                    let! existingResult =
                        createItem arcPath (createItemRequest "" "readme.txt" FileSystemItemKind.File)

                    expectErrorContaining "'readme.txt'" existingResult
                })
        )

        Vitest.test (
            "tryFindOtherCaseEntry finds an entry that differs only in case and prefers an exact match",
            fun () ->
                let find = ArcFileSystemHelper.tryFindOtherCaseEntry
                Vitest.expect(find [| "data"; "docs" |] "Docs").toEqual (Some "docs")
                Vitest.expect(find [| "docs"; "Docs" |] "Docs").toEqual None
                Vitest.expect(find [| "data" |] "docs").toEqual None
        )

        Vitest.test (
            "refuses a nested name that reaches an existing folder with another case",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! _ = createItemOrFail arcPath (createItemRequest "" "docs" FileSystemItemKind.Folder)
                    let! caseInsensitive = TestHelpers.pathExistsAsync (absoluteArcPath arcPath "DOCS")

                    // A file system that compares case has no folder 'Docs' yet, so the create is valid there.
                    if caseInsensitive then
                        let! result = createItem arcPath (createItemRequest "" "Docs/guide.md" FileSystemItemKind.File)

                        match result with
                        // The error names the spelling on disk.
                        | Error error -> Vitest.expect(error.Message).toContain "'docs'"
                        | Ok createdPath -> failwith $"Expected the create to be refused: {createdPath}"

                        do! expectRelativePathExists arcPath "docs/guide.md" false
                })
        )

        Vitest.test (
            "keeps the folders a failed create made and names them in the error",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    // No file system accepts a name of 300 characters, so the file write fails after the folders.
                    let longName = String.replicate 300 "a"
                    let name = $"kept/deeper/{longName}.md"

                    match!
                        ArcFileSystemHelper.createFileSystemItemOnDisk
                            arcPath
                            (createItemRequest "" name FileSystemItemKind.File)
                    with
                    | Ok createdPath -> failwith $"Expected the create to fail: {createdPath}"
                    | Error(error, createdFolders) ->
                        Vitest.expect(createdFolders).toEqual [ "kept"; "kept/deeper" ]

                        Vitest.expect(error.Message).toContain "'kept', 'kept/deeper'"

                    do! expectRelativePathExists arcPath "kept/deeper" true
                })
        )

        Vitest.test (
            "createdPathChain lists the paths from below the parent down to the target",
            fun () ->
                Vitest.expect(ArcFileSystemHelper.createdPathChain "" "docs/howto/setup.md").toEqual [
                    "docs"
                    "docs/howto"
                    "docs/howto/setup.md"
                ]

                Vitest.expect(ArcFileSystemHelper.createdPathChain "assays/AssayA" "assays/AssayA/notes.md").toEqual [
                    "assays/AssayA/notes.md"
                ]
        )

        Vitest.test (
            "imports an external file into an ARC folder",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourcePath = join [| dirname arcPath; "external.txt" |]
                    do! writeRelativeFileAsync (dirname arcPath) "external.txt" "imported content"

                    let progress = ResizeArray<FileImportProgress>()

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA"
                            [| sourcePath |]
                            progress.Add
                            (fun () -> false)
                            ignore
                            acceptImportedFiles
                    with
                    | Error error -> failwith error.Message
                    | Ok ImportExternalFilesResult.Cancelled -> failwith "Expected import to complete."
                    | Ok(ImportExternalFilesResult.Completed _) ->
                        let importedPath = absoluteArcPath arcPath "assays/AssayA/external.txt"

                        let! importedContent =
                            fsPromisesDynamic?readFile (importedPath, "utf8") |> unbox<JS.Promise<string>>

                        Vitest.expect(importedContent).toBe ("imported content")

                        Vitest
                            .expect(progress |> Seq.map _.step |> Seq.toArray)
                            .toEqual (
                                [|
                                    FileImportStep.Scanning
                                    FileImportStep.Copying
                                    FileImportStep.Copying
                                    FileImportStep.Publishing
                                    FileImportStep.Publishing
                                |]
                            )
                })
        )

        Vitest.test (
            "cancels a folder import while it is copied into the staging folder",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let mutable cancelRequested = false

                    // The first Copying report with a count comes after the first entry is staged.
                    let onProgress progress =
                        if progress.step = FileImportStep.Copying && progress.completedItems > 0 then
                            cancelRequested <- true

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA/dataset"
                            [| sourcePath |]
                            onProgress
                            (fun () -> cancelRequested)
                            ignore
                            acceptImportedFiles
                    with
                    | Error error -> failwith error.Message
                    | Ok(ImportExternalFilesResult.Completed _) -> failwith "Expected import cancellation."
                    | Ok ImportExternalFilesResult.Cancelled ->
                        do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                        do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "cancels an import without leaving temporary or imported files",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceDirectory = dirname arcPath
                    let firstName = $"cancel-first-{newGuidN ()}.txt"
                    let secondName = $"cancel-second-{newGuidN ()}.txt"
                    do! writeRelativeFileAsync sourceDirectory firstName "first"
                    do! writeRelativeFileAsync sourceDirectory secondName "second"

                    let mutable cancelRequested = false

                    let onProgress progress =
                        if progress.step = FileImportStep.Copying && progress.completedItems > 0 then
                            cancelRequested <- true

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA"
                            [|
                                join [| sourceDirectory; firstName |]
                                join [| sourceDirectory; secondName |]
                            |]
                            onProgress
                            (fun () -> cancelRequested)
                            ignore
                            acceptImportedFiles
                    with
                    | Error error -> failwith error.Message
                    | Ok(ImportExternalFilesResult.Completed _) -> failwith "Expected import cancellation."
                    | Ok ImportExternalFilesResult.Cancelled ->
                        let targetDirectory = absoluteArcPath arcPath "assays/AssayA"
                        let! firstExists = pathExistsAsync (join [| targetDirectory; firstName |])
                        let! secondExists = pathExistsAsync (join [| targetDirectory; secondName |])
                        let! targetEntries = fsPromisesDynamic?readdir targetDirectory |> unbox<JS.Promise<string[]>>

                        let! arcParentEntries =
                            fsPromisesDynamic?readdir (dirname arcPath) |> unbox<JS.Promise<string[]>>

                        Vitest.expect(firstExists).toBe (false)
                        Vitest.expect(secondExists).toBe (false)
                        Vitest.expect(targetEntries |> Array.exists _.StartsWith(".arcitisa-import-")).toBe (false)
                        Vitest.expect(arcParentEntries |> Array.exists _.StartsWith(".arcitisa-import-")).toBe (false)
                })
        )

        Vitest.test (
            "rolls back imported files when post-import validation fails",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceDirectory = dirname arcPath
                    let fileName = $"invalid-arc-import-{newGuidN ()}.xlsx"
                    let sourcePath = join [| sourceDirectory; fileName |]
                    do! writeRelativeFileAsync sourceDirectory fileName "malformed ARC workbook"

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA"
                            [| sourcePath |]
                            ignore
                            (fun () -> false)
                            ignore
                            (fun () -> promise { return Error(exn "ARC synchronization failed") })
                    with
                    | Ok outcome -> failwith $"Expected validation failure, got {outcome}."
                    | Error error ->
                        Vitest.expect(error.Message).toContain ("ARC synchronization failed")

                        let importedPath = absoluteArcPath arcPath $"assays/AssayA/{fileName}"
                        let! importedFileExists = pathExistsAsync importedPath
                        Vitest.expect(importedFileExists).toBe (false)
                })
        )

        Vitest.test (
            "rejects a picked file that no longer exists and writes nothing",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceDirectory = dirname arcPath
                    let firstName = $"error-first-{newGuidN ()}.txt"
                    let missingName = $"missing-{newGuidN ()}.txt"
                    do! writeRelativeFileAsync sourceDirectory firstName "first"

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA"
                            [|
                                join [| sourceDirectory; firstName |]
                                join [| sourceDirectory; missingName |]
                            |]
                            ignore
                            (fun () -> false)
                            ignore
                            acceptImportedFiles
                    with
                    | Ok outcome -> failwith $"Expected import failure, got {outcome}."
                    | Error error ->
                        Vitest
                            .expect(error.Message)
                            .toContain (
                                $"Cannot import '{missingName}' because it or the item its link points to no longer exists."
                            )

                        let targetDirectory = absoluteArcPath arcPath "assays/AssayA"
                        let! firstExists = pathExistsAsync (join [| targetDirectory; firstName |])
                        let! entries = fsPromisesDynamic?readdir targetDirectory |> unbox<JS.Promise<string[]>>

                        Vitest.expect(firstExists).toBe (false)
                        Vitest.expect(entries |> Array.exists _.StartsWith(".arcitisa-import-")).toBe (false)
                })
        )

        Vitest.test (
            "keeps published files when only staging-directory cleanup fails",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceDirectory = dirname arcPath
                    let fileName = $"cleanup-failure-{newGuidN ()}.txt"
                    let sourcePath = join [| sourceDirectory; fileName |]
                    let mutable cleanupErrorWasLogged = false
                    let lifecycleOrder = ResizeArray<string>()
                    do! writeRelativeFileAsync sourceDirectory fileName "published content"

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDiskWithTemporaryCleanup
                            (fun _ ->
                                lifecycleOrder.Add "cleanup"
                                JS.Constructors.Promise.reject (nodeError "staging directory busy" "EBUSY")
                            )
                            (fun _ -> cleanupErrorWasLogged <- true)
                            arcPath
                            "assays/AssayA"
                            [| sourcePath |]
                            ignore
                            (fun () -> false)
                            (fun () -> lifecycleOrder.Add "published")
                            (fun () -> promise {
                                lifecycleOrder.Add "validate"
                                return Ok()
                            })
                    with
                    | Error error -> failwith error.Message
                    | Ok ImportExternalFilesResult.Cancelled -> failwith "Expected import to complete."
                    | Ok(ImportExternalFilesResult.Completed _) ->
                        let importedPath = absoluteArcPath arcPath $"assays/AssayA/{fileName}"
                        let! importedFileExists = pathExistsAsync importedPath
                        Vitest.expect(importedFileExists).toBe (true)
                        Vitest.expect(cleanupErrorWasLogged).toBe (true)
                        Vitest.expect(lifecycleOrder.[0]).toBe ("published")
                        Vitest.expect(lifecycleOrder.[lifecycleOrder.Count - 1]).toBe ("validate")

                        Vitest
                            .expect(
                                lifecycleOrder
                                |> Seq.skip 1
                                |> Seq.take (lifecycleOrder.Count - 2)
                                |> Seq.forall ((=) "cleanup")
                            )
                            .toBe (true)
                })
        )

        Vitest.test (
            "reports only the picked top-level folders as imported folder paths",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! folderPath = createExternalRunFolderAsync arcPath
                    let filePath = join [| dirname arcPath; "picked.txt" |]
                    do! writeRelativeFileAsync (dirname arcPath) "picked.txt" "picked content"

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA"
                            [| filePath; folderPath |]
                            ignore
                            (fun () -> false)
                            ignore
                            acceptImportedFiles
                    with
                    | Error error -> failwith error.Message
                    | Ok ImportExternalFilesResult.Cancelled -> failwith "Expected import to complete."
                    | Ok(ImportExternalFilesResult.Completed importedFolderPaths) ->
                        Vitest.expect(importedFolderPaths).toEqual ([| "assays/AssayA/Run1" |])

                    let onlyFilePath = join [| dirname arcPath; "only.txt" |]
                    do! writeRelativeFileAsync (dirname arcPath) "only.txt" "only content"

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA"
                            [| onlyFilePath |]
                            ignore
                            (fun () -> false)
                            ignore
                            acceptImportedFiles
                    with
                    | Error error -> failwith error.Message
                    | Ok ImportExternalFilesResult.Cancelled -> failwith "Expected import to complete."
                    | Ok(ImportExternalFilesResult.Completed importedFolderPaths) ->
                        Vitest.expect(importedFolderPaths).toEqual ([||])

                    let importFolderInto (target: string) (name: string) = promise {
                        do! createRelativeDirectoryAsync (dirname arcPath) $"external/{name}"
                        do! writeRelativeFileAsync (dirname arcPath) $"external/{name}/a.txt" "a"

                        match!
                            ArcFileSystemHelper.importExternalFilesOnDisk
                                arcPath
                                target
                                [| absoluteArcPath (dirname arcPath) $"external/{name}" |]
                                ignore
                                (fun () -> false)
                                ignore
                                acceptImportedFiles
                        with
                        | Error error -> return failwith error.Message
                        | Ok ImportExternalFilesResult.Cancelled -> return failwith "Expected import to complete."
                        | Ok(ImportExternalFilesResult.Completed importedFolderPaths) -> return importedFolderPaths
                    }

                    let! rootPaths = importFolderInto "" "RootRun"
                    Vitest.expect(rootPaths).toEqual ([| "RootRun" |])

                    let! slashPaths = importFolderInto "assays/AssayA/" "SlashRun"
                    Vitest.expect(slashPaths).toEqual ([| "assays/AssayA/SlashRun" |])
                })
        )

        Vitest.test (
            "does not overwrite an existing destination file",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let fileName = $"existing-{newGuidN ()}.txt"
                    let sourceDirectory = dirname arcPath
                    do! writeRelativeFileAsync sourceDirectory fileName "new content"
                    do! writeRelativeFileAsync arcPath $"assays/AssayA/{fileName}" "original content"

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA"
                            [| join [| sourceDirectory; fileName |] |]
                            ignore
                            (fun () -> false)
                            ignore
                            acceptImportedFiles
                    with
                    | Ok outcome -> failwith $"Expected destination conflict, got {outcome}."
                    | Error error ->
                        Vitest.expect(error.Message).toContain ("because an item with that name already exists")

                        let destinationPath = absoluteArcPath arcPath $"assays/AssayA/{fileName}"

                        let! content =
                            fsPromisesDynamic?readFile (destinationPath, "utf8")
                            |> unbox<JS.Promise<string>>

                        Vitest.expect(content).toBe ("original content")
                })
        )

        Vitest.test (
            "imports an external folder with its nested files and empty folders",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA/dataset"
                            [| sourcePath |]
                            ignore
                            (fun () -> false)
                            ignore
                            acceptImportedFiles
                    with
                    | Error error -> failwith error.Message
                    | Ok ImportExternalFilesResult.Cancelled -> failwith "Expected import to complete."
                    | Ok(ImportExternalFilesResult.Completed _) ->
                        let! notes = readRelativeFileAsync arcPath "assays/AssayA/dataset/Run1/notes.txt"
                        let! results = readRelativeFileAsync arcPath "assays/AssayA/dataset/Run1/raw/results.csv"

                        let! emptyFolderExists =
                            ARCtrl.FileSystemHelper.directoryExistsAsync (
                                absoluteArcPath arcPath "assays/AssayA/dataset/Run1/empty"
                            )

                        let! generatedGitKeep =
                            readRelativeFileAsync arcPath "assays/AssayA/dataset/Run1/empty/.gitkeep"

                        Vitest.expect(notes).toBe ("run notes")
                        Vitest.expect(results).toBe ("a,b")
                        Vitest.expect(emptyFolderExists).toBe (true)
                        Vitest.expect(generatedGitKeep).toBe ("")
                        do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "writes a .gitkeep into a picked empty folder",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    do! createRelativeDirectoryAsync (dirname arcPath) "emptyPick"

                    do!
                        importSuccessfully arcPath "assays/AssayA/dataset" [|
                            join [| dirname arcPath; "emptyPick" |]
                        |]

                    let! gitKeep = readRelativeFileAsync arcPath "assays/AssayA/dataset/emptyPick/.gitkeep"

                    Vitest.expect(gitKeep).toBe ("")
                })
        )

        Vitest.test (
            "writes a .gitkeep only into the innermost empty folder of nested empty folders",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    do! createRelativeDirectoryAsync (dirname arcPath) "nestedPick/a/b"

                    do!
                        importSuccessfully arcPath "assays/AssayA/dataset" [|
                            join [| dirname arcPath; "nestedPick" |]
                        |]

                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/nestedPick/a/b/.gitkeep" true
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/nestedPick/a/.gitkeep" false
                })
        )

        Vitest.test (
            "does not write a .gitkeep into an imported folder that has content",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    do! importSuccessfully arcPath "assays/AssayA/dataset" [| sourcePath |]

                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1/.gitkeep" false
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1/raw/.gitkeep" false
                })
        )

        Vitest.test (
            "reports scanning, then copying and publishing progress for every item",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let updates = ResizeArray<FileImportProgress>()
                    // Three folders, two source files, and the empty folder's generated .gitkeep.
                    let itemCount = 6

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA/dataset"
                            [| sourcePath |]
                            updates.Add
                            (fun () -> false)
                            ignore
                            acceptImportedFiles
                    with
                    | Error error -> failwith error.Message
                    | Ok ImportExternalFilesResult.Cancelled -> failwith "Expected import to complete."
                    | Ok(ImportExternalFilesResult.Completed _) ->
                        let expected = [|
                            {
                                step = FileImportStep.Scanning
                                completedItems = 0
                                totalItems = 0
                            }
                            for i in 0..itemCount do
                                {
                                    step = FileImportStep.Copying
                                    completedItems = i
                                    totalItems = itemCount
                                }
                            for i in 0..itemCount do
                                {
                                    step = FileImportStep.Publishing
                                    completedItems = i
                                    totalItems = itemCount
                                }
                        |]

                        Vitest.expect(updates.ToArray()).toEqual (expected)
                })
        )

        Vitest.test (
            "rejects a picked drive root with a clear message and writes nothing",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    let! entriesBefore =
                        Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath "assays/AssayA/dataset")

                    let rec rootOf path =
                        let parent = dirname path
                        if parent = path then path else rootOf parent

                    match! importWithoutCancellation arcPath "assays/AssayA/dataset" [| rootOf arcPath |] with
                    | Error error ->
                        Vitest
                            .expect(error.Message)
                            .toBe ("Cannot import a whole drive. Pick a folder on the drive instead.")
                    | Ok _ -> failwith "Expected the drive root to be rejected."

                    let! targetEntries =
                        Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath "assays/AssayA/dataset")

                    Vitest.expect(targetEntries).toEqual entriesBefore
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA"
                })
        )

        Vitest.test (
            "imports folders named like lock files with their contents",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync sourcePath "~$archive.old"
                    do! writeRelativeFileAsync sourcePath "~$archive.old/data.csv" "a,b"
                    let backupFolder = "raw/y.vcs-lfs-backup-" + String.replicate 32 "a"
                    do! createRelativeDirectoryAsync sourcePath backupFolder
                    do! writeRelativeFileAsync sourcePath $"{backupFolder}/data.csv" "c,d"
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    do! importSuccessfully arcPath "assays/AssayA/dataset" [| sourcePath |]

                    let! lockFolderContent =
                        readRelativeFileAsync arcPath "assays/AssayA/dataset/Run1/~$archive.old/data.csv"

                    let! backupFolderContent =
                        readRelativeFileAsync arcPath $"assays/AssayA/dataset/Run1/{backupFolder}/data.csv"

                    Vitest.expect(lockFolderContent).toBe ("a,b")
                    Vitest.expect(backupFolderContent).toBe ("c,d")
                })
        )

        Vitest.test (
            "imports a picked folder named like a lock file",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    do! createRelativeDirectoryAsync (dirname arcPath) "~$archive.old"
                    do! writeRelativeFileAsync (dirname arcPath) "~$archive.old/data.csv" "a,b"

                    do! createRelativeDirectoryAsync (dirname arcPath) ".~lock.data.xlsx#"
                    do! writeRelativeFileAsync (dirname arcPath) ".~lock.data.xlsx#/inner.csv" "c,d"

                    let backupFolderName = "x.vcs-lfs-backup-" + String.replicate 32 "a"
                    do! createRelativeDirectoryAsync (dirname arcPath) backupFolderName
                    do! writeRelativeFileAsync (dirname arcPath) $"{backupFolderName}/data.csv" "e,f"

                    do!
                        importSuccessfully arcPath "assays/AssayA/dataset" [|
                            join [| dirname arcPath; "~$archive.old" |]
                            join [| dirname arcPath; ".~lock.data.xlsx#" |]
                            join [| dirname arcPath; backupFolderName |]
                        |]

                    let! content = readRelativeFileAsync arcPath "assays/AssayA/dataset/~$archive.old/data.csv"

                    let! libreOfficeContent =
                        readRelativeFileAsync arcPath "assays/AssayA/dataset/.~lock.data.xlsx#/inner.csv"

                    Vitest.expect(content).toBe ("a,b")

                    let! backupContent =
                        readRelativeFileAsync arcPath $"assays/AssayA/dataset/{backupFolderName}/data.csv"

                    Vitest.expect(libreOfficeContent).toBe ("c,d")
                    Vitest.expect(backupContent).toBe ("e,f")
                })
        )

        Vitest.test (
            "rolls back a folder import when a source file disappears while it is copied",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    // Planning has finished at this point, so copying into the staging folder is the first
                    // step that misses the file.
                    let removeSourceFile (progress: FileImportProgress) =
                        if progress.step = FileImportStep.Copying && progress.completedItems = 0 then
                            Main.Bindings.Filesystem.unlinkSync (join [| sourcePath; "raw"; "results.csv" |])

                    let! result =
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA/dataset"
                            [| sourcePath |]
                            removeSourceFile
                            (fun () -> false)
                            ignore
                            acceptImportedFiles

                    result |> expectErrorContaining "ENOENT"
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "keeps an item that appears in the target after the checks and stops the import",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let conflictingFolder = absoluteArcPath arcPath "assays/AssayA/dataset/Run1"

                    // Another program creates `Run1` after the import checked that the name is free. The
                    // rollback only removes what the import created, so this folder must survive.
                    let createConflictingFolder (progress: FileImportProgress) =
                        if progress.step = FileImportStep.Copying && progress.completedItems = 0 then
                            Main.Bindings.Filesystem.mkdirSync
                                conflictingFolder
                                (Main.Bindings.Filesystem.MkdirOptions(recursive = true))

                            TestHelpers.writeText (join [| conflictingFolder; "mine.txt" |]) "my data"

                    let! result =
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA/dataset"
                            [| sourcePath |]
                            createConflictingFolder
                            (fun () -> false)
                            ignore
                            acceptImportedFiles

                    result |> expectErrorContaining "EEXIST"
                    let! mine = readRelativeFileAsync arcPath "assays/AssayA/dataset/Run1/mine.txt"
                    Vitest.expect(mine).toBe ("my data")
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1/notes.txt" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "imports several folders picked together, even when their contents share names",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceRoot = dirname arcPath
                    let! firstSourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync sourceRoot "external/Run2"
                    // Only the picked items need unique names, so both folders may contain `notes.txt`.
                    do! writeRelativeFileAsync sourceRoot "external/Run2/notes.txt" "second run notes"
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    do!
                        importSuccessfully arcPath "assays/AssayA/dataset" [|
                            firstSourcePath
                            absoluteArcPath sourceRoot "external/Run2"
                        |]

                    let! firstNotes = readRelativeFileAsync arcPath "assays/AssayA/dataset/Run1/notes.txt"
                    let! secondNotes = readRelativeFileAsync arcPath "assays/AssayA/dataset/Run2/notes.txt"

                    for relativePath in
                        [|
                            "Run1/notes.txt"
                            "Run1/raw/results.csv"
                            "Run2/notes.txt"
                            "Run1/empty/.gitkeep"
                        |] do
                        do! expectRelativePathExists arcPath $"assays/AssayA/dataset/{relativePath}" true

                    Vitest.expect(firstNotes).toBe ("run notes")
                    Vitest.expect(secondNotes).toBe ("second run notes")
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rejects picking two items with the same name, ignoring case, and writes nothing",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceRoot = dirname arcPath
                    do! createRelativeDirectoryAsync sourceRoot "external/a/Run1"
                    do! writeRelativeFileAsync sourceRoot "external/a/Run1/notes.txt" "run notes"
                    let goneTargetPath = absoluteArcPath sourceRoot "external/gone"
                    do! createRelativeDirectoryAsync sourceRoot "external/gone"

                    do!
                        TestHelpers.createFolderLinkAsync
                            goneTargetPath
                            (absoluteArcPath sourceRoot "external/a/Run1/dangling")

                    do! TestHelpers.removeDirectoryAsync goneTargetPath
                    do! createRelativeDirectoryAsync sourceRoot "external/b"
                    do! writeRelativeFileAsync sourceRoot "external/b/run1" "a file named like the folder"
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    let! result =
                        importWithoutCancellation arcPath "assays/AssayA/dataset" [|
                            absoluteArcPath sourceRoot "external/a/Run1"
                            absoluteArcPath sourceRoot "external/b/run1"
                        |]

                    result |> expectErrorContaining "Cannot import multiple items named 'Run1'."
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/run1" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rejects a nested name with a backslash and writes nothing",
            TestOptions(skip = (TestHelpers.nodePlatform () = "win32")),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath

                    let! _ =
                        fsPromisesDynamic?writeFile (join [| sourcePath; "raw"; "a\\b.csv" |], "x", "utf8")
                        |> unbox<JS.Promise<obj>>

                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]

                    result |> expectErrorContaining "must not contain path separators"
                    result |> expectErrorContaining "Run1/raw/a\\b.csv"
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rejects a nested name Windows does not allow and writes nothing",
            TestOptions(skip = (TestHelpers.nodePlatform () = "win32")),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath

                    let! _ =
                        fsPromisesDynamic?writeFile (join [| sourcePath; "raw"; "T12:30:00.csv" |], "x", "utf8")
                        |> unbox<JS.Promise<obj>>

                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]

                    result |> expectErrorContaining "Cannot import 'Run1/raw/T12:30:00.csv'"
                    result |> expectErrorContaining "because Windows does not allow them"
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rejects a nested or picked name that ends with a space and writes nothing",
            TestOptions(skip = (TestHelpers.nodePlatform () = "win32")),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath

                    let! _ =
                        fsPromisesDynamic?writeFile (join [| sourcePath; "raw"; "notes.txt " |], "x", "utf8")
                        |> unbox<JS.Promise<obj>>

                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]

                    result |> expectErrorContaining "starts or ends with a space"
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"

                    // A picked name goes through its own check before any folder is scanned.
                    let pickedPath = join [| dirname arcPath; "picked.txt " |]

                    let! _ = fsPromisesDynamic?writeFile (pickedPath, "x", "utf8") |> unbox<JS.Promise<obj>>
                    let! pickedResult = importWithoutCancellation arcPath "assays/AssayA/dataset" [| pickedPath |]

                    pickedResult
                    |> expectErrorContaining
                        "Cannot import 'picked.txt ' because its name starts or ends with a space."

                    // The relative path helpers trim the name, so the exact path is checked here.
                    Vitest
                        .expect(
                            Main.Bindings.Filesystem.existsSync (
                                join [| arcPath; "assays"; "AssayA"; "dataset"; "picked.txt " |]
                            )
                        )
                        .toBe (false)

                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rejects nested names that differ only by case and writes nothing",
            TestOptions(skip = (TestHelpers.nodePlatform () <> "linux")),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! writeRelativeFileAsync sourcePath "raw/A.csv" "upper"
                    do! writeRelativeFileAsync sourcePath "raw/a.csv" "lower"
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]

                    result |> expectErrorContaining "same name, ignoring case"
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rejects nested names that differ only in Unicode form and writes nothing",
            TestOptions(skip = (TestHelpers.nodePlatform () = "darwin")),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! writeRelativeFileAsync sourcePath "raw/Caf\u00e9.csv" "nfc"
                    do! writeRelativeFileAsync sourcePath "raw/Cafe\u0301.csv" "nfd"
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]

                    result |> expectErrorContaining "already contains an item with the same name."
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rejects a picked item that differs from an existing item only in Unicode form",
            TestOptions(skip = (TestHelpers.nodePlatform () = "darwin")),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceRoot = dirname arcPath
                    let targetPath = "assays/AssayA/dataset"
                    do! createRelativeDirectoryAsync arcPath targetPath
                    do! createRelativeDirectoryAsync sourceRoot "external"
                    do! writeRelativeFileAsync arcPath $"{targetPath}/Caf\u00e9.csv" "existing"
                    do! writeRelativeFileAsync sourceRoot "external/Cafe\u0301.csv" "picked"
                    let! before = Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath targetPath)

                    let! result =
                        importWithoutCancellation arcPath targetPath [|
                            absoluteArcPath sourceRoot "external/Cafe\u0301.csv"
                        |]

                    result
                    |> expectErrorContaining
                        "Cannot import 'Cafe\u0301.csv' because an item with that name already exists."

                    let! after = Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath targetPath)
                    Vitest.expect(after).toEqual (before)
                    let! existing = readRelativeFileAsync arcPath $"{targetPath}/Caf\u00e9.csv"
                    Vitest.expect(existing).toBe ("existing")

                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset2"
                    do! createRelativeDirectoryAsync sourceRoot "one"
                    do! createRelativeDirectoryAsync sourceRoot "two"
                    do! writeRelativeFileAsync sourceRoot "one/Caf\u00e9.csv" "one"
                    do! writeRelativeFileAsync sourceRoot "two/cafe\u0301.csv" "two"

                    let! duplicateResult =
                        importWithoutCancellation arcPath "assays/AssayA/dataset2" [|
                            absoluteArcPath sourceRoot "one/Caf\u00e9.csv"
                            absoluteArcPath sourceRoot "two/cafe\u0301.csv"
                        |]

                    duplicateResult |> expectErrorContaining "Cannot import multiple items named"

                    let! target2 =
                        Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath "assays/AssayA/dataset2")

                    Vitest.expect(target2.Length).toBe (0)
                })
        )

        Vitest.test (
            "rejects an item named .git inside a picked folder or as a picked item and writes nothing",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceRoot = dirname arcPath
                    let targetPath = "assays/AssayA/dataset"
                    do! createRelativeDirectoryAsync arcPath targetPath

                    let! folderSource = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync folderSource ".git"
                    do! writeRelativeFileAsync folderSource ".git/config" "git config"
                    let! folderResult = importWithoutCancellation arcPath targetPath [| folderSource |]

                    folderResult
                    |> expectErrorContaining "Cannot import 'Run1/.git' because '.git' is not allowed inside an ARC."

                    do! expectRelativePathExists arcPath $"{targetPath}/Run1" false
                    do! expectNoTemporaryImportDirectory arcPath targetPath

                    do! createRelativeDirectoryAsync sourceRoot "external2/RunB"
                    do! writeRelativeFileAsync sourceRoot "external2/RunB/.GIT" "gitdir: ../x"

                    let! fileResult =
                        importWithoutCancellation arcPath targetPath [| absoluteArcPath sourceRoot "external2/RunB" |]

                    fileResult |> expectErrorContaining "'.GIT' is not allowed inside an ARC"
                    do! expectRelativePathExists arcPath $"{targetPath}/RunB" false
                    do! expectNoTemporaryImportDirectory arcPath targetPath

                    do! createRelativeDirectoryAsync sourceRoot "external3/.git"
                    do! writeRelativeFileAsync sourceRoot "external3/.git/config" "git config"

                    let! pickedResult =
                        importWithoutCancellation arcPath targetPath [| absoluteArcPath sourceRoot "external3/.git" |]

                    pickedResult
                    |> expectErrorContaining "Cannot import '.git' because '.git' is not allowed inside an ARC."

                    do! expectRelativePathExists arcPath $"{targetPath}/.git" false
                    do! expectNoTemporaryImportDirectory arcPath targetPath
                })
        )

        Vitest.test (
            "imports a folder with ARC metadata names, lock files, README folders, LFS pointers and staging leftovers completely",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let stagingFolder = ".arcitisa-import-" + String.replicate 32 "a"

                    let lfsPointer =
                        "version https://git-lfs.github.com/spec/v1\noid sha256:"
                        + String.replicate 64 "a"
                        + "\nsize 12\n"

                    let files = [
                        "isa.assay.xlsx", "workbook"
                        "isa_datamap", "datamap"
                        "~$Book1.xlsx", "Excel lock file"
                        ".gitkeep", "source content"
                        "README.md/inner.txt", "inner"
                        "large.bin", lfsPointer
                        $"{stagingFolder}/staged.txt", "staged"
                    ]

                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync sourcePath "README.md"
                    do! createRelativeDirectoryAsync sourcePath stagingFolder

                    for relativePath, content in files do
                        do! writeRelativeFileAsync sourcePath relativePath content

                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    do! importSuccessfully arcPath "assays/AssayA/dataset" [| sourcePath |]

                    for relativePath, content in files do
                        let! imported = readRelativeFileAsync arcPath $"assays/AssayA/dataset/Run1/{relativePath}"
                        Vitest.expect(imported).toBe (content)
                })
        )

        Vitest.test (
            "imports picked items that are named like a lock file, the legacy DataMap or a protected file",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceRoot = dirname arcPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset/raw"
                    do! writeRelativeFileAsync sourceRoot "~$Book1.xlsx" "Excel lock file"
                    do! writeRelativeFileAsync sourceRoot "isa_datamap" "datamap"
                    do! createRelativeDirectoryAsync sourceRoot ".gitkeep"
                    do! writeRelativeFileAsync sourceRoot ".gitkeep/inner.txt" "inner"

                    do!
                        importSuccessfully arcPath "assays/AssayA/dataset/raw" [|
                            join [| sourceRoot; "~$Book1.xlsx" |]
                            join [| sourceRoot; "isa_datamap" |]
                            join [| sourceRoot; ".gitkeep" |]
                        |]

                    let! lockFile = readRelativeFileAsync arcPath "assays/AssayA/dataset/raw/~$Book1.xlsx"
                    let! dataMap = readRelativeFileAsync arcPath "assays/AssayA/dataset/raw/isa_datamap"
                    let! inner = readRelativeFileAsync arcPath "assays/AssayA/dataset/raw/.gitkeep/inner.txt"

                    Vitest.expect(lockFile).toBe ("Excel lock file")
                    Vitest.expect(dataMap).toBe ("datamap")
                    Vitest.expect(inner).toBe ("inner")
                })
        )

        Vitest.test (
            "rejects a picked item that differs from an existing item only by case and leaves the disk unchanged",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceRoot = dirname arcPath
                    let targetPath = "assays/AssayA/dataset"
                    do! createRelativeDirectoryAsync arcPath $"{targetPath}/Data"
                    do! writeRelativeFileAsync arcPath $"{targetPath}/notes.md" "existing notes"
                    do! createRelativeDirectoryAsync sourceRoot "external/data"
                    do! writeRelativeFileAsync sourceRoot "external/data/x.txt" "x"
                    do! writeRelativeFileAsync sourceRoot "external/Notes.MD" "picked notes"
                    let! before = Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath targetPath)

                    let! folderResult =
                        importWithoutCancellation arcPath targetPath [| absoluteArcPath sourceRoot "external/data" |]

                    folderResult
                    |> expectErrorContaining
                        "Cannot import 'data' because 'Data' already exists there, and upper and lower case count as the same."

                    let! fileResult =
                        importWithoutCancellation arcPath targetPath [|
                            absoluteArcPath sourceRoot "external/Notes.MD"
                        |]

                    fileResult
                    |> expectErrorContaining
                        "Cannot import 'Notes.MD' because 'notes.md' already exists there, and upper and lower case count as the same."

                    let! after = Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath targetPath)
                    Vitest.expect(after).toEqual (before)
                    do! expectRelativePathExists arcPath $"{targetPath}/Data/x.txt" false
                    let! notes = readRelativeFileAsync arcPath $"{targetPath}/notes.md"
                    Vitest.expect(notes).toBe ("existing notes")
                    do! expectNoTemporaryImportDirectory arcPath targetPath
                })
        )

        Vitest.test (
            "real-path ancestry preserves case and matches whole path segments",
            fun () ->
                let contains = ArcFileSystemHelper.caseInsensitivePathCheck

                Vitest.expect(contains "/tmp/x/data/arc/folder" "/tmp/x/Data").toBe false
                Vitest.expect(contains "/tmp/src/a" "/tmp/src/A").toBe false
                Vitest.expect(contains "/tmp/src/a" "/tmp/src/a").toBe true
                Vitest.expect(contains "/tmp/src/a/child" "/tmp/src/a/").toBe true
                Vitest.expect(contains "/tmp/src/another" "/tmp/src/a").toBe false
                Vitest.expect(contains "/tmp/src/a" "/").toBe true
        )

        Vitest.test (
            "imports a source beside a case-distinct ancestor of the target",
            TestOptions(skip = (TestHelpers.nodePlatform () <> "linux")),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! createRelativeDirectoryAsync arcPath "data/arc/folder"
                    do! createRelativeDirectoryAsync arcPath "Data"
                    do! writeRelativeFileAsync arcPath "Data/notes.txt" "case-distinct source"

                    do! importSuccessfully arcPath "data/arc/folder" [| absoluteArcPath arcPath "Data" |]

                    let! content = readRelativeFileAsync arcPath "data/arc/folder/Data/notes.txt"
                    Vitest.expect(content).toBe "case-distinct source"
                    do! expectNoTemporaryImportDirectory arcPath "data/arc/folder"
                })
        )

        Vitest.test (
            "rejects a differently cased alias of the source on Windows",
            TestOptions(skip = (TestHelpers.nodePlatform () <> "win32")),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! createRelativeDirectoryAsync arcPath "backup/inner"
                    let sourcePath = absoluteArcPath arcPath "BACKUP"
                    let! result = importWithoutCancellation arcPath "backup/inner" [| sourcePath |]

                    result |> expectErrorContaining "Cannot import folder 'BACKUP' into itself."
                    do! expectRelativePathExists arcPath "backup/inner/BACKUP" false
                    do! expectNoTemporaryImportDirectory arcPath "backup/inner"
                })
        )

        Vitest.test (
            "imports a nested link to a case-distinct sibling of the source",
            TestOptions(skip = (TestHelpers.nodePlatform () <> "linux")),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceRoot = dirname arcPath
                    do! createRelativeDirectoryAsync sourceRoot "external/a"
                    do! createRelativeDirectoryAsync sourceRoot "external/A"
                    do! writeRelativeFileAsync sourceRoot "external/A/notes.txt" "linked sibling"
                    let sourcePath = absoluteArcPath sourceRoot "external/a"

                    do!
                        TestHelpers.createFolderLinkAsync
                            (absoluteArcPath sourceRoot "external/A")
                            (join [| sourcePath; "link" |])

                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    do! importSuccessfully arcPath "assays/AssayA/dataset" [| sourcePath |]

                    let! content = readRelativeFileAsync arcPath "assays/AssayA/dataset/a/link/notes.txt"

                    let! stats =
                        Main.Bindings.Filesystem.lstatAsync (absoluteArcPath arcPath "assays/AssayA/dataset/a/link")

                    Vitest.expect(content).toBe "linked sibling"
                    Vitest.expect(stats.isSymbolicLink ()).toBe false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "imports nested file and folder links as ordinary files and folders with the content of their targets",
            TestOptions(skip = not (TestHelpers.canCreateFileLinks ())),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceRoot = dirname arcPath
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync sourceRoot "outside/dir"
                    do! writeRelativeFileAsync sourceRoot "outside/dir/inner.txt" "inner content"
                    do! writeRelativeFileAsync sourceRoot "outside/target.txt" "file content"

                    do!
                        TestHelpers.createFileLinkAsync
                            (absoluteArcPath sourceRoot "outside/target.txt")
                            (join [| sourcePath; "filelink.txt" |])

                    do!
                        TestHelpers.createFolderLinkAsync
                            (absoluteArcPath sourceRoot "outside/dir")
                            (join [| sourcePath; "folderlink" |])

                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    do! importSuccessfully arcPath "assays/AssayA/dataset" [| sourcePath |]

                    let! fileContent = readRelativeFileAsync arcPath "assays/AssayA/dataset/Run1/filelink.txt"

                    let! folderContent =
                        readRelativeFileAsync arcPath "assays/AssayA/dataset/Run1/folderlink/inner.txt"

                    let! fileStats =
                        Main.Bindings.Filesystem.lstatAsync (
                            absoluteArcPath arcPath "assays/AssayA/dataset/Run1/filelink.txt"
                        )

                    let! folderStats =
                        Main.Bindings.Filesystem.lstatAsync (
                            absoluteArcPath arcPath "assays/AssayA/dataset/Run1/folderlink"
                        )

                    Vitest.expect(fileContent).toBe ("file content")
                    Vitest.expect(folderContent).toBe ("inner content")
                    Vitest.expect(fileStats.isSymbolicLink ()).toBe (false)
                    Vitest.expect(folderStats.isSymbolicLink ()).toBe (false)
                    Vitest.expect(folderStats.isDirectory ()).toBe (true)
                })
        )

        Vitest.test (
            "rejects a nested folder link that points back at a folder containing it and writes nothing",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! TestHelpers.createFolderLinkAsync sourcePath (join [| sourcePath; "raw"; "back" |])
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    let! before =
                        Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath "assays/AssayA/dataset")

                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]

                    result
                    |> expectErrorContaining
                        "Cannot import 'Run1/raw/back' because it links back to a folder that contains it."

                    let! after =
                        Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath "assays/AssayA/dataset")

                    Vitest.expect(after).toEqual (before)
                })
        )

        Vitest.test (
            "rejects a nested folder link to the folder containing the import target and writes nothing",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! TestHelpers.createFolderLinkAsync (dirname arcPath) (join [| sourcePath; "raw"; "toRoot" |])
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    let! before =
                        Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath "assays/AssayA/dataset")

                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]

                    result
                    |> expectErrorContaining
                        "Cannot import 'Run1/raw/toRoot' because it links to the import target or a folder that contains it."

                    let! after =
                        Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath "assays/AssayA/dataset")

                    Vitest.expect(after).toEqual (before)
                })
        )

        Vitest.test (
            "rejects a nested folder without read access and writes nothing",
            TestOptions(skip = skipOnWindowsOrRoot ()),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    let lockedPath = join [| sourcePath; "raw"; "locked" |]
                    do! createRelativeDirectoryAsync sourcePath "raw/locked"
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    do! TestHelpers.chmodAsync (lockedPath, 0)

                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]
                    do! TestHelpers.chmodAsync (lockedPath, 0o755)

                    result |> expectErrorContaining "access to it was denied"
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rejects a nested self-referencing symbolic link and writes nothing",
            TestOptions(skip = (TestHelpers.nodePlatform () = "win32")),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath

                    do! symlinkAsync ("a", join [| sourcePath; "raw"; "a" |])

                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]

                    result |> expectErrorContaining "goes through too many symbolic links"
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rejects a nested named pipe and writes nothing",
            TestOptions(skip = (TestHelpers.nodePlatform () = "win32" || not (TestHelpers.hasMkfifo ()))),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    Vitest.expect(TestHelpers.makeFifo (join [| sourcePath; "raw"; "pipe" |])).toBe 0
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]

                    result |> expectErrorContaining "neither a file nor a folder"
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rejects a nested folder link to the parent of the picked folder as a cycle and writes nothing",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! TestHelpers.createFolderLinkAsync (dirname sourcePath) (join [| sourcePath; "up" |])
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    let! before =
                        Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath "assays/AssayA/dataset")

                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]

                    result
                    |> expectErrorContaining
                        "Cannot import 'Run1/up' because it links back to a folder that contains it."

                    let! after =
                        Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath "assays/AssayA/dataset")

                    Vitest.expect(after).toEqual (before)
                })
        )

        Vitest.test (
            "imports two nested links to the same folder in full",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceRoot = dirname arcPath
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync sourceRoot "outside/shared"
                    do! writeRelativeFileAsync sourceRoot "outside/shared/data.txt" "shared content"
                    let sharedPath = absoluteArcPath sourceRoot "outside/shared"
                    do! TestHelpers.createFolderLinkAsync sharedPath (join [| sourcePath; "linkA" |])
                    do! TestHelpers.createFolderLinkAsync sharedPath (join [| sourcePath; "raw"; "linkB" |])
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    do! importSuccessfully arcPath "assays/AssayA/dataset" [| sourcePath |]

                    let! first = readRelativeFileAsync arcPath "assays/AssayA/dataset/Run1/linkA/data.txt"
                    let! second = readRelativeFileAsync arcPath "assays/AssayA/dataset/Run1/raw/linkB/data.txt"
                    Vitest.expect(first).toBe ("shared content")
                    Vitest.expect(second).toBe ("shared content")
                })
        )

        Vitest.test (
            "rejects a nested link whose target was deleted and writes nothing",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    let goneTargetPath = absoluteArcPath (dirname arcPath) "external/gone"
                    do! createRelativeDirectoryAsync (dirname arcPath) "external/gone"
                    do! TestHelpers.createFolderLinkAsync goneTargetPath (join [| sourcePath; "dangling" |])
                    do! TestHelpers.removeDirectoryAsync goneTargetPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| sourcePath |]

                    result
                    |> expectErrorContaining
                        "Cannot import 'Run1/dangling' because it or the item its link points to no longer exists."

                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rejects a picked folder link whose target contains the import target and writes nothing",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let linkPath = join [| dirname arcPath; "external"; "LinkToRoot" |]
                    do! createRelativeDirectoryAsync (dirname arcPath) "external"
                    do! TestHelpers.createFolderLinkAsync (dirname arcPath) linkPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    let! before =
                        Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath "assays/AssayA/dataset")

                    let! result = importWithoutCancellation arcPath "assays/AssayA/dataset" [| linkPath |]

                    result |> expectErrorContaining "Cannot import folder 'LinkToRoot' into itself."

                    let! after =
                        Main.Bindings.Filesystem.readdirAsync (absoluteArcPath arcPath "assays/AssayA/dataset")

                    Vitest.expect(after).toEqual (before)
                })
        )

        Vitest.test (
            "imports a picked folder link as an ordinary folder",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    let linkPath = join [| dirname arcPath; "external"; "LinkedRun" |]
                    do! TestHelpers.createFolderLinkAsync sourcePath linkPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    do! importSuccessfully arcPath "assays/AssayA/dataset" [| linkPath |]

                    let! results = readRelativeFileAsync arcPath "assays/AssayA/dataset/LinkedRun/raw/results.csv"

                    let! stats =
                        Main.Bindings.Filesystem.lstatAsync (absoluteArcPath arcPath "assays/AssayA/dataset/LinkedRun")

                    Vitest.expect(results).toBe ("a,b")
                    Vitest.expect(stats.isSymbolicLink ()).toBe (false)
                })
        )

        for rejected in rejectedImports do
            Vitest.test (
                $"rejects importing {rejected.Description} and writes nothing",
                fun () ->
                    withAssayArc (fun arcPath -> promise {
                        let! sourcePath = rejected.PrepareSource arcPath
                        let! result = importWithoutCancellation arcPath rejected.TargetRelativePath [| sourcePath |]

                        result |> expectErrorContaining rejected.ExpectedError
                        do! expectRelativePathExists arcPath rejected.AbsentRelativePath false
                        do! expectNoTemporaryImportDirectory arcPath rejected.TargetRelativePath
                    })
            )

        Vitest.test (
            "rolls back every imported folder when post-import validation fails",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceRoot = dirname arcPath
                    let! firstSourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync sourceRoot "external/Run2/raw"
                    do! writeRelativeFileAsync sourceRoot "external/Run2/raw/data.csv" "c,d"
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    let! result =
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA/dataset"
                            [|
                                firstSourcePath
                                absoluteArcPath sourceRoot "external/Run2"
                            |]
                            ignore
                            (fun () -> false)
                            ignore
                            (fun () -> promise { return Error(exn "ARC synchronization failed") })

                    result |> expectErrorContaining "ARC synchronization failed"
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                    do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run2" false
                    do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "cancels a folder import while the folder is still being scanned",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let updates = ResizeArray<FileImportProgress>()

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA/dataset"
                            [| sourcePath |]
                            updates.Add
                            (fun () -> true)
                            ignore
                            acceptImportedFiles
                    with
                    | Error error -> failwith error.Message
                    | Ok(ImportExternalFilesResult.Completed _) -> failwith "Expected import cancellation."
                    | Ok ImportExternalFilesResult.Cancelled ->
                        Vitest
                            .expect(updates.ToArray())
                            .toEqual (
                                [|
                                    {
                                        step = FileImportStep.Scanning
                                        completedItems = 0
                                        totalItems = 0
                                    }
                                |]
                            )

                        do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                        do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "rolls back a folder import that is cancelled while its contents are published",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    let mutable cancelledDuringPublishing = false

                    // Only the top-level folder is registered for rollback, so the nested items that
                    // were already published must be removed together with it.
                    let isCancellationRequested () =
                        if
                            Main.Bindings.Filesystem.existsSync (
                                absoluteArcPath arcPath "assays/AssayA/dataset/Run1/notes.txt"
                            )
                        then
                            cancelledDuringPublishing <- true

                        cancelledDuringPublishing

                    match!
                        ArcFileSystemHelper.importExternalFilesOnDisk
                            arcPath
                            "assays/AssayA/dataset"
                            [| sourcePath |]
                            ignore
                            isCancellationRequested
                            ignore
                            acceptImportedFiles
                    with
                    | Error error -> failwith error.Message
                    | Ok(ImportExternalFilesResult.Completed _) -> failwith "Expected import cancellation."
                    | Ok ImportExternalFilesResult.Cancelled ->
                        Vitest.expect(cancelledDuringPublishing).toBe (true)
                        do! expectRelativePathExists arcPath "assays/AssayA/dataset/Run1" false
                        do! expectNoTemporaryImportDirectory arcPath "assays/AssayA/dataset"
                })
        )

        Vitest.test (
            "resolves a path through a link to its real path",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let linkedArcPath = join [| dirname arcPath; "linked-arc" |]
                    do! TestHelpers.createFolderLinkAsync arcPath linkedArcPath

                    let! realArcPath = tryResolveRealPathAsync arcPath
                    let! resolvedLinkedArcPath = tryResolveRealPathAsync linkedArcPath

                    Vitest
                        .expect(PathHelpers.normalizePathForFsComparison resolvedLinkedArcPath)
                        .toBe (PathHelpers.normalizePathForFsComparison realArcPath)
                })
        )

        Vitest.test (
            "returns a path that cannot be resolved as given",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let linkedArcPath = join [| dirname arcPath; "linked-arc" |]
                    do! TestHelpers.createFolderLinkAsync arcPath linkedArcPath

                    // Resolving a missing path fails like it does on drives that cannot resolve real paths.
                    let missingPath = join [| linkedArcPath; "missing" |]
                    let! resolvedPath = tryResolveRealPathAsync missingPath

                    Vitest.expect(resolvedPath).toBe (missingPath)
                })
        )

        Vitest.test (
            "rejects importing a folder into itself when the ARC is opened through a link",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! createRelativeDirectoryAsync arcPath "backup/inner"
                    let linkedArcPath = join [| dirname arcPath; "linked-arc" |]
                    do! TestHelpers.createFolderLinkAsync arcPath linkedArcPath

                    let! result =
                        importWithoutCancellation linkedArcPath "backup/inner" [| absoluteArcPath arcPath "backup" |]

                    result |> expectErrorContaining "Cannot import folder 'backup' into itself."
                    do! expectRelativePathExists arcPath "backup/inner/backup" false
                    do! expectNoTemporaryImportDirectory arcPath "backup/inner"
                })
        )

        Vitest.test (
            "imports the content of a picked file link",
            TestOptions(skip = not (TestHelpers.canCreateFileLinks ())),
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceRoot = dirname arcPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"
                    do! createRelativeDirectoryAsync sourceRoot "external"
                    do! writeRelativeFileAsync sourceRoot "external/notes.txt" "linked notes"

                    let linkPath = absoluteArcPath sourceRoot "external/linked-notes.txt"
                    do! TestHelpers.createFileLinkAsync (absoluteArcPath sourceRoot "external/notes.txt") linkPath

                    match! importWithoutCancellation arcPath "assays/AssayA/dataset" [| linkPath |] with
                    | Error error -> failwith error.Message
                    | Ok ImportExternalFilesResult.Cancelled -> failwith "Expected import to complete."
                    | Ok(ImportExternalFilesResult.Completed _) ->
                        let! notes = readRelativeFileAsync arcPath "assays/AssayA/dataset/linked-notes.txt"
                        Vitest.expect(notes).toBe ("linked notes")
                })
        )

        Vitest.test (
            "protects structural entity child folders while allowing their contents",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    match!
                        createItem arcPath (createItemRequest "assays/AssayA" "dataset" FileSystemItemKind.Folder)
                    with
                    | Ok createdPath -> failwith $"Expected structural folder creation to be rejected: {createdPath}"
                    | Error error -> Vitest.expect(error.Message.Length).toBeGreaterThan (0)

                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    let! createdPath =
                        createItemOrFail
                            arcPath
                            (createItemRequest "assays/AssayA/dataset" "raw.txt" FileSystemItemKind.File)

                    Vitest.expect(createdPath).toBe ("assays/AssayA/dataset/raw.txt")
                    do! expectRelativePathExists arcPath createdPath true

                    match! ArcFileSystemHelper.deleteGenericFileSystemItemOnDisk arcPath "assays/AssayA/dataset" with
                    | Ok() -> failwith "Expected structural folder deletion to be rejected."
                    | Error error -> Vitest.expect(error.Message.Length).toBeGreaterThan (0)

                    match!
                        ArcFileSystemHelper.renameGenericFileSystemItemOnDisk
                            arcPath
                            (renameRequest "assays/AssayA/dataset" "raw-data")
                    with
                    | Ok() -> failwith "Expected structural folder rename to be rejected."
                    | Error error -> Vitest.expect(error.Message.Length).toBeGreaterThan (0)

                    do! deleteItemOrFail arcPath createdPath
                    do! expectRelativePathExists arcPath createdPath false
                })
        )

        Vitest.test (
            "creates generic files and folders at the ARC root",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! folderPath = createItemOrFail arcPath (createItemRequest "" "docs" FileSystemItemKind.Folder)

                    Vitest.expect(folderPath).toBe ("docs")

                    let! isDirectory =
                        ARCtrl.FileSystemHelper.directoryExistsAsync (absoluteArcPath arcPath folderPath)

                    Vitest.expect(isDirectory).toBe (true)

                    let! filePath = createItemOrFail arcPath (createItemRequest "" "notes.txt" FileSystemItemKind.File)

                    Vitest.expect(filePath).toBe ("notes.txt")

                    let! isFile = ARCtrl.FileSystemHelper.fileExistsAsync (absoluteArcPath arcPath filePath)

                    Vitest.expect(isFile).toBe (true)
                })
        )

        Vitest.test (
            "creates missing README files and allows deleting them",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! rootReadmePath =
                        createItemOrFail arcPath (createItemRequest "" "README.md" FileSystemItemKind.File)

                    Vitest.expect(rootReadmePath).toBe ("README.md")
                    do! expectRelativePathExists arcPath rootReadmePath true

                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/attachments"

                    let! assayReadmePath =
                        createItemOrFail
                            arcPath
                            (createItemRequest "assays/AssayA/attachments" "README.md" FileSystemItemKind.File)

                    Vitest.expect(assayReadmePath).toBe ("assays/AssayA/attachments/README.md")
                    do! expectRelativePathExists arcPath assayReadmePath true

                    let! existingReadmeResult =
                        createItem arcPath (createItemRequest "" "README.md" FileSystemItemKind.File)

                    expectErrorContaining "already exists" existingReadmeResult

                    for readmePath in [ rootReadmePath; assayReadmePath ] do
                        do! deleteItemOrFail arcPath readmePath
                        do! expectRelativePathExists arcPath readmePath false
                })
        )

        Vitest.test (
            "deletes imported reserved-name files, folders and generated empty-folder markers",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! sourcePath = createExternalRunFolderAsync arcPath
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/dataset"

                    for name in [ ".gitkeep"; ".gitattributes"; "README.md" ] do
                        do! writeRelativeFileAsync sourcePath name "imported file"
                        do! createRelativeDirectoryAsync sourcePath $"named-folders/{name}"
                        do! writeRelativeFileAsync sourcePath $"named-folders/{name}/inner.txt" "folder content"

                    do! importSuccessfully arcPath "assays/AssayA/dataset" [| sourcePath |]

                    let importedRoot = "assays/AssayA/dataset/Run1"

                    let paths = [
                        $"{importedRoot}/empty/.gitkeep"
                        for name in [ ".gitkeep"; ".gitattributes"; "README.md" ] do
                            $"{importedRoot}/{name}"
                            $"{importedRoot}/named-folders/{name}"
                    ]

                    for path in paths do
                        do! expectRelativePathExists arcPath path true
                        do! expectDeleteRoute arcPath path (ArcFileSystemHelper.DeletePathRoute.GenericItem path)
                        do! deleteItemOrFail arcPath path
                        do! expectRelativePathExists arcPath path false

                    let! notes = readRelativeFileAsync arcPath $"{importedRoot}/notes.txt"
                    Vitest.expect(notes).toBe "run notes"
                    do! expectRelativePathExists arcPath "assays/AssayA/isa.assay.xlsx" true
                })
        )

        Vitest.test (
            "deletes ordinary files and folders directly inside collection roots as generic items",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    for zone in [ "studies"; "assays"; "workflows"; "runs" ] do
                        do! createRelativeDirectoryAsync arcPath zone

                        for name in
                            [
                                ".gitkeep"
                                ".gitattributes"
                                "README.md"
                                "backup"
                                "notes.md"
                            ] do
                            let path = $"{zone}/{name}"
                            do! writeRelativeFileAsync arcPath path "file content"
                            do! expectDeleteRoute arcPath path (ArcFileSystemHelper.DeletePathRoute.GenericItem path)
                            do! deleteItemOrFail arcPath path
                            do! expectRelativePathExists arcPath path false

                            do! createRelativeDirectoryAsync arcPath path
                            do! writeRelativeFileAsync arcPath $"{path}/inner.txt" "folder content"
                            do! expectDeleteRoute arcPath path (ArcFileSystemHelper.DeletePathRoute.GenericItem path)
                            do! deleteItemOrFail arcPath path
                            do! expectRelativePathExists arcPath path false

                    do! expectRelativePathExists arcPath "assays/AssayA/isa.assay.xlsx" true
                })
        )

        Vitest.test (
            "structural metadata keeps collection folders on the entity delete route, also when they are named like README.md",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    for zone, folder, metadataName in
                        [
                            "assays", "README.md", "ISA.ASSAY.XLSX"
                            "studies", "README.md", "ISA.STUDY.XLSX"
                            "workflows", "README.md", "ISA.WORKFLOW.XLSX"
                            "runs", "README.md", "ISA.RUN.XLSX"
                            "assays", "MapOnly", "ISA.DATAMAP.XLSX"
                            "assays", "LegacyOnly", "ISA_DATAMAP"
                        ] do
                        let path = $"{zone}/{folder}"
                        let! exists = TestHelpers.pathExistsAsync (absoluteArcPath arcPath path)

                        if exists then
                            do! deleteItemOrFail arcPath path

                        do! createRelativeDirectoryAsync arcPath path
                        // Invalid metadata must still go through ARC validation before deletion.
                        do! writeRelativeFileAsync arcPath $"{path}/{metadataName}" "invalid workbook"
                        do! expectDeleteRoute arcPath path (ArcFileSystemHelper.DeletePathRoute.ArcEntity path)

                        let! result = ArcFileSystemHelper.deleteGenericFileSystemItemOnDisk arcPath path
                        result |> expectErrorContaining "safe non-entity paths"
                        do! expectRelativePathExists arcPath $"{path}/{metadataName}" true
                })
        )

        Vitest.test (
            "a directory named like an entity workbook does not make its parent an ARC entity",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let path = "assays/Backup"
                    do! createRelativeDirectoryAsync arcPath $"{path}/isa.assay.xlsx"
                    do! writeRelativeFileAsync arcPath $"{path}/isa.assay.xlsx/notes.txt" "payload"
                    do! expectDeleteRoute arcPath path (ArcFileSystemHelper.DeletePathRoute.GenericItem path)
                    do! deleteItemOrFail arcPath path
                    do! expectRelativePathExists arcPath path false
                })
        )

        Vitest.test (
            "a dot folder in a zone that holds an entity workbook is deleted as a generic folder",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let path = "assays/.arcitisa-import-" + String.replicate 32 "a"
                    do! createRelativeDirectoryAsync arcPath path
                    do! writeRelativeFileAsync arcPath $"{path}/isa.assay.xlsx" "workbook"
                    do! expectDeleteRoute arcPath path (ArcFileSystemHelper.DeletePathRoute.GenericItem path)
                    do! deleteItemOrFail arcPath path
                    do! expectRelativePathExists arcPath path false
                })
        )

        Vitest.test (
            "deleting a collection-root folder link removes the link and keeps its target",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let target = join [| dirname arcPath; "outside" |]
                    do! mkdirAsync target
                    do! writeRelativeFileAsync target "notes.txt" "keep the target"
                    let link = "assays/LinkedPayload"
                    do! TestHelpers.createFolderLinkAsync target (absoluteArcPath arcPath link)
                    do! expectDeleteRoute arcPath link (ArcFileSystemHelper.DeletePathRoute.GenericItem link)
                    do! deleteItemOrFail arcPath link
                    do! expectRelativePathExists arcPath link false
                    let! content = readRelativeFileAsync target "notes.txt"
                    Vitest.expect(content).toBe "keep the target"
                })
        )

        Vitest.test (
            "creates, renames, and deletes files directly inside an add zone without touching entities",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let! entityFolderResult =
                        createItem arcPath (createItemRequest "assays" "NewAssay" FileSystemItemKind.Folder)

                    expectErrorContaining "only allowed inside safe ARC directories" entityFolderResult
                    do! expectRelativePathExists arcPath "assays/NewAssay" false

                    let! canonicalFileResult =
                        createItem arcPath (createItemRequest "assays" "isa.assay.xlsx" FileSystemItemKind.File)

                    expectErrorContaining "is reserved for ARC metadata" canonicalFileResult
                    do! expectRelativePathExists arcPath "assays/isa.assay.xlsx" false

                    let! extensionlessFileResult =
                        createItem arcPath (createItemRequest "assays" "Assay1" FileSystemItemKind.File)

                    expectErrorContaining "file extension" extensionlessFileResult
                    do! expectRelativePathExists arcPath "assays/Assay1" false

                    let! createdPath =
                        createItemOrFail arcPath (createItemRequest "assays" "overview.md" FileSystemItemKind.File)

                    Vitest.expect(createdPath).toBe ("assays/overview.md")

                    let! isAddZoneRootFile = ArcFileSystemHelper.isAddZoneRootFileAsync arcPath createdPath
                    Vitest.expect(isAddZoneRootFile).toBe (true)

                    let! isEntityFolderFile = ArcFileSystemHelper.isAddZoneRootFileAsync arcPath "assays/AssayA"
                    Vitest.expect(isEntityFolderFile).toBe (false)

                    do! renameItemOrFail arcPath (renameRequest createdPath "summary.md")
                    do! expectRelativePathExists arcPath createdPath false
                    do! expectRelativePathExists arcPath "assays/summary.md" true

                    do! deleteItemOrFail arcPath "assays/summary.md"
                    do! expectRelativePathExists arcPath "assays/summary.md" false

                    let! entityDeleteResult =
                        ArcFileSystemHelper.deleteGenericFileSystemItemOnDisk arcPath "assays/AssayA"

                    expectErrorContaining "safe non-entity paths" entityDeleteResult
                    do! expectRelativePathExists arcPath "assays/AssayA" true

                    let! reloadedArc = TestHelpers.loadArcAsync arcPath
                    Vitest.expect(reloadedArc.ContainsAssay("AssayA")).toBe (true)
                })
        )

        Vitest.test (
            "routes deletes of files inside an add zone to the generic delete instead of the entity delete",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! writeRelativeFileAsync arcPath "assays/overview.md" "overview"
                    do! writeRelativeFileAsync arcPath "assays/AssayA/protocol.md" "protocol"

                    do!
                        expectDeleteRoute
                            arcPath
                            "assays/overview.md"
                            (ArcFileSystemHelper.DeletePathRoute.GenericItem "assays/overview.md")

                    do!
                        expectDeleteRoute
                            arcPath
                            "assays/AssayA"
                            (ArcFileSystemHelper.DeletePathRoute.ArcEntity "assays/AssayA")

                    // A missing path keeps the entity route so the existing missing-entity error is preserved.
                    do!
                        expectDeleteRoute
                            arcPath
                            "assays/MissingAssay"
                            (ArcFileSystemHelper.DeletePathRoute.ArcEntity "assays/MissingAssay")

                    do!
                        expectDeleteRoute
                            arcPath
                            "assays/AssayA/isa.assay.xlsx"
                            (ArcFileSystemHelper.DeletePathRoute.ArcEntity "assays/AssayA/isa.assay.xlsx")

                    do!
                        expectDeleteRoute
                            arcPath
                            "assays/AssayA/protocol.md"
                            (ArcFileSystemHelper.DeletePathRoute.GenericItem "assays/AssayA/protocol.md")

                    let! investigationRoute =
                        ArcFileSystemHelper.resolveDeletePathRouteAsync arcPath "isa.investigation.xlsx"

                    match investigationRoute with
                    | ArcFileSystemHelper.DeletePathRoute.Rejected _ -> ()
                    | route -> failwith $"Expected investigation delete to be rejected, but it routed to {route}."

                    do!
                        expectDeleteRoute
                            arcPath
                            "assays/AssayA/README.md"
                            (ArcFileSystemHelper.DeletePathRoute.GenericItem "assays/AssayA/README.md")

                    // A file with a canonical ARC name directly inside an add zone is neither an entity nor a generic file.
                    do! writeRelativeFileAsync arcPath "assays/isa.investigation.xlsx" ""

                    let! canonicalNameRoute =
                        ArcFileSystemHelper.resolveDeletePathRouteAsync arcPath "assays/isa.investigation.xlsx"

                    match canonicalNameRoute with
                    | ArcFileSystemHelper.DeletePathRoute.Rejected _ -> ()
                    | route ->
                        failwith $"Expected canonical-name file delete to be rejected, but it routed to {route}."
                })
        )

        Vitest.test (
            "routes renames of files inside an add zone to the generic rename instead of the entity rename",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! writeRelativeFileAsync arcPath "assays/overview.md" "overview"

                    do! expectGenericRename arcPath "assays/overview.md" true
                    do! expectGenericRename arcPath "assays/AssayA" false
                    do! expectGenericRename arcPath "assays/MissingAssay" false
                    do! expectGenericRename arcPath "assays/AssayA/protocol.md" true
                })
        )

        Vitest.test (
            "renames dot files directly inside an add zone to regular file names",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! writeRelativeFileAsync arcPath "assays/.DS_Store" ""

                    let! isAddZoneRootFile = ArcFileSystemHelper.isAddZoneRootFileAsync arcPath "assays/.DS_Store"
                    Vitest.expect(isAddZoneRootFile).toBe (true)

                    do! renameItemOrFail arcPath (renameRequest "assays/.DS_Store" "notes.md")
                    do! expectRelativePathExists arcPath "assays/.DS_Store" false
                    do! expectRelativePathExists arcPath "assays/notes.md" true
                })
        )

        Vitest.test (
            "handles files directly inside every add zone on disk",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    for zone in [ "studies"; "assays"; "workflows"; "runs" ] do
                        do! createRelativeDirectoryAsync arcPath zone

                        // New files need an extension and then use the generic operations.
                        let! extensionlessResult =
                            createItem arcPath (createItemRequest zone "Entity1" FileSystemItemKind.File)

                        expectErrorContaining "file extension" extensionlessResult
                        do! expectRelativePathExists arcPath $"{zone}/Entity1" false

                        let! overviewPath =
                            createItemOrFail arcPath (createItemRequest zone "overview.md" FileSystemItemKind.File)

                        do!
                            expectDeleteRoute
                                arcPath
                                overviewPath
                                (ArcFileSystemHelper.DeletePathRoute.GenericItem overviewPath)

                        do! expectGenericRename arcPath overviewPath true
                        do! renameItemOrFail arcPath (renameRequest overviewPath "summary.md")
                        do! deleteItemOrFail arcPath $"{zone}/summary.md"
                        do! expectRelativePathExists arcPath $"{zone}/summary.md" false

                        // An existing extensionless file can still be cleaned up.
                        do! writeRelativeFileAsync arcPath $"{zone}/LICENSE" "license"

                        do!
                            expectDeleteRoute
                                arcPath
                                $"{zone}/LICENSE"
                                (ArcFileSystemHelper.DeletePathRoute.GenericItem $"{zone}/LICENSE")

                        do! renameItemOrFail arcPath (renameRequest $"{zone}/LICENSE" "LICENSE.md")
                        do! deleteItemOrFail arcPath $"{zone}/LICENSE.md"
                        do! expectRelativePathExists arcPath $"{zone}/LICENSE.md" false

                        // A dot file can become a regular file but not an entity-shaped path.
                        do! writeRelativeFileAsync arcPath $"{zone}/.DS_Store" ""

                        let! entityShapedRenameResult =
                            ArcFileSystemHelper.renameGenericFileSystemItemOnDisk
                                arcPath
                                (renameRequest $"{zone}/.DS_Store" "Entity1")

                        expectErrorContaining "file extension" entityShapedRenameResult
                        do! expectRelativePathExists arcPath $"{zone}/.DS_Store" true
                        do! expectRelativePathExists arcPath $"{zone}/Entity1" false

                        do! renameItemOrFail arcPath (renameRequest $"{zone}/.DS_Store" "notes.md")
                        do! expectRelativePathExists arcPath $"{zone}/notes.md" true
                })
        )

        Vitest.test (
            "renames generic files and rejects destination conflicts",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! writeRelativeFileAsync arcPath "assays/AssayA/old.txt" "old"

                    do! renameItemOrFail arcPath (renameRequest "assays/AssayA/old.txt" "new.txt")

                    do! expectRelativePathExists arcPath "assays/AssayA/old.txt" false
                    do! expectRelativePathExists arcPath "assays/AssayA/new.txt" true

                    do! writeRelativeFileAsync arcPath "assays/AssayA/conflict.txt" "conflict"

                    match!
                        ArcFileSystemHelper.renameGenericFileSystemItemOnDisk
                            arcPath
                            (renameRequest "assays/AssayA/new.txt" "conflict.txt")
                    with
                    | Ok _ -> failwith "Expected generic rename conflict to fail."
                    | Error error -> Vitest.expect(error.Message).toContain ("destination already exists")
                })
        )

        Vitest.test (
            "renames a folder to a name that looks like a lock file",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    do! createRelativeDirectoryAsync arcPath "assays/AssayA/archive"

                    do! renameItemOrFail arcPath (renameRequest "assays/AssayA/archive" "~$archive.old")

                    do! expectRelativePathExists arcPath "assays/AssayA/archive" false
                    do! expectRelativePathExists arcPath "assays/AssayA/~$archive.old" true
                })
        )

        Vitest.test (
            "deletes generic files while leaving the ARC entity intact",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let createdFilePath = "assays/AssayA/protocol.md"
                    do! writeRelativeFileAsync arcPath createdFilePath "protocol"
                    do! expectRelativePathExists arcPath createdFilePath true

                    do! deleteItemOrFail arcPath createdFilePath
                    do! expectRelativePathExists arcPath createdFilePath false

                    let! reloadedArc = TestHelpers.loadArcAsync arcPath
                    Vitest.expect(reloadedArc.ContainsAssay("AssayA")).toBe (true)
                })
        )

        Vitest.test (
            "moves generic note folders with nested assets and requires overwrite for conflicts",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceFolder = "notes/2026-06-15/Field_observations"
                    let targetFolder = "assays/AssayA/protocols/Sampling_protocol"

                    do! createRelativeDirectoryAsync arcPath $"{sourceFolder}/assets"
                    do! writeRelativeFileAsync arcPath $"{sourceFolder}/Field_observations.md" "source"
                    do! writeRelativeFileAsync arcPath $"{sourceFolder}/assets/image.txt" "asset"

                    do! moveItemOrFail arcPath (moveRequest sourceFolder targetFolder false)

                    do! expectRelativePathExists arcPath sourceFolder false
                    do! expectRelativePathExists arcPath $"{targetFolder}/Field_observations.md" true
                    do! expectRelativePathExists arcPath $"{targetFolder}/assets/image.txt" true

                    let secondSourceFolder = "notes/2026-06-16/Field_observations"
                    do! createRelativeDirectoryAsync arcPath secondSourceFolder
                    do! writeRelativeFileAsync arcPath $"{secondSourceFolder}/Field_observations.md" "replacement"

                    match!
                        ArcFileSystemHelper.moveGenericFileSystemItemOnDisk
                            arcPath
                            (moveRequest secondSourceFolder targetFolder false)
                    with
                    | Ok() -> failwith "Expected move without overwrite to reject an existing target."
                    | Error error -> Vitest.expect(error.Message).toContain ("destination already exists")

                    do! moveItemOrFail arcPath (moveRequest secondSourceFolder targetFolder true)
                    do! expectRelativePathExists arcPath secondSourceFolder false
                    do! expectRelativePathExists arcPath $"{targetFolder}/Field_observations.md" true
                })
        )

        Vitest.test (
            "moves generic files into descendant paths",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceFile = "notes/raw"
                    let targetFile = "notes/raw/archive/raw.txt"

                    do! createRelativeDirectoryAsync arcPath "notes"
                    do! writeRelativeFileAsync arcPath sourceFile "raw"

                    do! moveItemOrFail arcPath (moveRequest sourceFile targetFile false)

                    let! sourceFileStillExists =
                        ARCtrl.FileSystemHelper.fileExistsAsync (absoluteArcPath arcPath sourceFile)

                    let! sourcePathIsDirectory =
                        ARCtrl.FileSystemHelper.directoryExistsAsync (absoluteArcPath arcPath sourceFile)

                    Vitest.expect(sourceFileStillExists).toBe (false)
                    Vitest.expect(sourcePathIsDirectory).toBe (true)
                    do! expectRelativePathExists arcPath targetFile true
                })
        )

        Vitest.test (
            "rejects moving generic folders into descendant paths",
            fun () ->
                withAssayArc (fun arcPath -> promise {
                    let sourceFolder = "notes/folder"
                    let targetFolder = "notes/folder/archive/folder"

                    do! createRelativeDirectoryAsync arcPath sourceFolder

                    match!
                        ArcFileSystemHelper.moveGenericFileSystemItemOnDisk
                            arcPath
                            (moveRequest sourceFolder targetFolder false)
                    with
                    | Ok() -> failwith "Expected moving a folder into itself to fail."
                    | Error error -> Vitest.expect(error.Message).toContain ("inside the source path")

                    do! expectRelativePathExists arcPath sourceFolder true
                    do! expectRelativePathExists arcPath targetFolder false
                })
        )
)

let private nowMs () : float = emitJsExpr () "Date.now()"

Vitest.describe (
    "FileSystemIO retries",
    fun () ->

        Vitest.test (
            "retries transient recursive remove errors",
            fun () -> promise {
                let mutable attempts = 0
                let targetPath = "/tmp/arcitisa-retry-target"

                let removePathAsync path = promise {
                    attempts <- attempts + 1
                    Vitest.expect(path).toBe (targetPath)

                    if attempts < 3 then
                        return raise (nodeError "directory is still changing" "ENOTEMPTY")
                }

                match! removePathWithRetriesAsync removePathAsync targetPath with
                | Error error -> return failwith error.Message
                | Ok() ->
                    Vitest.expect(attempts).toBe (3)
                    return ()
            }
        )

        Vitest.test (
            "retryWhileTransientAsync tries a lasting transient error once per delay entry",
            fun () -> promise {
                let mutable attempts = 0

                let operation () = promise {
                    attempts <- attempts + 1
                    return raise (nodeError "path is busy" "EBUSY")
                }

                match! retryWhileTransientAsync [| 0; 0; 0 |] (fun code -> code = Some "EBUSY") operation with
                | Ok() -> return failwith "Expected a lasting transient error to end in Error."
                | Error _ ->
                    Vitest.expect(attempts).toBe (3)
                    return ()
            }
        )

        Vitest.test (
            "retryWhileTransientAsync stops at the first error that is not transient",
            fun () -> promise {
                let mutable attempts = 0

                let operation () = promise {
                    attempts <- attempts + 1
                    return raise (nodeError "missing" "ENOENT")
                }

                match! retryWhileTransientAsync [| 0; 0; 0 |] (fun code -> code = Some "EBUSY") operation with
                | Ok() -> return failwith "Expected a non-transient error to end in Error."
                | Error _ ->
                    Vitest.expect(attempts).toBe (1)
                    return ()
            }
        )

        Vitest.test (
            "retryWhileTransientAsync waits each delay before its attempt and returns the last error",
            fun () -> promise {
                let attemptTimes = ResizeArray<float>()

                let operation () = promise {
                    attemptTimes.Add(nowMs ())
                    return raise (nodeError $"busy {attemptTimes.Count}" "EBUSY")
                }

                match! retryWhileTransientAsync [| 0; 20; 60 |] (fun code -> code = Some "EBUSY") operation with
                | Ok() -> return failwith "Expected a lasting transient error to end in Error."
                | Error error ->
                    Vitest.expect(attemptTimes.Count).toBe (3)
                    Vitest.expect(attemptTimes.[1] - attemptTimes.[0] >= 19.0).toBe (true)
                    Vitest.expect(attemptTimes.[2] - attemptTimes.[1] >= 59.0).toBe (true)
                    Vitest.expect(error.Message).toBe ("busy 3")
                    return ()
            }
        )
)
