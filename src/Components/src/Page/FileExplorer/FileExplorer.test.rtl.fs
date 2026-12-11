module internal Arcitisa.Components.Page.FileExplorer.Tests

open Fable.Core
open Feliz
open Fable.Core.JsInterop
open Vitest
open Arcitisa.Components.Page.FileExplorer
open Arcitisa.Components.Page.FileExplorer.Types

let private file (id: string) : FileItem = {
    FileTree.createFile id None FileItemIcon.Document with
        Id = id
}

let private folder (id: string) (children: FileItem list option) : FileItem = {
    FileTree.createFolder id None FileItemIcon.Folder with
        Id = id
        Children = children
}

let private tree = [
    folder "src" (Some [ file "a.txt"; folder "sub" (Some [ file "deep.txt" ]) ])
    folder "Empty Folder" (Some [])
    folder "Lazy Folder" None
]

let private realisticTree = [
    folder
        "studies"
        (Some [
            folder
                "selected-study"
                (Some [
                    file "isa.study.xlsx"
                    folder
                        "protocols"
                        (Some [
                            folder
                                "sample-preparation"
                                (Some [
                                    file "sample-preparation.md"
                                    file "sample-preparation.cwl"
                                ])
                        ])
                    folder
                        "resources"
                        (Some [
                            folder
                                "raw-data"
                                (Some [
                                    folder
                                        "batch-01"
                                        (Some [
                                            folder
                                                "replicate-01"
                                                (Some [ file "selected-report.txt"; file "sibling-report.txt" ])
                                        ])
                                    folder "batch-02" (Some [ file "other-report.txt" ])
                                ])
                            folder "derived-data" (Some [ file "summary.csv" ])
                        ])
                    folder
                        "study-assays"
                        (Some [
                            folder "rna-seq" (Some [ file "isa.assay.xlsx"; file "reads.fastq.gz" ])
                        ])
                ])
            folder
                "neighbor-study"
                (Some [
                    file "isa.study.xlsx - neighbor"
                    file "neighbor-study.xlsx"
                ])
        ])
    folder
        "assays"
        (Some [
            folder "selected-assay" (Some [ file "isa.assay.xlsx" ])
            folder "neighbor-assay" (Some [ file "neighbor-assay.xlsx" ])
        ])
    file "README.md"
]

let private treeItem (id: string) =
    RTL.screen.getByRole ("treeitem", ByRoleOptions(name = Text id))

Vitest.afterEach (fun () -> RTL.cleanup ())

let private flushRender () =
    RTL.act (fun () -> promise { return () })

[<ReactComponent>]
let private ItemsHarness (initial: FileItem list, expose: (FileItem list -> unit) -> unit) =
    let items, setItems = React.useState initial
    expose setItems
    FileExplorer.FileExplorer(initialItems = items)

[<ReactComponent>]
let private ControlledTreeHarness () =
    let items = realisticTree

    let expandedIds, setExpandedIds =
        React.useState (
            set [
                "studies"
                "selected-study"
                "protocols"
                "resources"
                "raw-data"
                "batch-01"
                "replicate-01"
                "study-assays"
                "rna-seq"
                "assays"
            ]
        )

    let selectedId, setSelectedId = React.useState (Some "selected-report.txt")

    let materializedIds =
        selectedId
        |> Option.bind (fun id -> FileTree.getPath id items [])
        |> Option.defaultValue []
        |> List.filter _.IsDirectory
        |> List.map _.Id
        |> Set.ofList
        |> Set.union expandedIds

    let materializedItems =
        React.useMemo (
            (fun () ->
                let rec materialize treeItems =
                    treeItems
                    |> List.map (fun item ->
                        match item.Children with
                        | Some children when materializedIds.Contains item.Id -> {
                            item with
                                Children = Some(materialize children)
                          }
                        | Some [] -> item
                        | Some _ -> { item with Children = None }
                        | None -> item
                    )

                materialize items
            ),
            [| box items; box materializedIds |]
        )

    FileExplorer.FileExplorer(
        initialItems = materializedItems,
        selectedItemId = selectedId,
        expandedIds = expandedIds,
        onExpandedIdsChange = setExpandedIds,
        onItemClick =
            (fun item ->
                if
                    not item.IsDirectory
                    || item.Id = "studies"
                    || item.Id = "selected-assay"
                    || item.Id = "neighbor-study"
                then
                    setSelectedId (Some item.Id)
            )
    )

[<ReactComponent>]
let private ClearableSelectionHarness () =
    let selectedId, setSelectedId = React.useState (None: string option)

    Html.div [
        Html.button [
            prop.text "Clear selection"
            prop.onClick (fun _ -> setSelectedId None)
        ]
        FileExplorer.FileExplorer(
            initialItems = tree,
            expandedIds = set [ "src"; "sub" ],
            selectedItemId = selectedId,
            selectionControlled = true,
            onItemClick = (fun item -> setSelectedId (Some item.Id))
        )
    ]

let private isHighlighted (id: string) =
    let row = treeItem id

    match row.querySelector ("[data-file-item-id]") with
    | null -> false
    | element -> element.classList.contains "swt:bg-base-300"

let private expectVisibleState (selectedId: string option) (highlightedIds: Set<string>) (visibleIds: string list) =
    for id in visibleIds do
        Vitest.expect((treeItem id).getAttribute "aria-selected").toBe (string (selectedId = Some id))
        Vitest.expect(isHighlighted id).toBe (highlightedIds.Contains id)

Vitest.describe (
    "FileExplorer",
    fun () ->
        Vitest.test (
            "reports the tree position of expanded rows",
            fun () ->
                RTL.render (FileExplorer.FileExplorer(initialItems = tree, expandedIds = set [ "src"; "sub" ]))
                |> ignore

                Vitest.expect((RTL.screen.getByRole "tree").getAttribute "role").toBe "tree"
                let deep = treeItem "deep.txt"
                Vitest.expect(deep.getAttribute "aria-level").toBe "3"
                Vitest.expect(deep.getAttribute "aria-setsize").toBe "1"
                Vitest.expect(deep.getAttribute "aria-posinset").toBe "1"
                let sub = treeItem "sub"
                Vitest.expect(sub.getAttribute "aria-level").toBe "2"
                Vitest.expect(sub.getAttribute "aria-setsize").toBe "2"
                Vitest.expect(sub.getAttribute "aria-posinset").toBe "2"
                Vitest.expect(sub.getAttribute "aria-expanded").toBe "true"
        )

        Vitest.test (
            "selects a file on click and routes it to onItemClick",
            fun () ->
                let clicked = ResizeArray<string>()

                RTL.render (
                    FileExplorer.FileExplorer(
                        initialItems = tree,
                        expandedIds = set [ "src" ],
                        onItemClick = (fun item -> clicked.Add item.Id)
                    )
                )
                |> ignore

                RTL.fireEvent.click (RTL.screen.getByText "a.txt")
                Vitest.expect((treeItem "a.txt").getAttribute "aria-selected").toBe "true"
                Vitest.expect(clicked.ToArray()).toEqual [| "a.txt" |]
        )

        Vitest.test (
            "shows no selected row after the parent clears its selection",
            fun () -> promise {
                RTL.render (ClearableSelectionHarness()) |> ignore

                RTL.fireEvent.click (RTL.screen.getByText "a.txt")
                do! flushRender ()
                Vitest.expect((treeItem "a.txt").getAttribute "aria-selected").toBe "true"

                RTL.fireEvent.click (RTL.screen.getByText "Clear selection")
                do! flushRender ()
                Vitest.expect((treeItem "a.txt").getAttribute "aria-selected").toBe "false"

                RTL.fireEvent.click (RTL.screen.getByText "deep.txt")
                do! flushRender ()
                Vitest.expect((treeItem "deep.txt").getAttribute "aria-selected").toBe "true"

                RTL.fireEvent.click (RTL.screen.getByText "Clear selection")
                do! flushRender ()
                Vitest.expect((treeItem "deep.txt").getAttribute "aria-selected").toBe "false"
                Vitest.expect((treeItem "a.txt").getAttribute "aria-selected").toBe "false"
            }
        )

        Vitest.test (
            "routes directory clicks while expanding and collapsing",
            fun () -> promise {
                let clicked = ResizeArray<string>()

                RTL.render (
                    FileExplorer.FileExplorer(initialItems = tree, onItemClick = (fun item -> clicked.Add item.Id))
                )
                |> ignore

                RTL.fireEvent.click (RTL.screen.getByText "src")
                do! flushRender ()
                Vitest.expect((treeItem "src").getAttribute "aria-selected").toBe "true"
                Vitest.expect((treeItem "src").getAttribute "aria-expanded").toBe "true"

                RTL.fireEvent.click (RTL.screen.getByText "src")
                do! flushRender ()
                Vitest.expect((treeItem "src").getAttribute "aria-selected").toBe "true"
                Vitest.expect((treeItem "src").getAttribute "aria-expanded").toBe "false"
                Vitest.expect(clicked.ToArray()).toEqual [| "src"; "src" |]
            }
        )

        Vitest.test (
            "keeps only the selected branch highlighted through collapse, expansion, and reselection",
            options = TestOptions(timeout = 10_000),
            fn =
                (fun () -> promise {
                    RTL.render (ControlledTreeHarness()) |> ignore

                    let visibleSelectedBranch = [
                        "studies"
                        "selected-study"
                        "isa.study.xlsx"
                        "protocols"
                        "sample-preparation"
                        "resources"
                        "raw-data"
                        "batch-01"
                        "replicate-01"
                        "selected-report.txt"
                        "sibling-report.txt"
                        "batch-02"
                    ]

                    // Before collapse, only the complete path to the deeply selected file is highlighted.
                    expectVisibleState
                        (Some "selected-report.txt")
                        (set [
                            "studies"
                            "selected-study"
                            "resources"
                            "raw-data"
                            "batch-01"
                            "replicate-01"
                            "selected-report.txt"
                        ])
                        visibleSelectedBranch

                    RTL.fireEvent.click (RTL.screen.getByText "batch-01")
                    do! flushRender ()

                    // During collapse, descendants are hidden while the path to the collapsed folder stays highlighted.
                    Vitest.expect((RTL.screen.queryByText "selected-report.txt").IsNone).toBe true
                    Vitest.expect((RTL.screen.queryByText "replicate-01").IsNone).toBe true

                    Vitest.expect((treeItem "batch-01").getAttribute "aria-expanded").toBe "false"

                    expectVisibleState
                        None
                        (set [
                            "studies"
                            "selected-study"
                            "resources"
                            "raw-data"
                            "batch-01"
                        ])
                        [
                            "studies"
                            "selected-study"
                            "isa.study.xlsx"
                            "protocols"
                            "sample-preparation"
                            "resources"
                            "raw-data"
                            "batch-01"
                            "batch-02"
                        ]

                    RTL.fireEvent.click (RTL.screen.getByText "batch-01")
                    do! flushRender ()

                    // After reopening, the selected descendant and its exact path are restored.
                    Vitest.expect((treeItem "batch-01").getAttribute "aria-expanded").toBe "true"
                    Vitest.expect((RTL.screen.queryByText "selected-report.txt").IsSome).toBe true

                    expectVisibleState
                        (Some "selected-report.txt")
                        (set [
                            "studies"
                            "selected-study"
                            "resources"
                            "raw-data"
                            "batch-01"
                            "replicate-01"
                            "selected-report.txt"
                        ])
                        visibleSelectedBranch

                    RTL.fireEvent.click (RTL.screen.getByText "isa.study.xlsx")
                    do! flushRender ()

                    // Selecting a neighboring ISA file replaces the old branch highlight completely.
                    expectVisibleState
                        (Some "isa.study.xlsx")
                        (set [ "studies"; "selected-study"; "isa.study.xlsx" ])
                        visibleSelectedBranch

                    RTL.fireEvent.click (RTL.screen.getByText "selected-report.txt")
                    do! flushRender ()

                    // Moving back to the nested report restores only its ancestor path.
                    expectVisibleState
                        (Some "selected-report.txt")
                        (set [
                            "studies"
                            "selected-study"
                            "resources"
                            "raw-data"
                            "batch-01"
                            "replicate-01"
                            "selected-report.txt"
                        ])
                        visibleSelectedBranch

                    RTL.fireEvent.click (RTL.screen.getByText "studies")
                    do! flushRender ()

                    // Collapsing the top-level entity hides every descendant and selects only that entity.
                    Vitest.expect((RTL.screen.queryByText "selected-report.txt").IsNone).toBe true
                    Vitest.expect((RTL.screen.queryByText "selected-study").IsNone).toBe true

                    expectVisibleState (Some "studies") (set [ "studies" ]) [
                        "studies"
                        "assays"
                        "selected-assay"
                        "neighbor-assay"
                        "README.md"
                    ]

                    RTL.fireEvent.click (RTL.screen.getByText "studies")
                    do! flushRender ()

                    // Reopening the entity does not select or highlight everything below it.
                    expectVisibleState (Some "studies") (set [ "studies" ]) visibleSelectedBranch
                })
        )

        Vitest.test (
            "selects a deeply nested ISA study file on its own path",
            fun () -> promise {
                RTL.render (ControlledTreeHarness()) |> ignore

                RTL.fireEvent.click (RTL.screen.getByText "isa.study.xlsx")
                do! flushRender ()

                // The ISA file is selected independently from its sibling folders and their descendants.
                expectVisibleState (Some "isa.study.xlsx") (set [ "studies"; "selected-study"; "isa.study.xlsx" ]) [
                    "studies"
                    "selected-study"
                    "isa.study.xlsx"
                    "protocols"
                    "sample-preparation"
                    "resources"
                    "raw-data"
                    "batch-01"
                    "replicate-01"
                    "selected-report.txt"
                    "sibling-report.txt"
                    "batch-02"
                ]

            }
        )

        Vitest.test (
            "reports the new expanded ids when a directory row is clicked",
            fun () ->
                let changes = ResizeArray<Set<string>>()

                RTL.render (
                    FileExplorer.FileExplorer(
                        initialItems = tree,
                        expandedIds = set [ "src" ],
                        onExpandedIdsChange = (fun ids -> changes.Add ids)
                    )
                )
                |> ignore

                RTL.fireEvent.click (RTL.screen.getByText "sub")
                Vitest.expect(changes.Count).toBe 1
                Vitest.expect(changes.[0] |> Set.toArray).toEqual [| "src"; "sub" |]
        )

        Vitest.test (
            "shows the busy indicator on a folder row while an LFS action runs below it",
            fun () ->
                let busy = {
                    folder "Busy Folder" (Some []) with
                        LfsActivity = Some "Downloading"
                }

                RTL.render (FileExplorer.FileExplorer(initialItems = [ busy; folder "Idle Folder" (Some []) ]))
                |> ignore

                let indicators = RTL.screen.getAllByTestId "lfs-busy-indicator"
                Vitest.expect(indicators.Count).toBe 1

                let busyRow = (RTL.screen.getByText "Busy Folder").closest "[data-file-item-id]"
                Vitest.expect(busyRow.IsSome && busyRow.Value.contains indicators.[0]).toBe true
        )

        Vitest.test (
            "shows the busy detail next to the busy pill of the row that has one and on no other row",
            fun () ->
                let withDetail = {
                    folder "Detail Folder" (Some []) with
                        LfsActivity = Some "Downloading"
                        LfsActivityDetail = Some "3/40 45%"
                }

                let withoutDetail = {
                    folder "Plain Folder" (Some []) with
                        LfsActivity = Some "Downloading"
                }

                RTL.render (
                    FileExplorer.FileExplorer(
                        initialItems = [
                            withDetail
                            withoutDetail
                            folder "Idle Folder" (Some [])
                        ]
                    )
                )
                |> ignore

                let details = RTL.screen.getAllByTestId "lfs-busy-progress"
                Vitest.expect(details.Count).toBe 1
                Vitest.expect(details.[0].textContent).toBe "3/40 45%"

                let row = (RTL.screen.getByText "Detail Folder").closest "[data-file-item-id]"
                Vitest.expect(row.IsSome && row.Value.contains details.[0]).toBe true

                let pill =
                    details.[0].parentElement.querySelector "[data-testid='lfs-busy-indicator']"

                Vitest.expect(isNull pill).toBe false
        )

        Vitest.test (
            "offers Refresh folder for directories and calls the callback",
            fun () ->
                let refreshed = ResizeArray<string>()

                RTL.render (
                    FileExplorer.FileExplorer(
                        initialItems = tree,
                        onRefreshDirectory = (fun item -> refreshed.Add item.Id)
                    )
                )
                |> ignore

                RTL.fireEvent.custom (
                    "contextMenu",
                    RTL.screen.getByText "Empty Folder",
                    {| clientX = 10; clientY = 10 |}
                )

                RTL.fireEvent.click (RTL.screen.getByText "Refresh folder")
                Vitest.expect(refreshed.ToArray()).toEqual [| "Empty Folder" |]
        )

        Vitest.test (
            "puts aria-expanded on the treeitem only, not on the button inside it",
            fun () ->
                RTL.render (FileExplorer.FileExplorer(initialItems = tree, expandedIds = set [ "src" ]))
                |> ignore

                let marked = Browser.Dom.document.querySelectorAll "[aria-expanded]"
                Vitest.expect(marked.length > 0).toBe true

                for index in 0 .. marked.length - 1 do
                    Vitest.expect((marked.[index] :?> Browser.Types.HTMLElement).getAttribute "role").toBe "treeitem"
        )

        Vitest.test (
            "labels the tree with a default and a custom name",
            fun () ->
                RTL.render (FileExplorer.FileExplorer(initialItems = tree)) |> ignore

                RTL.screen.getByRole ("tree", ByRoleOptions(name = Text "File explorer"))
                |> ignore

                RTL.cleanup ()

                RTL.render (FileExplorer.FileExplorer(initialItems = tree, ariaLabel = "ARC files"))
                |> ignore

                RTL.screen.getByRole ("tree", ByRoleOptions(name = Text "ARC files")) |> ignore
        )

        Vitest.test (
            "moves the focus to the tree when the focused row leaves the rendered window",
            fun () -> promise {
                let files (names: string list) = names |> List.map file

                let initial =
                    files [
                        for index in 0..29 -> "row-" + (string index).PadLeft(2, '0')
                    ]

                let setItems = ref (fun (_: FileItem list) -> ())

                RTL.render (ItemsHarness(initial, (fun setter -> setItems.Value <- setter)))
                |> ignore

                RTL.fireEvent.custom ("focusIn", treeItem "row-02", {| |})

                // 40 rows come in above, so the focused row moves far below the first rendered rows.
                do!
                    RTL.act (fun () -> promise {
                        setItems.Value(
                            files [
                                for index in 0..39 -> "new-" + (string index).PadLeft(2, '0')
                            ]
                            @ initial
                        )
                    })

                Vitest.expect((RTL.screen.queryByText "row-02").IsNone).toBe true

                let tree = RTL.screen.getByRole ("tree", ByRoleOptions(name = Text "File explorer"))
                Vitest.expect(Browser.Dom.document.activeElement = (tree :> Browser.Types.Element)).toBe true
                Vitest.expect((RTL.screen.getAllByRole "treeitem").Count <= 13).toBe true
            }
        )

        Vitest.test (
            "moves the focus to the tree when a focusout without a target arrives before the row is removed",
            fun () -> promise {
                let files (names: string list) = names |> List.map file

                let initial =
                    files [
                        for index in 0..29 -> "row-" + (string index).PadLeft(2, '0')
                    ]

                let setItems = ref (fun (_: FileItem list) -> ())

                RTL.render (ItemsHarness(initial, (fun setter -> setItems.Value <- setter)))
                |> ignore

                let row = treeItem "row-02"
                RTL.fireEvent.custom ("focusIn", row, {| |})
                // Chromium may report the removal of the focused row as a focusout without a related target.
                RTL.fireEvent.custom ("focusOut", row, {| relatedTarget = null |})

                do!
                    RTL.act (fun () -> promise {
                        setItems.Value(
                            files [
                                for index in 0..39 -> "new-" + (string index).PadLeft(2, '0')
                            ]
                            @ initial
                        )
                    })

                let tree = RTL.screen.getByRole ("tree", ByRoleOptions(name = Text "File explorer"))
                Vitest.expect(Browser.Dom.document.activeElement = (tree :> Browser.Types.Element)).toBe true
            }
        )

        Vitest.test (
            "does not pull the focus into the tree after a click outside it",
            fun () -> promise {
                let files (names: string list) = names |> List.map file

                let initial =
                    files [
                        for index in 0..29 -> "row-" + (string index).PadLeft(2, '0')
                    ]

                let setItems = ref (fun (_: FileItem list) -> ())

                RTL.render (ItemsHarness(initial, (fun setter -> setItems.Value <- setter)))
                |> ignore

                let row = treeItem "row-02"
                RTL.fireEvent.custom ("focusIn", row, {| |})
                // A click on content outside the tree blurs without a target while the row stays mounted.
                RTL.fireEvent.custom ("focusOut", row, {| relatedTarget = null |})
                do! Promise.sleep 20

                do!
                    RTL.act (fun () -> promise {
                        setItems.Value(
                            files [
                                for index in 0..39 -> "new-" + (string index).PadLeft(2, '0')
                            ]
                            @ initial
                        )
                    })

                let tree = RTL.screen.getByRole ("tree", ByRoleOptions(name = Text "File explorer"))
                Vitest.expect(Browser.Dom.document.activeElement = (tree :> Browser.Types.Element)).toBe false
            }
        )
)

[<ReactComponent>]
let private RevealHarness
    (
        request: FileExplorerRevealRequest,
        expose: (Set<string> -> unit) -> unit,
        onRevealDone: FileExplorerRevealRequest -> unit
    ) =
    let expandedIds, setExpandedIds = React.useState Set.empty<string>
    expose setExpandedIds

    FileExplorer.FileExplorer(
        initialItems = tree,
        expandedIds = expandedIds,
        onExpandedIdsChange = setExpandedIds,
        revealRequest = request,
        onRevealDone = onRevealDone
    )

/// The button that shows the name of the row.
let private rowButton (id: string) =
    RTL.screen.getByRole ("button", ByRoleOptions(name = Text id))

Vitest.describe (
    "FileExplorer reveal request",
    fun () ->
        Vitest.test (
            "focuses the row of a visible item and reports the request as done",
            fun () -> promise {
                let request = { ItemId = "Empty Folder"; Token = 1 }
                let reported = ResizeArray<FileExplorerRevealRequest>()
                RTL.render (RevealHarness(request, ignore, reported.Add)) |> ignore
                do! flushRender ()

                Vitest.expect(Browser.Dom.document.activeElement).toBe (rowButton "Empty Folder")
                Vitest.expect(reported.ToArray()).toEqual [| request |]
            }
        )

        Vitest.test (
            "waits until the row of the item is drawn, then focuses it",
            fun () -> promise {
                let setExpanded = ref (fun (_: Set<string>) -> ())
                let reported = ResizeArray<FileExplorerRevealRequest>()

                RTL.render (
                    RevealHarness(
                        { ItemId = "sub"; Token = 1 },
                        (fun setter -> setExpanded.Value <- setter),
                        reported.Add
                    )
                )
                |> ignore

                do! flushRender ()
                Vitest.expect((RTL.screen.queryByRole ("treeitem", ByRoleOptions(name = Text "sub"))).IsNone).toBe true
                Vitest.expect(reported.Count).toBe 0

                do! RTL.act (fun () -> promise { setExpanded.Value(set [ "src" ]) })

                Vitest.expect(Browser.Dom.document.activeElement).toBe (rowButton "sub")
                Vitest.expect(reported.Count).toBe 1
            }
        )

        Vitest.test (
            "focuses the name of a row that has other buttons",
            fun () -> promise {
                let request = { ItemId = "Empty Folder"; Token = 1 }

                let rename: ContextMenuItem = {
                    Label = "Rename"
                    Icon = "swt:iconify swt:fluent--rename-24-regular"
                    OnClick = ignore
                    Disabled = None
                    ClassName = None
                    IsDivider = None
                }

                RTL.render (
                    FileExplorer.FileExplorer(
                        initialItems = tree,
                        getItemActions = (fun _ -> [ rename ]),
                        revealRequest = request
                    )
                )
                |> ignore

                do! flushRender ()

                let name = rowButton "Empty Folder"

                RTL.screen.getByRole ("button", ByRoleOptions(name = Text "Rename Empty Folder"))
                |> ignore

                Vitest.expect(Browser.Dom.document.activeElement).toBe name
            }
        )
)
