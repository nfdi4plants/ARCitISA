/// Renames the folder of the open ARC on disk. It checks the new name first and retries the rename while another
/// process briefly holds the folder.
module Main.Services.FileSystem.ArcRootRename

open System
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.RenamePathRules
open Fable.Core
open Main.Bindings

type OpenArcRootRenamePlan = {
    SourcePath: string
    TargetPath: string
    NewName: string
}

let private resolveAbsolutePath (pathValue: string) =
    Path.resolve [| pathValue |] |> PathHelpers.normalizePath

/// Delays of the ARC root folder rename, passed to FileSystemIO.renameWithRetriesAsync. Windows holds folders longer
/// (for example while an antivirus scan reads them), so it waits up to 4 s between attempts and 7.4 s in total.
let renameRetryDelaysMs (platform: string) : int[] =
    if String.Equals(platform, "win32", StringComparison.OrdinalIgnoreCase) then
        [| 0; 100; 300; 1000; 2000; 4000 |]
    else
        // A copy, so a caller that changes the returned array cannot change FileSystemIO.defaultRetryDelaysMs.
        Array.copy FileSystemIO.defaultRetryDelaysMs

/// Maps a failed rename to an exception with a readable message that includes the error code.
/// The message of a raw Node error does not survive the IPC bridge, so the result is always a plain exn.
let mapArcRootRenameDiskError (sourcePath: string) (targetPath: string) (renameError: exn) =
    match Filesystem.tryGetNodeErrorCode renameError with
    | Some code when code = "EPERM" || code = "EACCES" || code = "EBUSY" ->
        exn
            $"Cannot rename '{sourcePath}' to '{targetPath}'. The folder is in use or access is denied ({code}). Close apps that may be using these paths, such as a file explorer window or a terminal inside the ARC, and try again."
    | Some code when code = "ENOTEMPTY" || code = "EEXIST" ->
        exn $"Cannot rename '{sourcePath}' to '{targetPath}' because the destination already exists ({code})."
    | Some "ENOENT" -> exn $"Cannot rename '{sourcePath}' because the source path no longer exists on disk (ENOENT)."
    | code ->
        let codeText = code |> Option.defaultValue "no error code"
        exn $"Cannot rename '{sourcePath}' to '{targetPath}': {renameError.Message} ({codeText})."

let tryBuildOpenArcRootRenamePlan arcPath newName : Result<OpenArcRootRenamePlan, exn> =
    let candidateName = newName |> Option.ofObj |> Option.defaultValue String.Empty

    match validateRenameName candidateName with
    | Error validationError -> Error(exn validationError)
    | Ok normalizedName ->
        if
            Path.isAbsolute normalizedName
            || PathHelpers.containsPathTraversalSegments normalizedName
        then
            Error(exn "ARC folder name must be a single folder name without path separators or traversal segments.")
        else
            let sourcePath = resolveAbsolutePath arcPath
            let parentPath = Path.dirname sourcePath

            let targetPath =
                Path.resolve [| parentPath; normalizedName |] |> PathHelpers.normalizePath

            if
                String.Equals(
                    PathHelpers.normalizePathForFsComparison sourcePath,
                    PathHelpers.normalizePathForFsComparison targetPath,
                    StringComparison.Ordinal
                )
            then
                Error(exn "New ARC folder name must be different from the current folder name.")
            else
                Ok {
                    SourcePath = sourcePath
                    TargetPath = targetPath
                    NewName = normalizedName
                }

let renameOpenArcRootDirectoryOnDisk arcPath newName : JS.Promise<Result<string, exn>> = promise {
    match tryBuildOpenArcRootRenamePlan arcPath newName with
    | Error validationError -> return Error validationError
    | Ok plan ->
        let! sourceExists = ARCtrl.FileSystemHelper.directoryExistsAsync plan.SourcePath

        if not sourceExists then
            return Error(exn $"Cannot rename '{plan.SourcePath}' because the source path no longer exists on disk.")
        else
            let! targetExists = FileSystemIO.pathExistsAsync plan.TargetPath

            if targetExists then
                return
                    Error(
                        exn
                            $"Cannot rename '{plan.SourcePath}' to '{plan.TargetPath}' because the destination already exists."
                    )
            else
                let! renameResult =
                    FileSystemIO.renameWithRetriesAsync
                        (renameRetryDelaysMs (Main.Bindings.Node.processPlatform ()))
                        plan.SourcePath
                        plan.TargetPath

                match renameResult with
                | Ok() -> return Ok plan.TargetPath
                | Error renameError ->
                    return Error(mapArcRootRenameDiskError plan.SourcePath plan.TargetPath renameError)
}
