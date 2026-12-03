module Renderer.Components.MainContent.GitMergeConflictTarget

open Fable.Core
open Feliz
open Renderer.Types
open Renderer.Context.LeaveGuardContext
open Arcitisa.Electron.Shared.VersionControlTypes
open Arcitisa.Components.Page

[<ReactComponent>]
let Main (mergeData: VersionControlConflictPage) =

    let gitStateCtx = Renderer.Context.GitStateContext.useGitStateCtx ()
    let leaveGuard = useLeaveGuardCtx ()

    let isConfirmingCurrentPath =
        gitStateCtx.state.MergeResolutionPendingPath = Some mergeData.Path

    let isAbandoning =
        gitStateCtx.state.BusyOperation = Some Renderer.Context.GitWorkflow.GitBusyOperation.AbandoningMerge

    let isBusy = gitStateCtx.state.BusyOperation.IsSome

    let baseline = GitMergeConflictViewer.NormalizeText mergeData.ConflictContent
    let text, setText = React.useState baseline

    // The leave guard calls back outside renders, so it reads the latest values through refs.
    let textRef = React.useRef text
    let baselineRef = React.useRef baseline
    let isBusyRef = React.useRef isBusy
    let isSavingRef = React.useRef (isConfirmingCurrentPath || isAbandoning)
    baselineRef.current <- baseline
    isBusyRef.current <- isBusy
    isSavingRef.current <- isConfirmingCurrentPath || isAbandoning

    let updateText (next: string) =
        textRef.current <- next
        setText next
        leaveGuard.setDirty (next <> baselineRef.current)

    // The request carries the handle and the workspace token the page was loaded with,
    // so the main process refuses the resolution when either moved on since.
    let confirmMergeResolution resolvedContent =
        if isBusy then
            ()
        else
            gitStateCtx.confirmMergeResolution {
                Path = mergeData.Path
                Handle = mergeData.Handle
                WorkspaceVersion = mergeData.WorkspaceVersion
                Resolution = ConflictResolutionDto.SupplyResolvedContent resolvedContent
            }

    let confirmRef = React.useRef confirmMergeResolution
    confirmRef.current <- confirmMergeResolution

    React.useEffect (
        (fun () ->
            let unregister =
                leaveGuard.register {
                    documentPath = None
                    displayName = Arcitisa.Components.Shared.PathHelpers.getFileName mergeData.Path
                    isDirty = fun () -> textRef.current <> baselineRef.current
                    leaveAction =
                        HandOver {
                            label = "Confirm Merge"
                            description =
                                "Confirm Merge applies your edits and continues the merge. It opens the next conflict if there is one."
                            blockedReason =
                                fun () ->
                                    if GitMergeConflictViewer.ContainsConflictMarkers textRef.current then
                                        Some "Resolve all conflict markers before confirming the merge."
                                    elif isBusyRef.current then
                                        Some
                                            "A Git operation is running. Wait until it finishes, then confirm the merge."
                                    else
                                        None
                            run = fun () -> confirmRef.current textRef.current
                        }
                    isSaving = fun () -> isSavingRef.current
                    discard =
                        fun () ->
                            textRef.current <- baselineRef.current
                            setText baselineRef.current
                    onRemovedFromDisk = ignore
                }

            { new System.IDisposable with
                member _.Dispose() = unregister ()
            }
        ),
        [||]
    )

    ClosablePage.ClosablePage(
        Html.div [
            prop.className "swt:relative swt:h-full swt:w-full swt:min-h-0"
            prop.children [
                if isConfirmingCurrentPath then
                    Html.div [
                        prop.className
                            "swt:border-b swt:border-base-content/10 swt:bg-base-200/70 swt:px-4 swt:py-2 swt:text-sm swt:text-base-content/70"
                        prop.text "Applying merge resolution..."
                    ]

                // The controls are locked while this resolution or the abandon runs. A disabled fieldset
                // disables everything inside, and swt:contents keeps the layout of its child.
                Html.fieldSet [
                    prop.className "swt:contents"
                    prop.disabled (isConfirmingCurrentPath || isAbandoning)
                    prop.children [
                        GitMergeConflictViewer.Viewer(
                            mergeConflictContent = mergeData.ConflictContent,
                            resolvedContent = text,
                            onResolvedContentChange = updateText,
                            currentTitle = mergeData.Path,
                            resolvedTitle = mergeData.Path,
                            onConfirmMerge = confirmMergeResolution,
                            confirmDisabled = isBusy,
                            testIdPrefix = "renderer-git-merge"
                        )
                    ]
                ]
                Html.div [
                    prop.className "swt:absolute swt:right-4 swt:top-2 swt:z-10"
                    prop.children [
                        Renderer.Components.Helper.GitMergeAbandonConfirmation.Main(
                            isBusy,
                            gitStateCtx.abandonMerge,
                            "renderer-git-merge"
                        )
                    ]
                ]
            ]
        ]
    )
