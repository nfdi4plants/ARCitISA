[<AutoOpen>]
module Main.Services.FileWatcher.FileWatcherTypes

type ArcVaultFileSystemEvent = {
    EventName: string
    RelativePath: string
    AbsolutePath: string
}
