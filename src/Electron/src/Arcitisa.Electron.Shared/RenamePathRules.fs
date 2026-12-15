module Arcitisa.Electron.Shared.RenamePathRules

open System
open Arcitisa.Components.Shared

let private normalizeRelativePath (path: string) =
    path |> PathHelpers.normalizeCanonicalRelativePath

let private windowsForbiddenChars = [| '<'; '>'; ':'; '"'; '|'; '?'; '*' |]

let private windowsReservedDeviceNames =
    set [
        "CON"
        "PRN"
        "AUX"
        "NUL"
        "CONIN$"
        "CONOUT$"
        for i in 1..9 do
            $"COM{i}"
            $"LPT{i}"
        for c in [ '\u00B9'; '\u00B2'; '\u00B3' ] do
            $"COM{c}"
            $"LPT{c}"
    ]

/// Rejects names Windows or git for Windows cannot check out. A device name such as AUX is reserved with any extension, so the check uses the part before the first dot.
let validateRenameName (newName: string) =
    let normalizedNewName = newName.Trim()

    if String.IsNullOrWhiteSpace normalizedNewName then
        Error "A name is required."
    elif normalizedNewName = "." || normalizedNewName = ".." then
        Error "The name must not be '.' or '..'."
    elif
        normalizedNewName.Contains("/")
        || normalizedNewName.Contains("\\")
        || normalizedNewName.Contains("\u0000")
    then
        Error "The name must not contain path separators or null characters."
    elif
        normalizedNewName.IndexOfAny windowsForbiddenChars >= 0
        || normalizedNewName |> Seq.exists (fun c -> int c >= 1 && int c <= 31)
    then
        Error "The name must not contain < > : \" | ? * or control characters, because Windows does not allow them."
    elif normalizedNewName.EndsWith "." then
        Error "The name must not end with a dot, because Windows does not allow it."
    else
        let baseName =
            match normalizedNewName.IndexOf '.' with
            | -1 -> normalizedNewName
            | index -> normalizedNewName.Substring(0, index)
            |> fun name -> name.TrimEnd(' ')

        if windowsReservedDeviceNames.Contains(baseName.ToUpperInvariant()) then
            Error
                $"The name must not be '{baseName}' or start with '{baseName}.', because Windows reserves it for a device."
        else
            Ok normalizedNewName

/// Checks the name of a new file or folder, which may put it in folders below the chosen one, such as
/// "docs/guide.md". Each part between the / follows validateRenameName. The result joins the trimmed parts with /.
let validateNewItemPath (path: string) : Result<string, string> =
    let trimmed = path.Trim()

    if String.IsNullOrWhiteSpace trimmed then
        Error "A name is required."
    elif trimmed.Contains "\\" then
        Error "Use / to separate folders."
    elif trimmed.StartsWith "/" then
        Error "Start with a folder or file name, not with /."
    elif trimmed.EndsWith "/" then
        Error "End with a file or folder name, not with /."
    else
        let parts = trimmed.Split('/') |> Array.map _.Trim()

        if parts |> Array.exists String.IsNullOrEmpty then
            Error "A folder name is missing between two /."
        else
            let failure =
                parts
                |> Array.tryPick (fun part ->
                    match validateRenameName part with
                    | Error message when parts.Length > 1 -> Some $"'{part}': {message}"
                    | Error message -> Some message
                    | Ok _ -> None
                )

            match failure with
            | Some message -> Error message
            | None -> Ok(String.Join("/", parts))

let arcIdentifierError =
    "Identifier is required and may only contain letters, digits, spaces, underscores, or dashes."

/// Creation and entity renaming use the same identifier and filesystem restrictions.
let validateArcIdentifier (identifier: string) =
    if
        String.IsNullOrWhiteSpace identifier
        || not (ARCtrl.Helper.Identifier.tryCheckValidCharacters identifier)
    then
        Error arcIdentifierError
    else
        validateRenameName identifier

/// Files directly inside a collection folder are ordinary files, even though their path has the shape of an entity.
let validateItemRenameName (isFile: bool) (sourcePath: string) (newName: string) =
    match ArcEntityPathRules.classifyRenameTarget sourcePath with
    | ArcEntityPathRules.RenamePathClassification.EntityFolderTarget _ when not isFile -> validateArcIdentifier newName
    | _ -> validateRenameName newName

let buildRenamedSiblingPath (sourcePath: string) (newName: string) =
    let normalizedSourcePath = normalizeRelativePath sourcePath
    let normalizedNewName = newName.Trim()

    match PathHelpers.tryGetParentPath normalizedSourcePath with
    | Some parentPath when String.IsNullOrWhiteSpace parentPath |> not -> $"{parentPath}/{normalizedNewName}"
    | _ -> normalizedNewName

let tryBuildRenameTargetPath (sourcePath: string) (newName: string) =
    let normalizedSourcePath = normalizeRelativePath sourcePath

    if String.IsNullOrWhiteSpace normalizedSourcePath then
        Error "Rename source path is required."
    else
        match validateRenameName newName with
        | Error validationError -> Error validationError
        | Ok normalizedNewName ->
            let targetPath = buildRenamedSiblingPath normalizedSourcePath normalizedNewName

            if PathHelpers.pathsEqualCaseInsensitive normalizedSourcePath targetPath then
                Error "Rename target is identical to the current path."
            else
                Ok targetPath

let private addZoneFileNameError =
    "Files directly inside an ARC collection folder need a file extension (for example 'notes.md'), so they cannot be mistaken for an ARC entity."

let private validateNewItemName (targetPath: string) =
    if ArcEntityPathRules.isNewGenericFileSystemNameAllowed targetPath |> not then
        Error addZoneFileNameError
    else
        Ok targetPath

let tryBuildGenericFileSystemChildPath (isFile: bool) (parentPath: string) (name: string) =
    let normalizedParentPath = normalizeRelativePath parentPath

    let parentIsAllowed =
        String.IsNullOrWhiteSpace normalizedParentPath
        || ArcEntityPathRules.isGenericFileSystemCreateParentAllowed isFile normalizedParentPath

    if parentIsAllowed |> not then
        Error "Generic file and folder creation is only allowed inside safe ARC directories."
    else
        match validateRenameName name with
        | Error validationError -> Error validationError
        | Ok normalizedName ->
            let targetPath =
                if String.IsNullOrWhiteSpace normalizedParentPath then
                    normalizedName
                else
                    $"{normalizedParentPath}/{normalizedName}"

            match ArcEntityPathRules.describeBlockedGenericCreateTarget isFile targetPath with
            | Some reason -> Error reason
            | None -> validateNewItemName targetPath

/// `isFile` tells whether the source is a file or a folder. `isAddZoneRootFile` marks a file directly inside an add zone (for example `studies/notes.md` or
/// `studies/.DS_Store`). Pass `false` for every other source.
let tryBuildGenericFileSystemRenameTargetPath
    (isFile: bool)
    (isAddZoneRootFile: bool)
    (sourcePath: string)
    (newName: string)
    =
    let normalizedSourcePath = normalizeRelativePath sourcePath

    let isTargetAllowed =
        if isAddZoneRootFile then
            ArcEntityPathRules.isGenericFileSystemFileTargetAllowed
        else
            ArcEntityPathRules.isGenericFileSystemTargetAllowed

    if isTargetAllowed normalizedSourcePath |> not then
        Error "Generic file and folder rename is only allowed for safe non-canonical paths inside the ARC."
    else
        match tryBuildRenameTargetPath normalizedSourcePath newName with
        | Error validationError -> Error validationError
        | Ok targetPath ->
            if isTargetAllowed targetPath |> not then
                match ArcEntityPathRules.describeBlockedGenericCreateTarget isFile targetPath with
                | Some reason -> Error reason
                | None ->
                    // Creating a protected name such as README.md is allowed, renaming to it is not.
                    let name = PathHelpers.getFileName targetPath

                    Error $"ARCitISA protects the name '{name}', so it could not be renamed afterwards."
            else
                validateNewItemName targetPath
