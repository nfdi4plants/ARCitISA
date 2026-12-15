module ElectronCore.FileSystemIOTests

open Main.Bindings.Path
open Main.Services.FileSystem.FileSystemIO
open Arcitisa.Components.Shared
open Vitest

Vitest.describe (
    "FileSystemIO retries",
    fun () ->

        for code, retried in
            [
                "ENOTEMPTY", true
                "EBUSY", true
                "EPERM", true
                "EACCES", true
                "ENOENT", false
            ] do
            let behavior = if retried then "retries" else "does not retry"

            Vitest.test (
                $"removePathWithRetriesAsync {behavior} {code}",
                fun () -> promise {
                    let mutable attempts = 0
                    let targetPath = "/tmp/arcitisa-retry-target"

                    let removePathAsync path = promise {
                        attempts <- attempts + 1
                        Vitest.expect(path).toBe (targetPath)

                        if attempts < 3 then
                            return raise (TestHelpers.nodeError "the remove failed" code)
                    }

                    Vitest.vi.useFakeTimers () |> ignore

                    try
                        let removal = removePathWithRetriesAsync removePathAsync targetPath
                        do! Vitest.vi.advanceTimersByTimeAsync (Array.sum defaultRetryDelaysMs)
                        let! result = removal
                        Vitest.expect(attempts).toBe (if retried then 3 else 1)
                        Vitest.expect(Result.isOk result).toBe retried
                    finally
                        Vitest.vi.useRealTimers () |> ignore
                }
            )

        Vitest.test (
            "retryWhileTransientAsync stops at the first error that is not transient",
            fun () -> promise {
                let mutable attempts = 0

                let operation () = promise {
                    attempts <- attempts + 1
                    return raise (TestHelpers.nodeError "missing" "ENOENT")
                }

                match! retryWhileTransientAsync [| 0; 0; 0 |] (fun code -> code = Some "EBUSY") operation with
                | Ok() -> failwith "Expected a non-transient error to end in Error."
                | Error _ -> Vitest.expect(attempts).toBe (1)
            }
        )

        Vitest.test (
            "retryWhileTransientAsync waits each delay before its attempt and returns the last error",
            fun () -> promise {
                let mutable attempts = 0

                let operation () = promise {
                    attempts <- attempts + 1
                    return raise (TestHelpers.nodeError $"busy {attempts}" "EBUSY")
                }

                Vitest.vi.useFakeTimers () |> ignore

                try
                    let result =
                        retryWhileTransientAsync [| 0; 20; 60 |] (fun code -> code = Some "EBUSY") operation

                    do! Vitest.vi.advanceTimersByTimeAsync 19
                    Vitest.expect(attempts).toBe (1)

                    do! Vitest.vi.advanceTimersByTimeAsync 1
                    Vitest.expect(attempts).toBe (2)

                    do! Vitest.vi.advanceTimersByTimeAsync 59
                    Vitest.expect(attempts).toBe (2)

                    do! Vitest.vi.advanceTimersByTimeAsync 1
                    Vitest.expect(attempts).toBe (3)

                    match! result with
                    | Ok() -> failwith "Expected a lasting transient error to end in Error."
                    | Error error -> Vitest.expect(error.Message).toBe ("busy 3")
                finally
                    Vitest.vi.useRealTimers () |> ignore
            }
        )
)

Vitest.describe (
    "FileSystemIO path checks",
    fun () ->

        Vitest.test (
            "requireDirectoryAsync accepts a folder and rejects a file or a missing path",
            fun () ->
                TestHelpers.withTempDirectory
                    "arcitisa-require-directory-"
                    (fun directory -> promise {
                        let filePath = join [| directory; "note.txt" |]
                        let missingPath = join [| directory; "missing" |]
                        do! ARCtrl.FileSystemHelper.writeFileTextAsync filePath ""

                        match! requireDirectoryAsync directory "Expected a folder to be accepted." with
                        | Ok path -> Vitest.expect(path).toBe (directory)
                        | Error error -> failwith error.Message

                        match! requireDirectoryAsync filePath "file message" with
                        | Ok _ -> failwith "Expected a file to be rejected."
                        | Error error -> Vitest.expect(error.Message).toBe ("file message")

                        match! requireDirectoryAsync missingPath "missing message" with
                        | Ok _ -> failwith "Expected a missing path to be rejected."
                        | Error error -> Vitest.expect(error.Message).toBe ("missing message")
                    })
        )

        Vitest.test (
            "requirePathAbsentAsync accepts a missing path and rejects a file or a folder",
            fun () ->
                TestHelpers.withTempDirectory
                    "arcitisa-require-absent-"
                    (fun directory -> promise {
                        let filePath = join [| directory; "note.txt" |]
                        let missingPath = join [| directory; "missing" |]
                        do! ARCtrl.FileSystemHelper.writeFileTextAsync filePath ""

                        match! requirePathAbsentAsync missingPath "Expected a missing path to be accepted." with
                        | Ok() -> ()
                        | Error error -> failwith error.Message

                        match! requirePathAbsentAsync filePath "file exists" with
                        | Ok() -> failwith "Expected an existing file to be rejected."
                        | Error error -> Vitest.expect(error.Message).toBe ("file exists")

                        match! requirePathAbsentAsync directory "folder exists" with
                        | Ok() -> failwith "Expected an existing folder to be rejected."
                        | Error error -> Vitest.expect(error.Message).toBe ("folder exists")
                    })
        )
)

Vitest.describe (
    "FileSystemIO rename messages",
    fun () ->
        Vitest.test (
            "a rename that finds the destination taken reports source and target in order",
            fun () ->
                for code in [ "EEXIST"; "ENOTEMPTY" ] do
                    let mapped =
                        mapRenameDiskError "assays/A1" "assays/A2" (TestHelpers.nodeError "taken" code)

                    Vitest.expect(mapped.Message).toBe
                        "Cannot rename 'assays/A1' to 'assays/A2' because the destination already exists."
        )
)

Vitest.describe (
    "FileSystemIO real paths",
    fun () ->
        Vitest.test (
            "resolves a path through a link to its real path",
            fun () ->
                TestHelpers.withTempArcWith
                    "arcitisa-real-path-"
                    "RealPathArc"
                    ignore
                    (fun arcPath -> promise {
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
                TestHelpers.withTempArcWith
                    "arcitisa-real-path-"
                    "RealPathArc"
                    ignore
                    (fun arcPath -> promise {
                        let linkedArcPath = join [| dirname arcPath; "linked-arc" |]
                        do! TestHelpers.createFolderLinkAsync arcPath linkedArcPath

                        // Resolving a missing path fails like it does on drives that cannot resolve real paths.
                        let missingPath = join [| linkedArcPath; "missing" |]
                        let! resolvedPath = tryResolveRealPathAsync missingPath

                        Vitest.expect(resolvedPath).toBe (missingPath)
                    })
        )
)
