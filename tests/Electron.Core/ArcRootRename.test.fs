module ElectronCore.ArcRootRenameTests

open Main.Bindings.Path
open Main.Services.FileSystem.ArcRootRename
open Vitest

Vitest.describe (
    "ArcRootRename",
    fun () ->
        Vitest.test (
            "tryBuildOpenArcRootRenamePlan applies the shared rename-name validation rules",
            fun () ->
                match tryBuildOpenArcRootRenamePlan "C:/work/current-arc" "bad\u0000name" with
                | Ok _ -> failwith "Expected ARC root rename to reject null characters."
                | Error error -> Vitest.expect(error.Message).toContain ("null")
        )

        Vitest.test (
            "tryBuildOpenArcRootRenamePlan rejects the current folder name in any letter case",
            fun () ->
                for sameName in [ "current-arc"; "Current-ARC" ] do
                    match tryBuildOpenArcRootRenamePlan "C:/work/current-arc" sameName with
                    | Ok plan -> failwith $"Expected '{sameName}' to be rejected, got {plan.TargetPath}."
                    | Error error ->
                        Vitest
                            .expect(error.Message)
                            .toBe ("New ARC folder name must be different from the current folder name.")
        )

        Vitest.test (
            "an EBUSY rename failure maps to a readable message with the code",
            fun () ->
                let busy = TestHelpers.nodeError "busy" "EBUSY"

                let mapped = mapArcRootRenameDiskError "/arcs/a" "/arcs/b" busy

                Vitest.expect(mapped.Message).toContain "in use"
                Vitest.expect(mapped.Message).toContain "(EBUSY)"
        )

        Vitest.test (
            "an unknown rename failure keeps the code and the native message",
            fun () ->
                let other = TestHelpers.nodeError "cross-device link not permitted" "EXDEV"

                let mapped = mapArcRootRenameDiskError "/arcs/a" "/arcs/b" other

                Vitest.expect(mapped.Message).toContain "cross-device link not permitted"
                Vitest.expect(mapped.Message).toContain "EXDEV"
        )

        Vitest.test (
            "the rename retries wait up to four seconds on win32 and keep the short table elsewhere",
            fun () ->
                Vitest.expect(renameRetryDelaysMs "win32").toEqual [| 0; 100; 300; 1000; 2000; 4000 |]
                Vitest.expect(renameRetryDelaysMs "linux").toEqual [| 0; 75; 200; 500 |]
        )

        Vitest.test (
            "renameOpenArcRootDirectoryOnDisk rejects a source folder that no longer exists",
            fun () ->
                TestHelpers.withTempDirectory
                    "arcitisa-root-rename-missing-"
                    (fun root -> promise {
                        let missingArcPath = join [| root; "missing-arc" |]

                        let sourcePath =
                            match tryBuildOpenArcRootRenamePlan missingArcPath "renamed-arc" with
                            | Ok plan -> plan.SourcePath
                            | Error error -> failwith error.Message

                        match! renameOpenArcRootDirectoryOnDisk missingArcPath "renamed-arc" with
                        | Ok targetPath -> failwith $"Expected the rename to fail: {targetPath}"
                        | Error error ->
                            Vitest
                                .expect(error.Message)
                                .toBe (
                                    $"Cannot rename '{sourcePath}' because the source path no longer exists on disk."
                                )

                            let! targetExists = TestHelpers.pathExistsAsync (join [| root; "renamed-arc" |])
                            Vitest.expect(targetExists).toBe false
                    })
        )
)
