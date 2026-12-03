module ElectronCore.TextDocumentReaderTests

open Fable.Core
open Main.Services.TextDocument.TextDocumentReader
open Main.Bindings.Crypto
open Main.Bindings.Filesystem
open Main.Bindings.Path
open Arcitisa.Electron.Shared.FileIOTypes
open Vitest

[<Import("writeFile", "fs/promises")>]
let private writeBytesAsync (path: string) (bytes: byte[]) : JS.Promise<unit> = jsNative

let private utf8 (text: string) = bufferFromString text "utf8"

let private withDirectory (check: string -> JS.Promise<unit>) = promise {
    let! directoryPath = TestHelpers.createTempDirectoryAsync "arcitisa-text-io-"

    try
        do! check directoryPath
        do! TestHelpers.removeDirectoryAsync directoryPath
    with error ->
        do! TestHelpers.removeDirectoryAsync directoryPath
        return raise error
}

let private readText (directory: string) (name: string) = promise {
    let! dto, info = readTextDocumentAsync (join [| directory; name |]) name
    return dto, info.Value
}

Vitest.describe (
    "readTextDocumentAsync",
    fun () ->
        Vitest.test (
            "reads plain UTF-8 with the hash of the file bytes",
            fun () ->
                withDirectory (fun dir -> promise {
                    let bytes = utf8 "héllo"
                    do! writeBytesAsync (join [| dir; "a.txt" |]) bytes
                    let! dto, info = readText dir "a.txt"
                    Vitest.expect(dto.content).toBe "héllo"
                    Vitest.expect(info.encoding).toEqual TextFileEncoding.Utf8
                    Vitest.expect(info.readOnly).toEqual None
                    Vitest.expect(info.contentHash).toBe (sha256Hex bytes)
                    Vitest.expect(info.sizeBytes).toBe (float bytes.Length)
                })
        )

        Vitest.test (
            "reads UTF-8 with a BOM without the BOM in the content",
            fun () ->
                withDirectory (fun dir -> promise {
                    let bytes = bufferConcat [| [| 0xEFuy; 0xBBuy; 0xBFuy |]; utf8 "abc" |]
                    do! writeBytesAsync (join [| dir; "a.txt" |]) bytes
                    let! dto, info = readText dir "a.txt"
                    Vitest.expect(dto.content).toBe "abc"
                    Vitest.expect(info.encoding).toEqual TextFileEncoding.Utf8Bom
                    Vitest.expect(info.contentHash).toBe (sha256Hex bytes)
                })
        )

        Vitest.test (
            "reads UTF-16 LE with a BOM",
            fun () ->
                withDirectory (fun dir -> promise {
                    let bytes =
                        bufferConcat [|
                            [| 0xFFuy; 0xFEuy |]
                            bufferFromString "<a/>" "utf16le"
                        |]

                    do! writeBytesAsync (join [| dir; "a.xml" |]) bytes
                    let! dto, info = readText dir "a.xml"
                    Vitest.expect(dto.content).toBe "<a/>"
                    Vitest.expect(info.encoding).toEqual TextFileEncoding.Utf16LE
                })
        )

        Vitest.test (
            "reads UTF-16 BE with a BOM",
            fun () ->
                withDirectory (fun dir -> promise {
                    let swapped = bufferSwap16 (bufferFromString "<a/>" "utf16le")
                    do! writeBytesAsync (join [| dir; "a.xml" |]) (bufferConcat [| [| 0xFEuy; 0xFFuy |]; swapped |])
                    let! dto, info = readText dir "a.xml"
                    Vitest.expect(dto.content).toBe "<a/>"
                    Vitest.expect(info.encoding).toEqual TextFileEncoding.Utf16BE
                })
        )

        Vitest.test (
            "reads bytes that are not UTF-8 as read-only Windows-1252",
            fun () ->
                withDirectory (fun dir -> promise {
                    do! writeBytesAsync (join [| dir; "a.txt" |]) [| 0x63uy; 0x61uy; 0x66uy; 0xE9uy |]
                    let! dto, info = readText dir "a.txt"
                    Vitest.expect(dto.content).toBe "café"
                    Vitest.expect(info.encoding).toEqual TextFileEncoding.Windows1252
                    Vitest.expect(info.readOnly).toEqual (Some TextReadOnlyReason.NotUtf8)
                })
        )

        Vitest.test (
            "marks a 6 MiB file as too large to edit",
            fun () ->
                withDirectory (fun dir -> promise {
                    do! writeBytesAsync (join [| dir; "big.txt" |]) (utf8 (String.replicate (6 * 1024 * 1024) "a"))
                    let! _, info = readText dir "big.txt"
                    Vitest.expect(info.readOnly).toEqual (Some TextReadOnlyReason.TooLargeToEdit)
                })
        )

        Vitest.test (
            "reports a UTF-8 BOM file with a NUL byte as binary without info",
            fun () ->
                withDirectory (fun dir -> promise {
                    do! writeBytesAsync (join [| dir; "a.txt" |]) [| 0xEFuy; 0xBBuy; 0xBFuy; 0x61uy; 0uy; 0x62uy |]
                    let! dto, info = readTextDocumentAsync (join [| dir; "a.txt" |]) "a.txt"
                    Vitest.expect(dto.noPreview.Value.reason).toEqual NoPreviewReason.Binary
                    Vitest.expect(info).toEqual None
                })
        )

        Vitest.test (
            "reports a file with a NUL byte as binary without info",
            fun () ->
                withDirectory (fun dir -> promise {
                    do! writeBytesAsync (join [| dir; "a.bin" |]) [| 0x61uy; 0uy; 0x62uy |]
                    let! dto, info = readTextDocumentAsync (join [| dir; "a.bin" |]) "a.bin"
                    Vitest.expect(dto.noPreview.Value.reason).toEqual NoPreviewReason.Binary
                    Vitest.expect(info).toEqual None
                })
        )
)

let private withPreviewFile (name: string) (content: string) (check: string -> JS.Promise<unit>) = promise {
    let! directoryPath = TestHelpers.createTempDirectoryAsync "arcitisa-preview-"

    try
        let filePath = join [| directoryPath; name |]
        do! writeFileAsync filePath content TextEncoding.Utf8
        do! check filePath
        do! TestHelpers.removeDirectoryAsync directoryPath
    with error ->
        do! TestHelpers.removeDirectoryAsync directoryPath
        return raise error
}

[<Import("truncate", "fs/promises")>]
let private truncateFileAsync (path: string) (length: float) : JS.Promise<unit> = jsNative

/// A sparse file of the given size. The bytes are zeros and the test never reads them.
let private withSizedPreviewFile (name: string) (sizeBytes: float) (check: string -> JS.Promise<unit>) =
    withPreviewFile
        name
        ""
        (fun path -> promise {
            do! truncateFileAsync path sizeBytes
            do! check path
        })

let private megabytes (count: int) = float count * 1024.0 * 1024.0

Vitest.describe (
    "readFileForPreviewAsync",
    fun () ->
        Vitest.test (
            "reports a text file above 20 MB as too large",
            fun () ->
                withSizedPreviewFile
                    "big.txt"
                    (megabytes 21)
                    (fun path -> promise {
                        let! dto = Main.Services.TextDocument.TextDocumentReader.readFileForPreviewAsync path "big.txt"

                        Vitest
                            .expect(dto.noPreview)
                            .toEqual (
                                Some {|
                                    sizeBytes = megabytes 21
                                    reason = NoPreviewReason.TooLarge
                                |}
                            )
                    })
        )

        Vitest.test (
            "reports a small file with a NUL byte as binary",
            fun () ->
                withPreviewFile
                    "data.bin"
                    ("ab" + string (char 0) + "cd")
                    (fun path -> promise {
                        let! dto =
                            Main.Services.TextDocument.TextDocumentReader.readFileForPreviewAsync path "data.bin"

                        Vitest
                            .expect(dto.noPreview)
                            .toEqual (
                                Some {|
                                    sizeBytes = 5.0
                                    reason = NoPreviewReason.Binary
                                |}
                            )
                    })
        )

        Vitest.test (
            "returns the content of a small markdown file",
            fun () ->
                withPreviewFile
                    "note.md"
                    "# Title"
                    (fun path -> promise {
                        let! dto = Main.Services.TextDocument.TextDocumentReader.readFileForPreviewAsync path "note.md"
                        Vitest.expect(dto.fileType).toEqual FileContentType.Markdown
                        Vitest.expect(dto.content).toBe "# Title"
                    })
        )

        Vitest.test (
            "previews a small PDF that has NUL bytes in its first 8 KB",
            fun () ->
                withPreviewFile
                    "doc.pdf"
                    ("%PDF" + string (char 0) + "-1")
                    (fun path -> promise {
                        let! dto = Main.Services.TextDocument.TextDocumentReader.readFileForPreviewAsync path "doc.pdf"
                        Vitest.expect(dto.fileType).toEqual FileContentType.PDF
                        Vitest.expect(dto.content).toBe "JVBERgAtMQ=="
                    })
        )

        Vitest.test (
            "previews a UTF-16 LE text file with a BOM as text",
            fun () ->
                // FF FE is the BOM, the rest is "<a/>" in UTF-16 LE, so every second byte is NUL.
                withPreviewFile
                    "info.xml"
                    ""
                    (fun path -> promise {
                        do!
                            writeBytesAsync path [|
                                0xFFuy
                                0xFEuy
                                0x3Cuy
                                0uy
                                0x61uy
                                0uy
                                0x2Fuy
                                0uy
                                0x3Euy
                                0uy
                            |]

                        let! dto =
                            Main.Services.TextDocument.TextDocumentReader.readFileForPreviewAsync path "info.xml"

                        Vitest.expect(dto.noPreview).toEqual None
                        Vitest.expect(dto.content).toBe "<a/>"
                    })
        )

        Vitest.test (
            "previews a zero-byte text file as empty text",
            fun () ->
                withPreviewFile
                    "empty.txt"
                    ""
                    (fun path -> promise {
                        let! dto =
                            Main.Services.TextDocument.TextDocumentReader.readFileForPreviewAsync path "empty.txt"

                        Vitest.expect(dto.noPreview).toEqual None
                        Vitest.expect(dto.content).toBe ""
                    })
        )

        Vitest.test (
            "reports a PDF above 50 MB as too large",
            fun () ->
                withSizedPreviewFile
                    "big.pdf"
                    (megabytes 51)
                    (fun path -> promise {
                        let! dto = Main.Services.TextDocument.TextDocumentReader.readFileForPreviewAsync path "big.pdf"

                        Vitest
                            .expect(dto.noPreview)
                            .toEqual (
                                Some {|
                                    sizeBytes = megabytes 51
                                    reason = NoPreviewReason.TooLarge
                                |}
                            )
                    })
        )

        Vitest.test (
            "reports a directory as binary without opening it",
            fun () -> promise {
                let! directoryPath = TestHelpers.createTempDirectoryAsync "arcitisa-preview-dir-"

                try
                    let! dto =
                        Main.Services.TextDocument.TextDocumentReader.readFileForPreviewAsync directoryPath "folder"

                    Vitest.expect(dto.fileType).toEqual FileContentType.NoPreview
                    Vitest.expect(dto.noPreview.Value.reason).toEqual NoPreviewReason.Binary
                    do! TestHelpers.removeDirectoryAsync directoryPath
                with error ->
                    do! TestHelpers.removeDirectoryAsync directoryPath
                    return raise error
            }
        )
)
