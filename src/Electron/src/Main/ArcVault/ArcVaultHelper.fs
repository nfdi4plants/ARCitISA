module Main.ArcVaultHelper


open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.FileIOHelper
open Arcitisa.Electron.Shared.FileIOTypes
open ARCtrl
open Fable.Electron
open Main
open Main.ARCtrlExtensions

let arcNotOpenError () =
    exn "No ARC is open. Open an ARC and try again."

/// This function mutably sets the datamap on the correct parent based on the datamap parent info included in the file content DTO.
/// It also ensures that the static hash is preserved to avoid unnecessary changes to the ARC when saving a datamap.
let private setDataMapByParentInfo (arc: ARC) (dmpi: DatamapParentInfo) (dm: Datamap) : Result<unit, exn> =
    try
        arc.TryGetDataMap dmpi
        |> Option.iter (fun currentDataMap -> dm.StaticHash <- currentDataMap.StaticHash)

        if arc.TrySetDataMap(dmpi, Some dm) then
            Ok()
        else
            let parentPath = DatamapParentInfo.toFolderPath dmpi

            Error(
                exn
                    $"Could not save the DataMap because parent '{parentPath}' was not found in the current ARC. Refresh the File Explorer and try again."
            )
    with e ->
        Error(exn $"Failed to set datamap on ARC: {e.Message}")

/// ARCtrl.Json carries no DataMap hash, so the DataMap of an edited entity arrives with hash 0 and would count as changed.
/// A DataMap that the edit adds keeps hash 0 because it is new.
let private keepDataMapStaticHash (oldDataMap: Datamap option) (newDataMap: Datamap option) : unit =
    match oldDataMap, newDataMap with
    | Some oldDm, Some newDm -> newDm.StaticHash <- oldDm.StaticHash
    | _ -> ()

/// This function should only be used for partial updates to an ARC based on a file content DTO.
let updateARCByFileContentDTO (oldArc: ARC) (dto: FileContentDTO) : Result<ARC, exn> =
    let arcfile = FileContentDTO.toArcFile dto

    match arcfile with
    | None -> Error(exn $"Unsupported file type for saving: {dto.fileType}")
    | Some arcfile ->
        match arcfile with
        // if we get an investigation we are only interested in updating the investigation part of the ARC, so we can avoid deserializing and reserializing the whole ARC which is costly for large ARCs.
        // This only works under the assumption, that we did not in fact do any changes to assay, study, ... . These are reused from the existing Investigation.
        | ArcFiles.Investigation newInvestigation ->
            newInvestigation.Assays <- oldArc.Assays
            newInvestigation.Studies <- oldArc.Studies
            newInvestigation.Runs <- oldArc.Runs
            newInvestigation.Workflows <- oldArc.Workflows

            let newArc =
                ARC.fromArcInvestigation (newInvestigation, oldArc.FileSystem, ?license = oldArc.License)

            newArc.StaticHash <- oldArc.StaticHash
            Ok newArc
        | ArcFiles.DataMap(dmpiOpt, dm) ->
            match dmpiOpt with
            | None -> Error(exn "DataMap file must include datamap parent info in its path for saving.")
            | Some dmpi ->
                match setDataMapByParentInfo oldArc dmpi dm with
                | Ok() -> Ok oldArc
                | Error e -> Error e
        | ArcFiles.Assay newAssay ->
            let oldAssayOpt = oldArc.TryGetAssay newAssay.Identifier

            match oldAssayOpt with
            | Some oldAssay ->
                newAssay.StaticHash <- oldAssay.StaticHash
                keepDataMapStaticHash oldAssay.Datamap newAssay.Datamap
                oldArc.SetAssay(newAssay.Identifier, newAssay)
                Ok oldArc
            | None ->
                oldArc.AddAssay(newAssay)
                Ok oldArc
        | ArcFiles.Study(newStudy, _) ->
            let oldStudyOpt = oldArc.TryGetStudy newStudy.Identifier

            match oldStudyOpt with
            | Some oldStudy ->
                newStudy.StaticHash <- oldStudy.StaticHash
                keepDataMapStaticHash oldStudy.Datamap newStudy.Datamap
                oldArc.SetStudy(newStudy.Identifier, newStudy)
                Ok oldArc
            | None ->
                oldArc.AddStudy(newStudy)
                Ok oldArc
        | ArcFiles.Workflow newWorkflow ->
            let oldWorkflowOpt = oldArc.TryGetWorkflow newWorkflow.Identifier

            match oldWorkflowOpt with
            | Some oldWorkflow ->
                // The metadata DTO's ARCtrl JSON does not carry CWL sidecar content.
                newWorkflow.CWLDescription <- oldWorkflow.CWLDescription
                newWorkflow.StaticHash <- oldWorkflow.StaticHash
                WorkflowPayloads.syncWorkflowPayloadBaseline oldWorkflow newWorkflow
                keepDataMapStaticHash oldWorkflow.Datamap newWorkflow.Datamap
                oldArc.SetWorkflow(newWorkflow.Identifier, newWorkflow)
                Ok oldArc
            | None ->
                oldArc.AddWorkflow(newWorkflow)
                Ok oldArc
        | ArcFiles.Run newRun ->
            let oldRunOpt = oldArc.TryGetRun newRun.Identifier

            match oldRunOpt with
            | Some oldRun ->
                // Metadata edits must retain the independently persisted CWL and YAML payloads.
                newRun.CWLDescription <- oldRun.CWLDescription
                newRun.CWLInput <- oldRun.CWLInput
                newRun.StaticHash <- oldRun.StaticHash
                WorkflowPayloads.syncRunPayloadBaseline oldRun newRun
                keepDataMapStaticHash oldRun.Datamap newRun.Datamap
                oldArc.SetRun(newRun.Identifier, newRun)
                Ok oldArc
            | None ->
                oldArc.AddRun(newRun)
                Ok oldArc
        | ArcFiles.Template _ -> Error(exn "Saving of template files is not supported.")

let arcitisalogfn id fmt =
    Printf.kprintf (fun s -> Browser.Dom.console.log ("[ARCitISA-" + string id + "] " + s)) fmt

let arcitisafailfn id fmt =
    Printf.kprintf (fun s -> failwith ("[ARCitISA-" + string id + "] " + s)) fmt

let sendArcHasUnsavedChangesUpdate (hasUnsavedChanges: bool) (window: BrowserWindow) =
    WindowSend.send<Arcitisa.Electron.Shared.IPCTypes.MainToRendererIpc.IHasUnsavedArcChangesRendererApi>
        window
        (fun api -> api.arcUnsavedChangesUpdate hasUnsavedChanges)
