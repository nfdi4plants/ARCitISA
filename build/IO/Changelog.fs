/// By @MangelMaxime: https://github.com/easybuild-org/EasyBuild.PackageReleaseNotes.Tasks/blob/main/src/LastVersionFinder.fs
module Changelog

open System
open System.IO
open System.Text.RegularExpressions
open Semver
open FsToolkit.ErrorHandling
open System.Text.Json

type Version = {
    Version: SemVersion
    Date: DateTime option
    Body: string
} with

    static member Zero = {
        Version = SemVersion(0, 0, 0)
        Date = None
        Body = ""
    }

type private VersionLineData = { Version: string; Date: string option }

let private tryCheckVersionLine (line: string) =
    let m =
        Regex.Match(
            line,
            "^##\\s+\\[?v?(?<version>[^\\]\\s]+)\\]?(\\s-\\s(?<date>\\d{4}-\\d{2}-\\d{2}))?$",
            RegexOptions.Multiline
        )

    // I don't know why, but empty lines are matched
    if m.Success then
        let version = m.Groups.["version"].Value
        // Skip Unreleased versions for KeepAChangelog format
        if version = "Unreleased" then
            None
        else
            let date =
                if m.Groups.["date"].Success then
                    Some m.Groups.["date"].Value
                else
                    None

            { Version = version; Date = date } |> Some
    else
        None

type Errors =
    | NoVersionFound
    | InvalidVersionFormat of line: string
    | InvalidDate of string

    member this.ToText() =
        match this with
        | NoVersionFound -> "No version found"
        | InvalidVersionFormat version -> $"Invalid version format: %s{version}"
        | InvalidDate date -> $"Invalid date format: %s{date}"

let tryFindLastVersion (content: string) =
    let lines = content.Replace("\r\n", "\n").Split('\n') |> Seq.toList

    let rec apply (lines: string list) =
        match lines with
        | [] -> Error NoVersionFound
        | line :: rest ->
            match tryCheckVersionLine line with
            | Some data -> result {
                let! version =
                    match SemVersion.TryParse(data.Version, SemVersionStyles.Strict) with
                    | true, version -> Ok version
                    | false, _ -> Error(InvalidVersionFormat data.Version)

                let! date =
                    match data.Date with
                    | Some date ->
                        match DateTime.TryParse(date) with
                        | true, date -> Ok(Some date)
                        | false, _ -> Error(InvalidDate date)
                    | None -> Ok None

                let body =
                    rest
                    |> List.takeWhile (fun line ->
                        match tryCheckVersionLine line with
                        | Some _ -> false
                        | None -> true
                    )
                    // Remove leading and trailing empty lines (not pretty but it works)
                    |> List.skipWhile (fun line -> line.Trim() = "")
                    |> List.rev
                    |> List.skipWhile (fun line -> line.Trim() = "")
                    |> List.rev
                    |> String.concat "\n"

                return {
                    Version = version
                    Date = date
                    Body = body
                }
              }
            | None -> apply rest

    apply lines

let private trimBlankLines (lines: string list) =
    lines
    |> List.skipWhile String.IsNullOrWhiteSpace
    |> List.rev
    |> List.skipWhile String.IsNullOrWhiteSpace
    |> List.rev

/// Every version heading with the lines below it, in file order.
/// Headings that are not valid semver are left out, since no release can refer to them.
let private versionSections (content: string) =
    let isVersionLine line = (tryCheckVersionLine line).IsSome

    let rec collect sections (lines: string list) =
        match lines with
        | [] -> List.rev sections
        | line :: rest when isVersionLine line ->
            let body = rest |> List.takeWhile (isVersionLine >> not)
            let version = (tryCheckVersionLine line).Value.Version

            let sections =
                match SemVersion.TryParse(version, SemVersionStyles.Strict) with
                | true, version -> (version, body) :: sections
                | false, _ -> sections

            collect sections (List.skip body.Length rest)
        | _ :: rest -> collect sections rest

    content.Replace("\r\n", "\n").Split('\n') |> Array.toList |> collect []

/// The change types in the order of the CHANGELOG.md header.
let private changeTypes = [
    "Added"
    "Changed"
    "Deprecated"
    "Removed"
    "Fixed"
    "Security"
]

let private tryChangeType (heading: string) =
    changeTypes
    |> List.tryFind (fun changeType -> Regex.IsMatch(heading, $@"\b{changeType}\b", RegexOptions.IgnoreCase))

/// Splits a version section into the text above its first "###" heading and its "###" groups.
let private splitGroups (body: string list) =
    let isGroupHeading (line: string) = line.StartsWith "### "

    let rec groups (lines: string list) =
        match lines with
        | heading :: rest ->
            let content = rest |> List.takeWhile (isGroupHeading >> not)

            (heading.Trim(), trimBlankLines content)
            :: groups (List.skip content.Length rest)
        | [] -> []

    let intro = body |> List.takeWhile (isGroupHeading >> not)
    trimBlankLines intro, groups (List.skip intro.Length body)

/// Joins several version sections into one: the intro texts first, then one group per change type,
/// so "Added" appears once and lists the entries of every section.
let private mergeSections (bodies: string list list) =
    let split = bodies |> List.map splitGroups
    let intros = split |> List.map fst |> List.filter (List.isEmpty >> not)

    let groups =
        split
        |> List.collect snd
        |> List.groupBy (fun (heading, _) -> tryChangeType heading |> Option.defaultValue heading)
        |> List.sortBy (fun (key, _) ->
            changeTypes
            |> List.tryFindIndex ((=) key)
            |> Option.defaultValue changeTypes.Length
        )
        |> List.choose (fun (_, entries) ->
            match entries |> List.collect snd with
            | [] -> None
            | content -> Some(fst entries.Head, content)
        )

    [
        for intro in intros do
            yield! intro
            yield ""
        for heading, content in groups do
            yield heading
            yield ""
            yield! content
            yield ""
    ]
    |> trimBlankLines
    |> String.concat "\n"

/// The changelog text of a release. A stable version also gets the entries of its prereleases,
/// so 3.4.0 lists what changed since 3.3.0 and not only what changed since its last release candidate.
let releaseNotes (content: string) (version: SemVersion) =
    let sections = versionSections content
    let own = sections |> List.filter (fun (v, _) -> v = version)

    let prereleases =
        if version.IsPrerelease then
            []
        else
            sections
            |> List.filter (fun (v, _) -> v.IsPrerelease && v.WithoutPrereleaseOrMetadata() = version)
            |> List.sortWith (fun (a, _) (b, _) -> SemVersion.ComparePrecedence(a, b))

    own @ prereleases |> List.map snd |> mergeSections

let getChangelogFile () : string =
    let changelogPath = Path.GetFullPath "CHANGELOG.md"

    if not (File.Exists changelogPath) then
        failwithf "CHANGELOG.md not found at %s" changelogPath
        exit 1

    System.IO.File.ReadAllText changelogPath

let getLatestVersion () =
    let changelogLines = getChangelogFile ()

    match tryFindLastVersion changelogLines with
    | Ok version ->
        printGreenfn "Latest version found: %O" version.Version
        version
    | Error err ->
        printRedfn "Error: %s" (err.ToText())
        exit 1
