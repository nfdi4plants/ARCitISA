/// General file system helpers with no ARC knowledge. They check paths, create folders, map rename errors, and
/// retry renames and removals while another process briefly holds the path.
module Main.Services.FileSystem.FileSystemIO

open Fable.Core
open Main.Bindings.Filesystem

let tryResolveRealPathAsync (absolutePath: string) : JS.Promise<string> = promise {
    try
        return! realpathAsync absolutePath
    with _ ->
        return absolutePath
}

let pathExistsAsync (absolutePath: string) : JS.Promise<bool> = promise {
    let! fileExists = ARCtrl.FileSystemHelper.fileExistsAsync absolutePath

    if fileExists then
        return true
    else
        return! ARCtrl.FileSystemHelper.directoryExistsAsync absolutePath
}

/// True for ENOENT, and for ENOTDIR, which Node reports when a folder in the path, or the folder a readdir lists,
/// is now a file. The callers treat both as a path that is gone.
let isMissingPathError (error: exn) =
    match tryGetNodeErrorCode error with
    | Some "ENOENT"
    | Some "ENOTDIR" -> true
    | _ -> false

/// Ok with the path when it is an existing folder. A file or a missing path gives Error with errorMessage.
let requireDirectoryAsync (absolutePath: string) (errorMessage: string) : JS.Promise<Result<string, exn>> = promise {
    let! isDirectory = ARCtrl.FileSystemHelper.directoryExistsAsync absolutePath

    if isDirectory then
        return Ok absolutePath
    else
        return Error(exn errorMessage)
}

/// Ok when neither a file nor a folder exists at the path, otherwise Error with errorMessage.
let requirePathAbsentAsync (absolutePath: string) (errorMessage: string) : JS.Promise<Result<unit, exn>> = promise {
    let! exists = pathExistsAsync absolutePath

    if exists then
        return Error(exn errorMessage)
    else
        return Ok()
}

let mkdirAsync (directoryPath: string) : JS.Promise<unit> =
    ARCtrl.FileSystemHelper.createDirectoryAsync directoryPath

/// Delays of removePathWithRetriesAsync and of the retried renames in ArcFileSystemHelper. The ARC root rename uses
/// them too, except on Windows. See retryWhileTransientAsync.
let defaultRetryDelaysMs = [| 0; 75; 200; 500 |]

// Windows file APIs can briefly report lock/contention errors while external processes still hold handles.
let private isTransientRenameErrorCode =
    function
    | Some "EPERM"
    | Some "EACCES"
    | Some "EBUSY" -> true
    | _ -> false

/// Runs the operation up to delaysMs.Length times and stops at the first success or at the first error whose code
/// isTransientErrorCode does not accept. Before attempt i > 0 it waits delaysMs.[i] ms. The first attempt runs at
/// once, so delaysMs.[0] is never read.
let internal retryWhileTransientAsync
    (delaysMs: int[])
    (isTransientErrorCode: string option -> bool)
    (operation: unit -> JS.Promise<unit>)
    : JS.Promise<Result<unit, exn>> =
    let rec attempt (attemptIndex: int) = promise {
        if attemptIndex > 0 then
            do! Promise.sleep delaysMs.[attemptIndex]

        try
            do! operation ()
            return Ok()
        with error ->
            if
                attemptIndex < delaysMs.Length - 1
                && isTransientErrorCode (tryGetNodeErrorCode error)
            then
                return! attempt (attemptIndex + 1)
            else
                return Error error
    }

    attempt 0

let renameWithRetriesAsync
    (delaysMs: int[])
    (sourceAbsolutePath: string)
    (targetAbsolutePath: string)
    : JS.Promise<Result<unit, exn>> =
    retryWhileTransientAsync
        delaysMs
        isTransientRenameErrorCode
        (fun () -> renameAsync sourceAbsolutePath targetAbsolutePath)

let removePathWithRetriesAsync
    (removePathAsync: string -> JS.Promise<unit>)
    (absolutePath: string)
    : JS.Promise<Result<unit, exn>> =
    // Recursive directory deletion can briefly report non-empty or locked paths while Git/file watchers finish writes.
    retryWhileTransientAsync
        defaultRetryDelaysMs
        (fun code -> code = Some "ENOTEMPTY" || isTransientRenameErrorCode code)
        (fun () -> removePathAsync absolutePath)

/// The checks before a rename and mapRenameDiskError report this text, so the user sees one message whichever of
/// them finds the destination taken.
let renameDestinationExistsMessage (sourcePath: string) (targetPath: string) =
    $"Cannot rename '{sourcePath}' to '{targetPath}' because the destination already exists."

let mapRenameDiskError (sourcePath: string) (targetPath: string) (renameError: exn) =
    match tryGetNodeErrorCode renameError with
    | Some "EPERM"
    | Some "EACCES" ->
        exn
            $"Cannot rename '{sourcePath}' to '{targetPath}'. Windows reported a permission or file-lock conflict. If the destination already exists, choose a different name and close apps that may be using these paths."
    | Some "ENOTEMPTY"
    | Some "EEXIST" -> exn (renameDestinationExistsMessage sourcePath targetPath)
    | Some "ENOENT" -> exn $"Cannot rename '{sourcePath}' because the source path no longer exists on disk."
    | _ -> renameError
