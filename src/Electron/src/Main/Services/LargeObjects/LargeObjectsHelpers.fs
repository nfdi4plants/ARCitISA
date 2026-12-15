/// A pure helper of the large objects service.
module Main.Services.LargeObjects.LargeObjectsHelpers

/// Whether the file on disk disagrees with the indexed state of its large object. Git LFS lists an object as checked
/// out only when the file has the object size. A materialized entry whose file has another size is stale, and so is
/// a pointer entry whose file has the object size. A pointer entry with any other size stays as it is, because a
/// locally modified file keeps that state however often the index is rebuilt. A checkout or pull made outside the
/// app changes the working files and nothing in the Git metadata that the focus check reads, so this size
/// comparison is the signal for it.
let lfsContentMismatch (isMaterialized: bool) (indexedSize: float option) (fileSize: float) : bool =
    indexedSize
    |> Option.exists (fun expected ->
        if isMaterialized then
            fileSize <> expected
        else
            fileSize = expected
    )
