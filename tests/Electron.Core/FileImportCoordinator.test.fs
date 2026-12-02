module ElectronCore.FileImportCoordinatorTests

open Arcitisa.Electron.Shared.FileIOTypes
open Vitest

module FileImportCoordinator = Main.Services.FileImport.FileImportCoordinator

Vitest.describe (
    "File import progress publisher",
    fun () ->
        let importAt step completed total : FileImportProgress = {
            step = step
            completedItems = completed
            totalItems = total
        }

        let withFakeTimers (body: ResizeArray<int> -> FileImportCoordinator.ThrottledProgressPublisher -> unit) =
            Vitest.vi.useFakeTimers () |> ignore

            try
                let published = ResizeArray<int>()

                let publisher =
                    FileImportCoordinator.createThrottledProgressPublisher
                        100
                        (fun progress -> published.Add progress.completedItems)

                body published publisher
            finally
                Vitest.vi.useRealTimers () |> ignore

        Vitest.test (
            "publishes the first report of a burst at once and the latest one after the interval",
            fun () ->
                withFakeTimers (fun published publisher ->
                    publisher.Report(importAt FileImportStep.Copying 1 100)
                    publisher.Report(importAt FileImportStep.Copying 2 100)
                    publisher.Report(importAt FileImportStep.Copying 3 100)
                    Vitest.expect(published.ToArray() |> Array.map string).toEqual ([| 1 |] |> Array.map string)
                    Vitest.vi.advanceTimersByTime 100 |> ignore
                    Vitest.expect(published.ToArray() |> Array.map string).toEqual ([| 1; 3 |] |> Array.map string)
                    Vitest.vi.advanceTimersByTime 500 |> ignore
                    Vitest.expect(published.ToArray() |> Array.map string).toEqual ([| 1; 3 |] |> Array.map string)
                )
        )

        Vitest.test (
            "publishes a step change at once",
            fun () ->
                withFakeTimers (fun published publisher ->
                    publisher.Report(importAt FileImportStep.Copying 1 100)
                    publisher.Report(importAt FileImportStep.Publishing 2 100)
                    Vitest.expect(published.ToArray() |> Array.map string).toEqual ([| 1; 2 |] |> Array.map string)
                )
        )

        Vitest.test (
            "publishes a finished step at once and replaces the pending report",
            fun () ->
                withFakeTimers (fun published publisher ->
                    publisher.Report(importAt FileImportStep.Copying 1 100)
                    publisher.Report(importAt FileImportStep.Copying 2 100)
                    publisher.Report(importAt FileImportStep.Copying 100 100)
                    Vitest.expect(published.ToArray() |> Array.map string).toEqual ([| 1; 100 |] |> Array.map string)
                    Vitest.vi.advanceTimersByTime 500 |> ignore
                    Vitest.expect(published.ToArray() |> Array.map string).toEqual ([| 1; 100 |] |> Array.map string)
                )
        )

        Vitest.test (
            "drops a pending publish after Stop",
            fun () ->
                withFakeTimers (fun published publisher ->
                    publisher.Report(importAt FileImportStep.Copying 1 100)
                    publisher.Report(importAt FileImportStep.Copying 2 100)
                    publisher.Stop()
                    Vitest.vi.advanceTimersByTime 500 |> ignore
                    Vitest.expect(published.ToArray() |> Array.map string).toEqual ([| 1 |] |> Array.map string)
                )
        )
)
