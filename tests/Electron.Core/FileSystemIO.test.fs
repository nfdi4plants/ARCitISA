module ElectronCore.FileSystemIOTests

open Fable.Core
open Main.Bindings.Path
open Main.Services.FileSystem.FileSystemIO
open Vitest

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
                        return raise (TestHelpers.nodeError "directory is still changing" "ENOTEMPTY")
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
                    return raise (TestHelpers.nodeError "path is busy" "EBUSY")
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
                    return raise (TestHelpers.nodeError "missing" "ENOENT")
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
                    attemptTimes.Add(JS.Constructors.Date.now ())
                    return raise (TestHelpers.nodeError $"busy {attemptTimes.Count}" "EBUSY")
                }

                match! retryWhileTransientAsync [| 0; 20; 60 |] (fun code -> code = Some "EBUSY") operation with
                | Ok() -> return failwith "Expected a lasting transient error to end in Error."
                | Error error ->
                    Vitest.expect(attemptTimes.Count).toBe (3)
                    Vitest.expect(attemptTimes.[1] - attemptTimes.[0]).toBeGreaterThan (18.0)
                    Vitest.expect(attemptTimes.[2] - attemptTimes.[1]).toBeGreaterThan (58.0)
                    Vitest.expect(error.Message).toBe ("busy 3")
                    return ()
            }
        )
)

Vitest.describe (
    "FileSystemIO path checks",
    fun () ->

        Vitest.test (
            "requireDirectoryAsync accepts a folder and rejects a file or a missing path",
            fun () -> promise {
                let! directory = TestHelpers.createTempDirectoryAsync "arcitisa-require-directory-"

                try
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

                    do! TestHelpers.removeDirectoryAsync directory
                with error ->
                    do! TestHelpers.removeDirectoryAsync directory
                    return raise error
            }
        )

        Vitest.test (
            "requirePathAbsentAsync accepts a missing path and rejects a file or a folder",
            fun () -> promise {
                let! directory = TestHelpers.createTempDirectoryAsync "arcitisa-require-absent-"

                try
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

                    do! TestHelpers.removeDirectoryAsync directory
                with error ->
                    do! TestHelpers.removeDirectoryAsync directory
                    return raise error
            }
        )
)
