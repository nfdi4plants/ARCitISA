module internal Arcitisa.Components.Page.FileViewer.Helper.Base64Tests

open Vitest

Vitest.describe (
    "Base64",
    fun () ->
        Vitest.test (
            "byteLength returns the decoded size of padded base64",
            fun () ->
                Vitest.expect(Base64.byteLength "YWJj").toBe 3
                Vitest.expect(Base64.byteLength "YWI=").toBe 2
                Vitest.expect(Base64.byteLength "YQ==").toBe 1
        )

        Vitest.test (
            "byteLength does not throw or go negative on content that is not base64",
            fun () ->
                Vitest.expect(Base64.byteLength "").toBe 0
                Vitest.expect(Base64.byteLength "=").toBe 0
                Vitest.expect(Base64.byteLength "%%%").toBe 0
        )
)
