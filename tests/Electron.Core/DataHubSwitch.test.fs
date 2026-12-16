module ElectronCore.DataHubSwitchTests

open Fable.Core
open Main.Bindings.Path
open Main.VersionControl
open Main.VersionControl.WorkspaceSessionHost
open Arcitisa.Components.Api.GitLabApi
open Arcitisa.Components.Composite.Authentication.Types
open Arcitisa.Electron.Shared.VersionControlTypes
open VersionControlService.Abstractions
open Vitest
open ElectronCore.TestHelpers

let private account id name hub : AccountSummary = {
    User = {
        Id = id
        LocalArcitisaAccountId = name
        Username = name
        Name = name
        Email = $"{name}@example.org"
        CommitEmail = None
        AvatarUrl = ""
        TargetDataHub = hub
    }
    DateAdded = "2026-01-01"
    TokenStatus = TokenStatus.Ok
    TokenExpiresOn = None
}

let private source = account 1 "first" "https://source.example.org"
let private destination = account 2 "second" "https://target.example.org"
let private sourceUrl = source.User.TargetDataHub + "/first/arc.git"
let private webUrl = destination.User.TargetDataHub + "/team/other"
let private targetUrl = webUrl + ".git"

let private git root args = (execFile "git" args root).Trim()

let private failureOf result =
    match result with
    | Failed failure -> failure
    | _ -> failwith "Expected the switch to fail."

type private Fixture = {
    Root: string
    Repo: string
    Original: string
    Target: string
    Host: WorkspaceSessionHost
    Session: HostedSession
    Deps: DataHubSwitch.Dependencies
    Request: DataHubSwitchRequestDto
    Created: ResizeArray<string>
}

/// Git's local URL rewrites keep the real provider, including LFS, entirely offline.
/// Only project creation is simulated. The target check sees the two local URLs Git uses.
let private withRepos (body: Fixture -> JS.Promise<unit>) = promise {
    let! root = createTempDirectoryAsync "arcitisa-switch-"
    let path name = join [| root; name |]

    let original, target, repo, seed =
        path "source.git", path "target.git", path "arc", path "seed"

    let runtime =
        createRuntime root VersionControlService.LakeFs.LakeFsCredentials.unconfigured

    let host = WorkspaceSessionHost(runtime)

    try
        for folder in [ original; target ] do
            git root [| "init"; "--bare"; "--initial-branch=research"; folder |] |> ignore

        git root [| "init"; "--initial-branch=research"; seed |] |> ignore
        let commit args = git seed args |> ignore
        commit [| "config"; "user.name"; "Tester" |]
        commit [| "config"; "user.email"; "test@example.org" |]
        commit [| "lfs"; "install"; "--local" |]
        commit [| "lfs"; "track"; "*.bin" |]
        writeText (join [| seed; "previous.bin" |]) "older"
        commit [| "add"; "." |]
        commit [| "commit"; "-m"; "Add a large file" |]
        commit [| "rm"; "previous.bin" |]
        commit [| "commit"; "-m"; "Remove the file" |]
        commit [| "switch"; "-c"; "unrelated" |]
        writeText (join [| seed; "elsewhere.bin" |]) "another branch"
        commit [| "add"; "." |]

        commit [|
            "commit"
            "-m"
            "Include a second file on another branch"
        |]

        commit [| "remote"; "add"; "origin"; original |]
        commit [| "push"; "origin"; "research"; "unrelated" |]
        git root [| "clone"; original; repo |] |> ignore

        let fileUrl (p: string) =
            "file:///" + p.Replace("\\", "/").TrimStart('/')

        for url, local in [ sourceUrl, original; targetUrl, target ] do
            git repo [| "config"; $"url.{fileUrl local}.insteadOf"; url |] |> ignore

        git repo [| "remote"; "set-url"; "origin"; sourceUrl |] |> ignore
        git repo [| "config"; "push.followTags"; "false" |] |> ignore

        let created = ResizeArray<string>()

        let accounts = {
            ActiveAccount = Some source
            StoredAccounts = [| source; destination |]
        }

        let deps: DataHubSwitch.Dependencies = {
            Accounts = fun () -> accounts
            AccountWithToken =
                fun id ->
                    accounts.StoredAccounts
                    |> Array.tryFind (fun a -> a.User.LocalArcitisaAccountId = id)
                    |> Option.map (fun a -> a.User, id + "-token")
            CreateProject =
                fun hub token request -> async {
                    created.Add hub
                    Vitest.expect(token).toBe "second-token"
                    Vitest.expect(request.Name).toBe "other"
                    Vitest.expect(request.NamespaceId).toEqual (Some 42)
                    return Ok(targetUrl, webUrl)
                }
            VerifyTarget =
                fun root branch url context ->
                    let actual =
                        if url = sourceUrl then original
                        elif url = targetUrl then target
                        else failwith "Unexpected URL"

                    ProviderComposition.verifyDataHubTarget root branch (fileUrl actual) context
        }

        let! opened = host.OpenSession(repo, detached "open") |> Async.StartAsPromise
        let session = expectValue "open" opened
        let! preview = DataHubSwitch.preview deps session (detached "preview") |> Async.StartAsPromise

        let request = {
            OperationId = "switch"
            Preview = expectValue "preview" preview
            SourceAccountId = "first"
            DestinationAccountId = "second"
            ProjectName = "other"
            NamespaceId = Some 42
        }

        do!
            body {
                Root = root
                Repo = repo
                Original = original
                Target = target
                Host = host
                Session = session
                Deps = deps
                Request = request
                Created = created
            }

        do! host.CloseAll() |> Async.StartAsPromise
        do! removeDirectoryAsync root
    with error ->
        do! host.CloseAll() |> Async.StartAsPromise
        do! removeDirectoryAsync root
        return raise error
}

let private run fixture context =
    DataHubSwitch.run fixture.Deps fixture.Host fixture.Request fixture.Session context
    |> Async.StartAsPromise

let private origin fixture =
    git fixture.Repo [| "config"; "--get"; "remote.origin.url" |]

let private refs root =
    git root [|
        "for-each-ref"
        "--format=%(refname) %(objectname)"
        "refs/heads"
    |]

Vitest.describe (
    "DataHUB switch",
    fun () ->
        Vitest.test (
            "project creation reports the field that GitLab rejected and redacts credentials",
            fun () ->
                let failure =
                    classifyCreateProjectFailure
                        400
                        """{"message":{"visibility":["is restricted on https://user:secret@example.org"]}}"""
                    |> DataHubSwitch.projectCreationFailure

                Vitest.expect(failure.Category).toEqual Validation
                Vitest.expect(failure.Message).toContain "visibility is restricted"
                Vitest.expect(failure.Message).not.toContain "secret"
        )

        Vitest.test (
            "project creation reports the account limit and falls back when GitLab provides no explanation",
            fun () ->
                let forbidden body =
                    classifyCreateProjectFailure 403 body |> DataHubSwitch.projectCreationFailure

                let limited = forbidden """{"error":["Your project limit is 5 projects!"]}"""
                Vitest.expect(limited.Category).toEqual Authorization
                Vitest.expect(limited.Message).toContain "Your project limit is 5 projects!"

                let unknown = forbidden ""
                Vitest.expect(unknown.Code).toBe limited.Code
                Vitest.expect(System.String.IsNullOrWhiteSpace unknown.Message).toBe false
                Vitest.expect(unknown.Message).not.toEqual limited.Message
        )

        Vitest.test (
            "moves only the checked-out branch, including LFS files deleted from its tip",
            fun () ->
                withRepos (fun f -> promise {
                    let preview = f.Request.Preview
                    Vitest.expect(preview.BranchName).toBe "research"
                    Vitest.expect(preview.ProjectName).toBe "arc"
                    Vitest.expect(preview.SourceAccountIds).toEqual [| "first" |]
                    Vitest.expect(preview.MissingObjectCount).toBe 1
                    Vitest.expect(preview.MissingSizeBytes).toBe 5.
                    Vitest.expect(f.Created.Count).toBe 0
                    let previous = refs f.Original
                    let head = git f.Repo [| "rev-parse"; "HEAD" |]
                    let local args = git f.Repo args |> ignore
                    local [| "config"; "user.name"; "Tester" |]
                    local [| "config"; "user.email"; "test@example.org" |]
                    local [| "tag"; "-a"; "release"; "-m"; "Release" |]
                    local [| "branch"; "keep-local" |]
                    local [| "remote"; "add"; "backup"; f.Original |]
                    local [| "fetch"; "backup" |]
                    local [| "remote"; "set-head"; "origin"; "unrelated" |]
                    local [| "config"; "push.followTags"; "true" |]
                    let! wouldSendTags = run f (detached "follow-tags")
                    Vitest.expect((failureOf wouldSendTags).Code).toBe "datahub_follow_tags"
                    Vitest.expect(f.Created.Count).toBe 0
                    local [| "config"; "push.followTags"; "false" |]
                    f.Host.SetUploadRightAway(f.Repo, false) |> expectValue "set checkbox" |> ignore
                    let! switched = run f (detached "switch")
                    Vitest.expect(expectValue "switch" switched).toBe webUrl
                    Vitest.expect(f.Created.ToArray()).toEqual [| destination.User.TargetDataHub |]
                    Vitest.expect(origin f).toBe targetUrl
                    Vitest.expect(refs f.Original).toBe previous
                    Vitest.expect(refs f.Target).toBe $"refs/heads/research {head}"
                    Vitest.expect(git f.Target [| "tag"; "--list" |]).toBe ""
                    Vitest.expect(git f.Repo [| "tag"; "--list" |]).toBe "release"

                    Vitest.expect(git f.Repo [| "symbolic-ref"; "refs/remotes/origin/HEAD" |]).toBe
                        "refs/remotes/origin/research"

                    Vitest.expect(git f.Repo [| "branch"; "--show-current" |]).toBe "research"
                    let live = f.Host.TryGetSession(f.Repo).Value

                    let! listed =
                        ProviderComposition.callFunction
                            live.Provider.Functions.ListRefs
                            "listing branches"
                            (fun list -> list live.Repository (detached "refs"))
                        |> Async.StartAsPromise

                    let names = expectValue "list branches" listed |> Array.map _.Name
                    Vitest.expect(names).not.toContain "origin/unrelated"
                    Vitest.expect(names).toContain "origin/research"
                    Vitest.expect(names).toContain "backup/unrelated"
                    Vitest.expect(names).toContain "keep-local"

                    Vitest
                        .expect(live.Repository.Descriptor.Location.Value.ConnectionProfileId)
                        .toEqual (Some "second")

                    Vitest.expect(live.UploadRightAway).toBe false
                    let check = join [| f.Root; "check" |]
                    git f.Root [| "clone"; f.Target; check |] |> ignore
                    git check [| "checkout"; "HEAD~1" |] |> ignore
                    Vitest.expect(git check [| "lfs"; "fsck" |]).toContain "OK"
                    Vitest.expect(git check [| "status"; "--porcelain" |]).toBe ""
                })
        )

        Vitest.test (
            "rejects a stale preview, another push URL and the same account before project creation",
            fun () ->
                withRepos (fun f -> promise {
                    let! refused =
                        run
                            {
                                f with
                                    Request = {
                                        f.Request with
                                            DestinationAccountId = "first"
                                    }
                            }
                            (detached "same")

                    Vitest.expect((failureOf refused).Code).toBe "datahub_invalid_request"
                    git f.Repo [| "config"; "remote.origin.pushurl"; f.Original |] |> ignore
                    let! redirected = run f (detached "redirected")
                    Vitest.expect((failureOf redirected).Code).toBe "datahub_target_mismatch"
                    git f.Repo [| "config"; "--unset"; "remote.origin.pushurl" |] |> ignore
                    git f.Repo [| "switch"; "-c"; "different" |] |> ignore
                    let! stale = run f (detached "stale")
                    Vitest.expect((failureOf stale).Code).toBe "datahub_preview_stale"
                    Vitest.expect(f.Created.Count).toBe 0
                    Vitest.expect(origin f).toBe sourceUrl
                })
        )

        Vitest.test (
            "changes during the LFS transfer stop the switch before project creation",
            fun () ->
                withRepos (fun f -> promise {
                    let duringDownload change = promise {
                        let mutable changed = false

                        let onProgress (progress: OperationProgress) =
                            if not changed && progress.PhaseCode = "lfs-history-download" then
                                change ()
                                changed <- true

                        let! result = run f (OperationContext.create "switch" OperationCancellation.none onProgress)
                        Vitest.expect(changed).toBe true
                        Vitest.expect(f.Created.Count).toBe 0
                        Vitest.expect(origin f).toBe sourceUrl
                        return (failureOf result).Code
                    }

                    let local args = git f.Repo args |> ignore
                    let! branch = duringDownload (fun () -> local [| "switch"; "-c"; "same-commit" |])
                    Vitest.expect(branch).toBe "datahub_preview_stale"
                    local [| "switch"; "research" |]

                    let! remote = duringDownload (fun () -> local [| "config"; "remote.origin.pushurl"; f.Target |])
                    Vitest.expect(remote).toBe "datahub_target_mismatch"
                    local [| "config"; "--unset"; "remote.origin.pushurl" |]

                    let! workspace = duringDownload (fun () -> writeText (join [| f.Repo; "new.txt" |]) "local work")
                    Vitest.expect(workspace).toBe "datahub_preview_stale"
                })
        )

        Vitest.test (
            "a missing historical object stops the switch before project creation",
            fun () ->
                withRepos (fun f -> promise {
                    Main.Bindings.Filesystem.renameSync
                        (join [| f.Original; "lfs" |])
                        (join [| f.Original; "unavailable" |])

                    let! result = run f (detached "missing")
                    failureOf result |> ignore
                    Vitest.expect(f.Created.Count).toBe 0
                    Vitest.expect(origin f).toBe sourceUrl
                })
        )

        Vitest.test (
            "cancellation after binding restores the source outside the canceled operation",
            fun () ->
                withRepos (fun f -> promise {
                    let cancellation = OperationCancellation.Source()

                    let deps = {
                        f.Deps with
                            VerifyTarget =
                                fun root branch url context ->
                                    if url = targetUrl then
                                        cancellation.Cancel()

                                    f.Deps.VerifyTarget root branch url context
                    }

                    let! result =
                        run { f with Deps = deps } (OperationContext.create "cancel" cancellation.Cancellation ignore)

                    let failure = failureOf result
                    Vitest.expect(failure.Category).toEqual Canceled
                    Vitest.expect(failure.Message).toContain webUrl
                    Vitest.expect(origin f).toBe sourceUrl
                    Vitest.expect(refs f.Target).toBe ""

                    Vitest.expect(git f.Repo [| "branch"; "-r"; "--list"; "origin/unrelated" |]).toBe
                        "origin/unrelated"

                    Vitest.expect(f.Host.TryGetSession(f.Repo).Value.SessionId).toBe f.Session.SessionId
                })
        )

        Vitest.test (
            "a rejected push restores origin and reports the already-created project",
            fun () ->
                withRepos (fun f -> promise {
                    git f.Target [| "config"; "receive.denyCurrentBranch"; "refuse" |] |> ignore
                    git f.Target [| "config"; "core.bare"; "false" |] |> ignore
                    let! result = run f (detached "rejected")
                    let failure = failureOf result
                    Vitest.expect(failure.Message).toContain webUrl
                    Vitest.expect(origin f).toBe sourceUrl
                    Vitest.expect(refs f.Target).toBe ""
                })
        )
)
