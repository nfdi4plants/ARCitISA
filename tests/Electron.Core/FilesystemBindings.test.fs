module ElectronCore.FilesystemBindingsTests

open Main.Bindings.Filesystem
open Main.Bindings.Path
open Arcitisa.Electron.Shared.FileIOHelper
open Arcitisa.Electron.Shared.FileIOTypes
open Vitest

Vitest.describe (
    "tryGetNodeErrorCode",
    fun () ->
        Vitest.test (
            "returns ENOENT for a failed stat of a missing path",
            fun () -> promise {
                let! directoryPath = TestHelpers.createTempDirectoryAsync "arcitisa-error-code-"

                try
                    try
                        let! _ = statAsync (join [| directoryPath; "missing.txt" |])
                        failwith "stat of a missing path did not fail"
                    with error ->
                        Vitest.expect(tryGetNodeErrorCode error).toEqual (Some "ENOENT")

                    do! TestHelpers.removeDirectoryAsync directoryPath
                with error ->
                    do! TestHelpers.removeDirectoryAsync directoryPath
                    return raise error
            }
        )

        Vitest.test (
            "returns None for an error without a code",
            fun () -> Vitest.expect(tryGetNodeErrorCode (exn "plain")).toEqual None
        )
)
