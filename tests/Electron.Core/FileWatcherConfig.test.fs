module ElectronCore.FileWatcherConfigTests

open Main.Services.FileWatcher.FileWatcherConfig
open Arcitisa.Components.Shared
open Vitest

Vitest.describe (
    "FileWatcherConfig",
    fun () ->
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
            "polling is the default on Windows in any letter case, and ARCITISA_WATCH_POLLING forces it elsewhere",
            fun () ->
                Vitest.expect(resolveFileWatcherPolling "linux" None None).toBe false
                Vitest.expect(resolveFileWatcherPolling "darwin" None None).toBe false
                Vitest.expect(resolveFileWatcherPolling "win32" None None).toBe true
                Vitest.expect(resolveFileWatcherPolling "WIN32" None None).toBe true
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

                Vitest.expect(isFileWatcherPathIgnored backupPath).toBe (true)

                Vitest.expect(isFileWatcherPathIgnored "C:/arc/data.bin").toBe (false)
        )

        Vitest.test (
            "an LFS backup directly inside a zone folder is not watched, although its path looks like an entity folder",
            fun () ->
                let root = Main.FileTreeCreator.normalizeRootPath "/arc"
                let guidSuffix = String.replicate 32 "a"
                let backupPath = $"{root}/assays/data.bin.vcs-lfs-backup-{guidSuffix}"

                Vitest.expect(isStructuralFileWatcherPath root $"{root}/assays/data.bin" None).toBe true
                Vitest.expect(isStructuralFileWatcherPath root backupPath None).toBe false
        )

        Vitest.test (
            "ignores the lock files of open Office and LibreOffice documents, but not regular files or folders",
            fun () ->
                // Excel writes `~$Book1.xlsx` next to an open `Book1.xlsx`.
                // The rule still ignores `.~$`, which the older rule matched.
                for lockFilePath in
                    [
                        "C:/arc/~$Book1.xlsx"
                        "C:/arc/assays/AssayA/~$Report.docx"
                        "C:/arc/.~$Book1.xlsx"
                        "C:/arc/.~lock.Book1.xlsx#"
                    ] do
                    Vitest.expect(isFileWatcherPathIgnored lockFilePath).toBe (true)

                for regularPath in
                    [
                        "C:/arc/Book1.xlsx"
                        "C:/arc/data~$1.xlsx"
                        "C:/arc/~$drafts"
                        "C:/arc/~$drafts/notes.md"
                    ] do
                    Vitest.expect(isFileWatcherPathIgnored regularPath).toBe (false)
        )

        Vitest.test (
            "platform junk names are never structural",
            fun () ->
                let junkPaths = [
                    ".DS_Store"
                    "._isa.investigation.xlsx"
                    ".directory"
                    "Thumbs.db"
                    "desktop.ini"
                    "assays/.DS_Store"
                    "assays/Thumbs.db"
                    "studies/desktop.ini"
                    "assays/A1/Thumbs.db"
                    "assays/A1/._isa.assay.xlsx"
                    "studies/S1/desktop.ini"
                ]

                for junkPath in junkPaths do
                    Vitest.expect(ArcEntityPathRules.isStructuralWatcherPath junkPath None).toBe false

                    Vitest.expect(isStructuralFileWatcherPath "/arc" ("/arc/" + junkPath) None).toBe false

                let structuralPaths = [
                    ""
                    "isa.investigation.xlsx"
                    "LICENSE"
                    ".gitattributes"
                    "assays"
                    "assays/A1"
                    "assays/A1/isa.assay.xlsx"
                    "assays/A1/isa.datamap.xlsx"
                    "studies/S1/isa.study.xlsx"
                    "workflows/W1/isa.workflow.xlsx"
                    "workflows/W1/workflow.cwl"
                    "runs/R1/isa.run.xlsx"
                    "runs/R1/run.cwl"
                    "runs/R1/run.yml"
                ]

                for structuralPath in structuralPaths do
                    Vitest.expect(ArcEntityPathRules.isStructuralWatcherPath structuralPath None).toBe true

                let payloadPaths = [
                    "README.md"
                    "notes"
                    "assays/A1/dataset"
                    "assays/A1/dataset/data.txt"
                    "assays/A1/protocols/isa.assay.xlsx"
                    "studies/S1/resources/table.csv"
                    "assays/A1/workflow.cwl"
                    "workflows/W1/run.yml"
                    "runs/R1/scripts/run.cwl"
                    "extra/deep/file.txt"
                    "assays/.hidden"
                ]

                for payloadPath in payloadPaths do
                    Vitest.expect(ArcEntityPathRules.isStructuralWatcherPath payloadPath None).toBe false

                // A directory hint separates files from folders where the shape allows both.
                Vitest.expect(ArcEntityPathRules.isStructuralWatcherPath "assays/readme.txt" (Some false)).toBe false
                Vitest.expect(ArcEntityPathRules.isStructuralWatcherPath "assays/A1" (Some false)).toBe false
                Vitest.expect(ArcEntityPathRules.isStructuralWatcherPath "assays/A1" (Some true)).toBe true

                Vitest
                    .expect(
                        isStructuralFileWatcherPath
                            "/arc"
                            "/arc/assays/A1/.arcitisa-import-0123456789abcdef0123456789abcdef"
                            None
                    )
                    .toBe
                    false
        )
)
