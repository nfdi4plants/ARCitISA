module Arcitisa.Electron.Shared.FileIOHelper

open System
open System.Collections.Generic
open ARCtrl
open Arcitisa.Components.Shared
open Arcitisa.Electron.Shared.FileIOTypes

let getNonEmptyPathParts (path: string) =
    PathHelpers.normalizePath path
    |> fun p -> p.Split('/', StringSplitOptions.RemoveEmptyEntries)

let getPathDepth (path: string) =
    path |> getNonEmptyPathParts |> Array.length

let isLegacyDataMapPath (path: string) =
    getNonEmptyPathParts path
    |> Array.tryLast
    |> Option.exists (fun fileName ->
        String.Equals(fileName, ArcEntityPathRules.legacyDataMapFileName, StringComparison.OrdinalIgnoreCase)
    )

// Office writes "~$name.xlsx" lock files, some tools prefix them with a dot, and LibreOffice writes ".~lock.name#".
let private officeLockFilePattern = """(^|/)(\.?~\$[^/]*\.[^/]+|\.~lock\.[^/]+#)$"""
let private lfsBackupPattern = """\.vcs-lfs-backup-[0-9a-fA-F]{32}$"""

/// Name prefix of the temporary file a text save writes next to its target before it renames it into place.
let textSaveTempPrefix = ".arcitisa-save-"

/// Matches the name or the ARC-relative path of a save temporary file.
let textSaveTempPattern = """(^|/)\.arcitisa-save-[0-9a-fA-F]{32}\.tmp$"""

/// True for entries that are not part of the ARC inventory. Git metadata (a `.git` directory or a `.git`
/// gitlink file, anywhere on the path) counts for files and folders. Lock files of Office and LibreOffice count
/// as files only, and so do LFS backups, the temporary files of a text save and the legacy `isa_datamap` file, so a folder with such a name stays in
/// the inventory. The tree scan and the note search pass the real entry kind. Chokidar often asks the file watcher
/// before it has stat data, so the watcher always passes false and gives a path the same answer with or without
/// stats (`FileWatcherConfig.isFileWatcherPathIgnored`). `relativePath` is relative to the ARC root.
let isIgnoredInventoryEntry (name: string) (relativePath: string) (isDirectory: bool) =
    let normalizedPath = PathHelpers.normalizeSeparators relativePath

    String.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)
    || getNonEmptyPathParts normalizedPath
       |> Array.exists (fun segment -> String.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase))
    || (not isDirectory
        && (System.Text.RegularExpressions.Regex.IsMatch(normalizedPath, lfsBackupPattern)
            || System.Text.RegularExpressions.Regex.IsMatch(normalizedPath, officeLockFilePattern)
            || System.Text.RegularExpressions.Regex.IsMatch(normalizedPath, textSaveTempPattern)
            || isLegacyDataMapPath normalizedPath))

let isRootFolderPath (rootFolderName: string) (candidateRelativePath: string) =
    match getNonEmptyPathParts candidateRelativePath with
    | [| candidateRoot |] -> PathHelpers.pathsEqualCaseSensitive rootFolderName candidateRoot
    | _ -> false

let isRootFolderForTargetPath
    (createTargetPath: 'Target -> string option)
    (target: 'Target)
    (candidateRelativePath: string)
    =
    match
        createTargetPath target |> Option.bind (getNonEmptyPathParts >> Array.tryHead),
        getNonEmptyPathParts candidateRelativePath
    with
    | Some targetRoot, [| candidateRoot |] -> PathHelpers.pathsEqualCaseSensitive targetRoot candidateRoot
    | _ -> false

let private tryGetRepoRelativePathCore (repoRoot: string) (absolutePath: string) (allowRoot: bool) =
    let normalizedRoot = PathHelpers.normalizePath repoRoot
    let normalizedAbsolutePath = PathHelpers.normalizePath absolutePath

    if
        String.IsNullOrWhiteSpace normalizedRoot
        || String.IsNullOrWhiteSpace normalizedAbsolutePath
    then
        None
    elif PathHelpers.pathsEqualCaseSensitive normalizedAbsolutePath normalizedRoot then
        if allowRoot then Some "" else None
    elif PathHelpers.isSameOrDescendantPath normalizedAbsolutePath normalizedRoot then
        let prefix = normalizedRoot + "/"

        if normalizedAbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) then
            let relativePath = normalizedAbsolutePath.Substring(prefix.Length)

            if
                String.IsNullOrWhiteSpace relativePath
                || PathHelpers.containsPathTraversalSegments relativePath
            then
                None
            else
                Some relativePath
        else
            None
    else
        None

/// Tries to convert an absolute repository path to a repository-relative path.
/// Returns None for the repository root and unsafe traversal-like paths.
let tryGetRepoRelativePath (repoRoot: string) (absolutePath: string) =
    tryGetRepoRelativePathCore repoRoot absolutePath false

/// Tries to convert an absolute repository path to a repository-relative path.
/// Returns Some "" for the repository root and None for unsafe traversal-like paths.
let tryGetRepoRelativePathOrRoot (repoRoot: string) (absolutePath: string) =
    tryGetRepoRelativePathCore repoRoot absolutePath true

let tryGetPathSegmentAfterFolder (folderName: string) (path: string) =
    let segments = getNonEmptyPathParts path

    match
        segments
        |> Array.tryFindIndex (fun segment -> String.Equals(segment, folderName, StringComparison.OrdinalIgnoreCase))
    with
    | Some index when index + 1 < segments.Length ->
        let name = segments.[index + 1].Trim()

        if String.IsNullOrWhiteSpace name then None else Some name
    | _ -> None

let resolveArcPreviewPath (path: string) =
    Arcitisa.Components.Shared.PathHelpers.resolveArcViewPath path

let private tryGetExistingArcEntityTargetMatch
    (targetSources: seq<string * string * (string -> 'Target)>)
    (path: string)
    =
    match getNonEmptyPathParts path with
    | [| folderName; name; fileName |] when PathHelpers.isSafePathSegment name ->
        let targetName = name.Trim()

        targetSources
        |> Seq.indexed
        |> Seq.tryPick (fun (sortOrder, (targetFolderName, targetFileName, createTarget)) ->
            if
                PathHelpers.pathsEqualCaseInsensitive folderName targetFolderName
                && PathHelpers.pathsEqualCaseInsensitive fileName targetFileName
            then
                Some(createTarget targetName, targetName, sortOrder)
            else
                None
        )
    | _ -> None

let tryGetExistingArcEntityTargetRef (targetSources: seq<string * string * (string -> 'Target)>) (path: string) =
    tryGetExistingArcEntityTargetMatch targetSources path
    |> Option.map (fun (target, _, _) -> target)

let createAvailableArcEntityTargets
    (targetSources: seq<string * string * (string -> 'Target)>)
    (fileEntries: seq<FileEntry>)
    =
    fileEntries
    |> Seq.choose (fun entry ->
        if entry.isDirectory then
            None
        else
            tryGetExistingArcEntityTargetMatch targetSources entry.path
    )
    |> Seq.distinctBy (fun (target, _, _) -> target)
    |> Seq.sortBy (fun (_, name, sortOrder) -> sortOrder, name.ToLowerInvariant())
    |> Seq.map (fun (target, _, _) -> target)
    |> ResizeArray

let combineMany = ARCtrl.ArcPathHelper.combineMany

let tryGetArcFilePath (arcRootPath: ArcRootPath) (arcFile: ArcFiles) =
    let arcRootPath = defaultArg arcRootPath ""
    let root = PathHelpers.normalizePath arcRootPath

    arcFile.TryGetRelativePath() |> Option.map (fun p -> combineMany [| root; p |])


[<RequireQualifiedAccess>]
module FileContentType =

    open ARCtrl.Contract

    /// This function checks if the given file content type is one of the plain text variants.
    let isPlainTextVariant (fileType: FileContentType) =
        match fileType with
        | FileContentType.JSON
        | FileContentType.YAML
        | FileContentType.CWL
        | FileContentType.PlainText
        | FileContentType.Markdown -> true
        | _ -> false

    /// This function checks if the given file content type is one of the ISA file variants.
    let isISAFileVariant (fileType: FileContentType) =
        match fileType with
        | FileContentType.ISA_Investigation
        | FileContentType.ISA_Study
        | FileContentType.ISA_Assay
        | FileContentType.ISA_Run
        | FileContentType.ISA_Workflow
        | FileContentType.ISA_Datamap -> true
        | _ -> false

    /// Maps custom file content types to ARCtrl DTOType when a direct ARC contract counterpart exists.
    let tryToArcContractDTOType (fileType: FileContentType) : DTOType option =
        match fileType with
        | FileContentType.JSON -> Some DTOType.JSON
        | FileContentType.YAML -> Some DTOType.YAML
        | FileContentType.CWL -> Some DTOType.CWL
        | FileContentType.PlainText -> Some DTOType.PlainText
        | FileContentType.ISA_Investigation -> Some DTOType.ISA_Investigation
        | FileContentType.ISA_Study -> Some DTOType.ISA_Study
        | FileContentType.ISA_Assay -> Some DTOType.ISA_Assay
        | FileContentType.ISA_Run -> Some DTOType.ISA_Run
        | FileContentType.ISA_Workflow -> Some DTOType.ISA_Workflow
        | FileContentType.ISA_Datamap -> Some DTOType.ISA_Datamap
        | FileContentType.CLI -> Some DTOType.CLI
        | FileContentType.Markdown -> None
        | FileContentType.PDF -> None
        | FileContentType.PNG -> None
        | FileContentType.JPG -> None
        | FileContentType.SVG -> None
        | FileContentType.GIF -> None
        | FileContentType.Html -> None
        | FileContentType.NoPreview -> None

    /// Maps ARCtrl DTOType values to custom file content types.
    let ofArcContractDTOType (dtoType: DTOType) : FileContentType =
        match dtoType with
        | DTOType.JSON -> FileContentType.JSON
        | DTOType.YAML -> FileContentType.YAML
        | DTOType.CWL -> FileContentType.CWL
        | DTOType.PlainText -> FileContentType.PlainText
        | DTOType.ISA_Investigation -> FileContentType.ISA_Investigation
        | DTOType.ISA_Study -> FileContentType.ISA_Study
        | DTOType.ISA_Assay -> FileContentType.ISA_Assay
        | DTOType.ISA_Run -> FileContentType.ISA_Run
        | DTOType.ISA_Workflow -> FileContentType.ISA_Workflow
        | DTOType.ISA_Datamap -> FileContentType.ISA_Datamap
        | DTOType.CLI -> FileContentType.CLI
        | _ -> FileContentType.PlainText

    /// Active pattern for matching all plain text variants.
    let (|FileContentTypeIsPlainTextVariant|_|) (fileType: FileContentType) =
        if isPlainTextVariant fileType then Some() else None

    /// Active pattern for matching all ISA file variants.
    let (|FileContentTypeIsISAFileVariant|_|) (fileType: FileContentType) =
        if isISAFileVariant fileType then Some() else None

[<RequireQualifiedAccess>]
module FileContentDTO =

    open ARCtrl.Helper
    open ARCtrl.Contract
    open ARCtrl.ArcPathHelper
    open ARC

    let DEFAULT_JSON_EXPORT_FORMAT = JsonExportFormat.ARCtrl

    let create fileType content path : FileContentDTO = {|
        fileType = fileType
        content = content
        path = path
        noPreview = None
    |}

    /// Describes a file that is shown without content, with its size in bytes and the reason.
    let createNoPreview (path: string) (sizeBytes: float) (reason: NoPreviewReason) : FileContentDTO = {|
        fileType = FileContentType.NoPreview
        content = ""
        path = path
        noPreview =
            Some {|
                sizeBytes = sizeBytes
                reason = reason
            |}
    |}

    let inferFileTypeFromPath (path: string) : FileContentType =
        let normalizedPath = PathHelpers.normalizePath path

        let ending =
            let lastDotIndex = normalizedPath.LastIndexOf('.')

            if lastDotIndex >= 0 && lastDotIndex < normalizedPath.Length - 1 then
                Some(normalizedPath.Substring(lastDotIndex + 1).ToLowerInvariant())
            else
                None

        match ending with
        | None -> FileContentType.Markdown
        | Some "md" -> FileContentType.Markdown
        | Some "pdf" -> FileContentType.PDF
        | Some "html" -> FileContentType.Html
        | Some "svg" -> FileContentType.SVG
        | Some "png" -> FileContentType.PNG
        | Some "jpg" -> FileContentType.JPG
        | Some "jpeg" -> FileContentType.JPG
        | Some "gif" -> FileContentType.GIF
        | _ -> FileContentType.PlainText

    let normalizeArcFileRequestPath (request: FileContentDTO) : FileContentDTO =
        let normalizedPath = PathHelpers.normalizePath request.path

        if normalizedPath = request.path then
            request
        else
            {| request with path = normalizedPath |}

    let toArcFile (dto: FileContentDTO) : ArcFiles option =

        let exportFormat = JsonExportFormat.ARCtrl

        let afd =
            match FileContentType.tryToArcContractDTOType dto.fileType with
            | Some DTOType.ISA_Investigation -> Some ArcFilesDiscriminate.Investigation
            | Some DTOType.ISA_Study -> Some ArcFilesDiscriminate.Study
            | Some DTOType.ISA_Assay -> Some ArcFilesDiscriminate.Assay
            | Some DTOType.ISA_Run -> Some ArcFilesDiscriminate.Run
            | Some DTOType.ISA_Workflow -> Some ArcFilesDiscriminate.Workflow
            | Some DTOType.ISA_Datamap -> Some ArcFilesDiscriminate.DataMap
            | _ -> None

        match afd with
        | Some afd ->
            match Json.Generic.readFromJsonMap.TryGetValue((afd, exportFormat)) with
            | true, fn ->
                match fn dto.content with
                | ArcFiles.DataMap(None, dm) ->
                    let dmpi = DatamapParentInfo.tryFromPath dto.path
                    ArcFiles.DataMap(dmpi, dm)
                | anyElse -> anyElse
                |> Some
            | _ -> None
        | None -> None

    let fromArcFile (arcFile: ArcFiles) : FileContentDTO option =
        let exportFormat = JsonExportFormat.ARCtrl

        let dtoTypeOpt =
            match arcFile with
            | ArcFiles.Investigation _ ->
                Some {|
                    fileType = FileContentType.ISA_Investigation
                    path = ARCtrl.ArcPathHelper.InvestigationFileName
                |}
            | ArcFiles.Study(s, _) ->
                Some {|
                    fileType = FileContentType.ISA_Study
                    path = ARCtrl.Helper.Identifier.Study.fileNameFromIdentifier s.Identifier
                |}
            | ArcFiles.Assay(a) ->
                Some {|
                    fileType = FileContentType.ISA_Assay
                    path = ARCtrl.Helper.Identifier.Assay.fileNameFromIdentifier a.Identifier
                |}
            | ArcFiles.Run r ->
                Some {|
                    fileType = FileContentType.ISA_Run
                    path = ARCtrl.Helper.Identifier.Run.fileNameFromIdentifier r.Identifier
                |}
            | ArcFiles.Workflow w ->
                Some {|
                    fileType = FileContentType.ISA_Workflow
                    path = ARCtrl.Helper.Identifier.Workflow.fileNameFromIdentifier w.Identifier
                |}
            | ArcFiles.DataMap(Some dmpi, dm) ->
                Some {|
                    fileType = FileContentType.ISA_Datamap
                    path = DatamapParentInfo.toPath dmpi
                |}
            | _ -> None

        match dtoTypeOpt with
        | Some dtoType ->
            let _, json = Json.Export.parseToJsonString (arcFile, exportFormat)
            create dtoType.fileType json dtoType.path |> Some
        | None -> None

    let fromArcByPath (path: string) (arc: ARC) =
        let normalizedPath = PathHelpers.normalizePath path

        arc.TryArcFileByPath(normalizedPath)
        |> Option.bind fromArcFile
        |> Option.map (fun dto -> {| dto with path = normalizedPath |})
