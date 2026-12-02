module ElectronCore.FileWatcherConfigTests

open Main.Services.FileWatcher.FileWatcherConfig
open Vitest

Vitest.describe (
    "FileWatcherConfig",
    fun () ->
        Vitest.test (
            "file watcher polling defaults to Windows only",
            fun () ->
                Vitest.expect(shouldUsePollingByDefault "win32").toBe (true)
                Vitest.expect(shouldUsePollingByDefault "WIN32").toBe (true)
                Vitest.expect(shouldUsePollingByDefault "linux").toBe (false)
                Vitest.expect(shouldUsePollingByDefault "darwin").toBe (false)
        )

        Vitest.test (
            "a candidate path relative to the watch root is judged like an absolute one",
            fun () ->
                let root = Main.FileTreeCreator.normalizeRootPath "/arc"

                Vitest.expect(isStructuralFileWatcherPath root "assays/A1/isa.assay.xlsx" None).toBe true
                Vitest.expect(isStructuralFileWatcherPath root "assays/A1/dataset/data.txt" None).toBe false
                Vitest.expect(isStructuralFileWatcherPath root "studies/S1/isa.study.xlsx" None).toBe true
                Vitest.expect(isStructuralFileWatcherPath root "../outside/isa.assay.xlsx" None).toBe false
        )

        Vitest.test (
            "a staging folder directly inside a zone folder does not look like an entity",
            fun () ->
                let staging = ".arcitisa-import-0123456789abcdef0123456789abcdef"

                Vitest.expect(isStructuralFileWatcherPath "/arc" "/arc/assays/A1/isa.assay.xlsx" None).toBe true

                Vitest.expect(isStructuralFileWatcherPath "/arc" $"/arc/assays/{staging}/isa.assay.xlsx" None).toBe
                    false
        )

        Vitest.test (
            "an ARC folder named like a staging folder, or inside a staging folder or .git, is not hidden",
            fun () ->
                let staging = ".arcitisa-import-0123456789abcdef0123456789abcdef"

                for arcFolder in
                    [
                        $"/tmp/{staging}"
                        $"/tmp/{staging}/arc"
                        "/tmp/.git/arc"
                    ] do
                    let root = Main.FileTreeCreator.normalizeRootPath arcFolder

                    Vitest.expect(isStructuralFileWatcherPath root (root + "/assays/A1/isa.assay.xlsx") None).toBe true
                    Vitest.expect(isStructuralFileWatcherPath root "studies/S1/isa.study.xlsx" None).toBe true
        )

        Vitest.test (
            "ARCITISA_WATCH_POLLING forces polling on any platform",
            fun () ->
                Vitest.expect(resolveFileWatcherPolling "linux" None None).toBe false
                Vitest.expect(resolveFileWatcherPolling "darwin" None None).toBe false
                Vitest.expect(resolveFileWatcherPolling "win32" None None).toBe true
                Vitest.expect(resolveFileWatcherPolling "linux" (Some "1") None).toBe true
                Vitest.expect(resolveFileWatcherPolling "darwin" (Some "1") None).toBe true
                Vitest.expect(resolveFileWatcherPolling "linux" (Some "0") None).toBe false
                Vitest.expect(resolveFileWatcherPolling "linux" (Some "1") (Some false)).toBe false

                let polling = createWatchOptions "/arc" true defaultFileWatcherTuning
                let native = createWatchOptions "/arc" false defaultFileWatcherTuning
                Vitest.expect(polling.usePolling).toEqual (Some true)
                Vitest.expect(native.usePolling).toEqual None
        )

        Vitest.test (
            "ignores LFS backup paths while accepting regular files",
            fun () ->
                let guidSuffix = String.replicate 32 "a"
                let backupPath = $"C:/arc/data.bin.vcs-lfs-backup-{guidSuffix}"

                Vitest
                    .expect(Main.Services.FileWatcher.FileWatcherConfig.isFileWatcherPathIgnored backupPath)
                    .toBe (true)

                Vitest
                    .expect(Main.Services.FileWatcher.FileWatcherConfig.isFileWatcherPathIgnored "C:/arc/data.bin")
                    .toBe (false)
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
                    Vitest
                        .expect(Main.Services.FileWatcher.FileWatcherConfig.isFileWatcherPathIgnored lockFilePath)
                        .toBe (true)

                for regularPath in
                    [
                        "C:/arc/Book1.xlsx"
                        "C:/arc/data~$1.xlsx"
                        "C:/arc/~$drafts"
                        "C:/arc/~$drafts/notes.md"
                    ] do
                    Vitest
                        .expect(Main.Services.FileWatcher.FileWatcherConfig.isFileWatcherPathIgnored regularPath)
                        .toBe (false)
        )
)
