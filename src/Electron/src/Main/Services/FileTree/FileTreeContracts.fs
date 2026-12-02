/// What the file tree service needs from the vault around it.
module Main.Services.FileTree.FileTreeContracts

open Fable.Core
open Arcitisa.Electron.Shared.IPCTypes

/// The vault state the service reads. Every getter returns the current value, so the service never holds a stale one.
type FileTreeContext = {
    GetPath: unit -> string option
    GetCaseInsensitive: unit -> bool
    GetRootToken: unit -> int
    IsInitializingArc: unit -> bool
    /// False while a root rename or a close is under way, or when the window is gone.
    LifecycleAllowsDirectoryLoad: unit -> bool
    /// The vault lifecycle check that the revalidation of loaded directories shares with the large objects.
    CanRevalidateFileTree: unit -> bool
    CheckLfsContentOf: string[] -> JS.Promise<unit>
    GetFileWatcherStateDto: unit -> FileWatcherStateDto
    PublishDirectoryUpdate: FileTreeDirectoryUpdateDto -> unit
    PublishFileContentChanged:
        {|
            path: string
            sizeBytes: float
            mtimeMs: float
        |}
            -> unit
    Log: string -> unit
}
