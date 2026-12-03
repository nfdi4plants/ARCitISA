module ElectronCore.FileImportAuthorizationTests

open Main.Services.FileImport.FileImportAuthorization
open Vitest

Vitest.describe (
    "external file picker authorization",
    fun () ->
        Vitest.test (
            "returns picker-owned paths once to the window that selected them",
            fun () ->
                let authorizationId = issue 7101 [| "C:/selected/one.txt"; "C:/selected/two.csv" |]

                match consume 7102 authorizationId with
                | Ok _ -> failwith "A different renderer window must not consume the selection."
                | Error _ -> ()

                match consume 7101 authorizationId with
                | Error error -> failwith error.Message
                | Ok paths -> Vitest.expect(paths).toEqual ([| "C:/selected/one.txt"; "C:/selected/two.csv" |])

                match consume 7101 authorizationId with
                | Ok _ -> failwith "A picker authorization must not be reusable."
                | Error error -> Vitest.expect(error.Message).toContain ("not authorized")
        )

        Vitest.test (
            "a new picker result invalidates the window's earlier selection",
            fun () ->
                let earlier = issue 7103 [| "C:/selected/earlier.txt" |]
                let latest = issue 7103 [| "C:/selected/latest.txt" |]

                match consume 7103 earlier with
                | Ok _ -> failwith "The replaced picker authorization must be rejected."
                | Error _ -> ()

                match consume 7103 latest with
                | Error error -> failwith error.Message
                | Ok paths -> Vitest.expect(paths).toEqual ([| "C:/selected/latest.txt" |])
        )
)
