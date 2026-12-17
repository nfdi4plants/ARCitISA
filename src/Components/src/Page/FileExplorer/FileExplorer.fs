namespace Arcitisa.Components.Page.FileExplorer

open Arcitisa.Components
open Arcitisa.Components.Page.FileExplorer.Types
open Fable.Core
open Fable.Core.JsInterop
open Feliz


module private FileExplorerTypes =

    /// The props the stable row handlers read at call time. The component refreshes it on every render.
    type Latest = {
        Rows: FileExplorerLogic.VisibleRow[]
        ExpandedIds: Set<string>
        IsExpansionControlled: bool
        IsSelectionControlled: bool
        OnItemClick: (FileItem -> unit) option
        OnDirectoryExpansionChange: (FileItem -> bool -> unit) option
        OnExpandedIdsChange: (Set<string> -> unit) option
        GetItemIconClass: FileItem -> string option
        GetItemActions: FileItem -> Arcitisa.Components.Page.FileExplorer.Types.ContextMenuItem list
        GetItemStatusAction: FileItem -> Arcitisa.Components.Page.FileExplorer.Types.ContextMenuItem option
        CanCreateItem: FileItem -> bool
        OnCreateItem: (FileItem -> unit) option
        CanDeleteItem: FileItem -> bool
        OnDeleteItem: (FileItem -> unit) option
    }

module private FileExplorerHelper =

    [<Emit("$0.focus({ preventScroll: true })")>]
    let focusWithoutScroll (element: Browser.Types.HTMLElement) : unit = jsNative

    /// The name button of the drawn row of itemId, which is the element a click on the row name focuses. The row
    /// marks it with data-file-item-name, so other controls of the row cannot take its place.
    let tryFindRowButton (tree: Browser.Types.HTMLElement) (itemId: string) : Browser.Types.HTMLElement option =
        let rows = tree.querySelectorAll "[role=treeitem]"

        [
            for i in 0 .. int rows.length - 1 -> rows.item i :?> Browser.Types.HTMLElement
        ]
        |> List.tryFind (fun row -> row.getAttribute "data-file-item-id" = itemId)
        |> Option.bind (fun row -> row.querySelector "[data-file-item-name]" |> Option.ofObj)
        |> Option.map (fun button -> button :?> Browser.Types.HTMLElement)

    let tryGetEventTargetElement (e: Browser.Types.Event) : Browser.Types.Element option =
        let targetObj: obj = box e.target

        if isNullOrUndefined targetObj then
            None
        elif isNullOrUndefined targetObj?closest then
            let parentElement: obj = targetObj?parentElement

            if isNullOrUndefined parentElement then
                None
            else
                Some(unbox<Browser.Types.Element> parentElement)
        else
            Some(unbox<Browser.Types.Element> targetObj)

    let private copyPathToClipboard (onCopyPathError: (string -> exn -> unit) option) (path: string) =
        promise {
            try
                do! Arcitisa.Components.GlobalBindings.navigator.clipboard.writeText path
            with ex ->
                match onCopyPathError with
                | Some report -> report path ex
                | None -> Browser.Dom.console.warn ($"Could not copy file path: {path}", ex)
        }
        |> Promise.start

    let private defaultContextMenuItems
        (item: FileItem)
        (isExpanded: bool)
        (selectItem: FileItem -> unit)
        (getCopyPath: FileItem -> string option)
        (getCopyRelativePath: FileItem -> string option)
        (onCopyPathError: (string -> exn -> unit) option)
        (setExpanded: FileItem -> bool -> unit)
        (onRefreshDirectory: (FileItem -> unit) option)
        : Arcitisa.Components.Page.FileExplorer.Types.ContextMenuItem list =
        [
            if not item.IsDirectory then
                ContextMenuItem.create "Open" "swt:fluent--open-24-regular" (fun () -> selectItem item)

            match item.Path with
            | Some _ ->
                match getCopyPath item with
                | Some path ->
                    ContextMenuItem.create
                        "Copy Path"
                        "swt:fluent--copy-24-regular"
                        (fun () -> copyPathToClipboard onCopyPathError path)
                | None -> ()

                match getCopyRelativePath item with
                | Some path ->
                    ContextMenuItem.create
                        "Copy Relative Path"
                        "swt:fluent--copy-24-regular"
                        (fun () -> copyPathToClipboard onCopyPathError path)
                | None -> ()
            | None -> ()

            if FileExplorerLogic.canExpandDirectory item then
                ContextMenuItem.create
                    (if isExpanded then "Collapse" else "Expand")
                    (if isExpanded then
                         "swt:fluent--folder-open-24-regular"
                     else
                         "swt:fluent--folder-24-regular")
                    (fun () -> setExpanded item (not isExpanded))

            if item.IsDirectory then
                match onRefreshDirectory with
                | Some refresh ->
                    ContextMenuItem.create "Refresh folder" "swt:fluent--arrow-sync-24-regular" (fun () -> refresh item)
                | None -> ()
        ]

    let getContextMenuItems
        (item: FileItem)
        (isExpanded: bool)
        (selectItem: FileItem -> unit)
        (onContextMenu: (FileItem -> Arcitisa.Components.Page.FileExplorer.Types.ContextMenuItem list) option)
        (getCopyPath: FileItem -> string option)
        (getCopyRelativePath: FileItem -> string option)
        (onCopyPathError: (string -> exn -> unit) option)
        (includeDefaultContextMenuItems: bool)
        (setExpanded: FileItem -> bool -> unit)
        (onRefreshDirectory: (FileItem -> unit) option)
        =
        let defaultItems =
            if includeDefaultContextMenuItems then
                defaultContextMenuItems
                    item
                    isExpanded
                    selectItem
                    getCopyPath
                    getCopyRelativePath
                    onCopyPathError
                    setExpanded
                    onRefreshDirectory
            else
                []

        let customItems =
            onContextMenu |> Option.map (fun fn -> fn item) |> Option.defaultValue []

        defaultItems @ customItems

// ---------------------------------------------------------------------------
[<Mangle(false); Erase>]
type FileExplorer =

    [<ReactComponent(true)>]
    static member FileExplorer
        (
            ?initialItems: FileItem list,
            ?onItemClick: FileItem -> unit,
            ?onContextMenu: FileItem -> Arcitisa.Components.Page.FileExplorer.Types.ContextMenuItem list,
            ?canCreateItem: FileItem -> bool,
            ?onCreateItem: FileItem -> unit,
            ?getItemActions: FileItem -> Arcitisa.Components.Page.FileExplorer.Types.ContextMenuItem list,
            ?getItemStatusAction: FileItem -> Arcitisa.Components.Page.FileExplorer.Types.ContextMenuItem option,
            ?canDeleteItem: FileItem -> bool,
            ?onDeleteItem: FileItem -> unit,
            ?selectedItemId: string option,
            ?selectionControlled: bool,
            ?onDirectoryExpansionChange: FileItem -> bool -> unit,
            ?onExpansionChange: FileItem -> bool -> unit,
            ?delegateHorizontalScrollToParent: bool,
            ?truncateOverflowingItemNames: bool,
            ?getItemIconClass: FileItem -> string option,
            ?getCopyPath: FileItem -> string option,
            ?getCopyRelativePath: FileItem -> string option,
            ?onCopyPathError: string -> exn -> unit,
            ?includeDefaultContextMenuItems: bool,
            ?expandedIds: Set<string>,
            ?onExpandedIdsChange: Set<string> -> unit,
            ?onRefreshDirectory: FileItem -> unit,
            ?ariaLabel: string,
            ?revealRequest: FileExplorerRevealRequest,
            ?onRevealDone: FileExplorerRevealRequest -> unit
        ) =
        // A row re-renders when the parent supplies new row functions. The identities are taken before the defaults are applied.
        let rowFunctionIdentities = [|
            box getItemActions
            box getItemStatusAction
            box getItemIconClass
            box canCreateItem
            box canDeleteItem
            box onCreateItem
            box onDeleteItem
        |]

        let items = defaultArg initialItems []
        let ariaLabel = defaultArg ariaLabel "File explorer"

        let delegateHorizontalScrollToParent =
            defaultArg delegateHorizontalScrollToParent false

        let truncateOverflowingItemNames = defaultArg truncateOverflowingItemNames false

        let getItemIconClass = defaultArg getItemIconClass (fun _ -> None)
        let getCopyPath = defaultArg getCopyPath (fun item -> item.Path)
        let getCopyRelativePath = defaultArg getCopyRelativePath (fun _ -> None)
        let includeDefaultContextMenuItems = defaultArg includeDefaultContextMenuItems true
        let canCreateItem = defaultArg canCreateItem (fun (_: FileItem) -> false)
        let getItemActions = defaultArg getItemActions (fun (_: FileItem) -> [])
        let getItemStatusAction = defaultArg getItemStatusAction (fun (_: FileItem) -> None)
        let canDeleteItem = defaultArg canDeleteItem (fun (_: FileItem) -> false)

        let onDirectoryExpansionChange =
            onDirectoryExpansionChange |> Option.orElse onExpansionChange

        // The uncontrolled state starts from the IsExpanded hints of the first items.
        let initialModel = React.useMemo ((fun () -> FileExplorerLogic.init items), [||])

        let model, dispatch =
            React.useReducer ((fun model msg -> FileExplorerLogic.update msg model), initialModel)

        let containerRef = React.useElementRef ()
        // The last row that had keyboard focus. A blur without a target is no reason to forget it, because the
        // browser may report the removal of the focused row that way before the row is gone.
        let focusedRowId = React.useRef (None: string option)
        let treeRef = React.useElementRef ()
        let scrollRef = React.useElementRef ()

        let isExpansionControlled = expandedIds.IsSome
        let expandedIds = defaultArg expandedIds model.ExpandedIds
        let selectedPropId = selectedItemId |> Option.bind id

        // Fable passes selectedItemId = None as undefined, which looks like a missing prop. selectionControlled = true
        // keeps the selection controlled while the parent has nothing selected, so the explorer does not show its own
        // last selection.
        let isSelectionControlled =
            defaultArg selectionControlled false || selectedItemId.IsSome

        let selectedId =
            if isSelectionControlled then
                selectedPropId
            else
                model.SelectedId

        let rows =
            React.useMemo (
                (fun () -> FileExplorerLogic.flattenVisibleRows expandedIds items),
                [| box initialItems; box expandedIds |]
            )

        let selectedPath =
            React.useMemo (
                (fun () ->
                    selectedId
                    |> Option.bind (fun id -> FileTree.getPath id items [])
                    |> Option.defaultValue []
                ),
                [| box initialItems; box selectedId |]
            )

        let highlightedIds =
            React.useMemo ((fun () -> selectedPath |> List.map _.Id |> Set.ofList), [| box selectedPath |])

        // Selecting an item reveals it: the directories above it with loaded children expand.
        React.useEffect (
            (fun () ->
                if not isExpansionControlled && not selectedPath.IsEmpty then
                    let ancestorIds =
                        selectedPath
                        |> List.take (selectedPath.Length - 1)
                        |> List.choose (fun item -> if item.Children.IsSome then Some item.Id else None)
                        |> Set.ofList

                    if not ancestorIds.IsEmpty then
                        dispatch (FileExplorerLogic.ExpandMany ancestorIds)
            ),
            [| box selectedId; box (not selectedPath.IsEmpty) |]
        )

        let currentLatest: FileExplorerTypes.Latest = {
            Rows = rows
            ExpandedIds = expandedIds
            IsExpansionControlled = isExpansionControlled
            IsSelectionControlled = isSelectionControlled
            OnItemClick = onItemClick
            OnDirectoryExpansionChange = onDirectoryExpansionChange
            OnExpandedIdsChange = onExpandedIdsChange
            GetItemIconClass = getItemIconClass
            GetItemActions = getItemActions
            GetItemStatusAction = getItemStatusAction
            CanCreateItem = canCreateItem
            OnCreateItem = onCreateItem
            CanDeleteItem = canDeleteItem
            OnDeleteItem = onDeleteItem
        }

        // Handlers read the props of the latest committed render. The ref is updated after commit,
        // never during render, so a discarded render cannot leak into an event handler.
        let latest = React.useRef currentLatest
        React.useLayoutEffect (fun () -> latest.current <- currentLatest)

        let findRowItem (itemId: string) =
            latest.current.Rows
            |> Array.tryFind (fun row -> row.Id = itemId)
            |> Option.map _.Item

        let setExpandedById =
            React.useCallback (
                (fun (itemId: string) (willExpand: bool) ->
                    let current = latest.current
                    let isExpanded = current.ExpandedIds.Contains itemId

                    if isExpanded <> willExpand then
                        let next =
                            if willExpand then
                                current.ExpandedIds.Add itemId
                            else
                                current.ExpandedIds.Remove itemId

                        if not current.IsExpansionControlled then
                            dispatch (FileExplorerLogic.SetExpanded(itemId, willExpand))

                        current.OnExpandedIdsChange |> Option.iter (fun fn -> fn next)

                        match findRowItem itemId, current.OnDirectoryExpansionChange with
                        | Some item, Some fn -> fn item willExpand
                        | _ -> ()
                ),
                [||]
            )

        let selectItemById =
            React.useCallback (
                (fun (itemId: string) ->
                    match findRowItem itemId with
                    | Some item ->
                        if not latest.current.IsSelectionControlled then
                            dispatch (FileExplorerLogic.SelectItem itemId)

                        latest.current.OnItemClick |> Option.iter (fun fn -> fn item)
                    | None -> ()
                ),
                [||]
            )

        let onRowClick =
            React.useCallback (
                (fun (itemId: string) ->
                    match findRowItem itemId with
                    | Some item ->
                        let willExpand =
                            FileExplorerLogic.canExpandDirectory item
                            && not (latest.current.ExpandedIds.Contains itemId)

                        if FileExplorerLogic.canExpandDirectory item then
                            setExpandedById itemId willExpand

                        selectItemById itemId
                    | None -> ()
                ),
                [||]
            )

        let hasCreateHandler = onCreateItem.IsSome
        let hasDeleteHandler = onDeleteItem.IsSome

        let rowHandlers: TreeRowHandlers =
            React.useMemo (
                (fun () -> {
                    GetItemIconClass = fun item -> latest.current.GetItemIconClass item
                    GetItemActions = fun item -> latest.current.GetItemActions item
                    GetItemStatusAction = fun item -> latest.current.GetItemStatusAction item
                    CanCreateItem = fun item -> latest.current.CanCreateItem item
                    OnCreateItem =
                        if hasCreateHandler then
                            Some(fun item -> latest.current.OnCreateItem |> Option.iter (fun fn -> fn item))
                        else
                            None
                    CanDeleteItem = fun item -> latest.current.CanDeleteItem item
                    OnDeleteItem =
                        if hasDeleteHandler then
                            Some(fun item -> latest.current.OnDeleteItem |> Option.iter (fun fn -> fn item))
                        else
                            None
                    OnRowClick = onRowClick
                }),
                [|
                    box hasCreateHandler
                    box hasDeleteHandler
                    yield! rowFunctionIdentities
                |]
            )

        let virtualizer =
            Virtual.useVirtualizer (
                count = rows.Length,
                getScrollElement = (fun () -> scrollRef.current),
                estimateSize = (fun _ -> TreeRow.RowHeight),
                overscan = 12,
                getItemKey =
                    (fun index ->
                        if index < rows.Length then
                            rows.[index].Id
                        else
                            string index
                    )
            )

        // The first render has no measured items yet. Rendering the first rows then keeps the tree
        // visible before the scroll element reports its size.
        let virtualRanges =
            let measured = virtualizer.getVirtualItems ()

            if measured.Length = 0 && rows.Length > 0 then
                let isAtTop =
                    scrollRef.current
                    |> Option.map (fun element -> element.scrollTop = 0.0)
                    |> Option.defaultValue true

                if isAtTop then
                    [| 0 .. min (rows.Length - 1) 12 |]
                    |> Array.map (fun index -> index, index * TreeRow.RowHeight)
                else
                    [||]
            else
                measured |> Array.map (fun item -> item.index, item.start)

        // A focused row that leaves the virtual window unmounts, and the browser drops the focus to the body.
        // The tree element takes the focus instead, so keyboard users stay inside the tree. A focus that already
        // moved to another element stays there.
        React.useEffect (
            (fun () ->
                match focusedRowId.current with
                | Some id when
                    not (
                        virtualRanges
                        |> Array.exists (fun (index, _) -> index < rows.Length && rows.[index].Id = id)
                    )
                    ->
                    let active = Browser.Dom.document.activeElement

                    if isNull active || active = (Browser.Dom.document.body :> Browser.Types.Element) then
                        treeRef.current |> Option.iter FileExplorerHelper.focusWithoutScroll

                    focusedRowId.current <- None
                | _ -> ()
            ),
            [| box virtualRanges |]
        )

        let spacerTop =
            if virtualRanges.Length = 0 then
                0
            else
                snd virtualRanges.[0]

        let spacerBottom =
            if virtualRanges.Length = 0 then
                0
            else
                let lastEnd = snd virtualRanges.[virtualRanges.Length - 1] + TreeRow.RowHeight
                max 0 (virtualizer.getTotalSize () - lastEnd)

        let selectedIndex =
            React.useMemo (
                (fun () ->
                    selectedPropId
                    |> Option.bind (fun id -> rows |> Array.tryFindIndex (fun row -> row.Id = id))
                    |> Option.defaultValue -1
                ),
                [| box rows; box selectedPropId |]
            )

        // A changed selectedItemId scrolls its row into view once the row is part of the visible rows.
        let lastScrolledId = React.useRef (None: string option)

        React.useEffect (
            (fun () ->
                match selectedPropId with
                | Some id when selectedIndex >= 0 && lastScrolledId.current <> Some id ->
                    lastScrolledId.current <- Some id
                    virtualizer.scrollToIndex selectedIndex
                | Some _ -> ()
                | None -> lastScrolledId.current <- None
            ),
            [| box selectedPropId; box selectedIndex |]
        )

        // A reveal request scrolls to its row once the row is among the visible rows. The row takes the focus once
        // it is drawn, which can be a render after the scroll. onRevealDone then tells the owner, which drops the
        // request, so a later mount of the explorer does not focus the row again.
        let handledRevealToken = React.useRef (None: int option)
        let pendingFocus = React.useRef (None: FileExplorerRevealRequest option)
        let onRevealDoneRef = React.useRef onRevealDone
        onRevealDoneRef.current <- onRevealDone

        React.useEffect (
            (fun () ->
                match revealRequest with
                | Some request when handledRevealToken.current <> Some request.Token ->
                    match rows |> Array.tryFindIndex (fun row -> row.Id = request.ItemId) with
                    | Some index ->
                        handledRevealToken.current <- Some request.Token
                        pendingFocus.current <- Some request
                        virtualizer.scrollToIndex index
                    | None -> ()
                | _ -> ()
            ),
            [| box revealRequest; box rows |]
        )

        React.useEffect (fun () ->
            match pendingFocus.current, treeRef.current with
            | Some request, Some tree ->
                match FileExplorerHelper.tryFindRowButton tree request.ItemId with
                | Some button ->
                    pendingFocus.current <- None
                    FileExplorerHelper.focusWithoutScroll button
                    onRevealDoneRef.current |> Option.iter (fun notify -> notify request)
                | None -> ()
            | _ -> ()
        )

        let scrollContainerClassName =
            if truncateOverflowingItemNames then
                "swt:w-full swt:min-w-0 swt:overflow-x-hidden"
            elif delegateHorizontalScrollToParent then
                "swt:w-max swt:min-w-full"
            else
                "swt:w-full swt:overflow-x-auto"

        let listClassName =
            if truncateOverflowingItemNames then
                "swt:w-full swt:min-w-0"
            else
                "swt:w-full swt:min-w-max"

        let menuItemsFor (item: FileItem) =
            FileExplorerHelper.getContextMenuItems
                item
                (expandedIds.Contains item.Id)
                (fun item -> selectItemById item.Id)
                onContextMenu
                getCopyPath
                getCopyRelativePath
                onCopyPathError
                includeDefaultContextMenuItems
                (fun item willExpand -> setExpandedById item.Id willExpand)
                onRefreshDirectory

        let contextMenu =
            Arcitisa.Components.Primitive.ContextMenu.ContextMenu.ContextMenu(
                (fun data ->
                    data
                    |> unbox<FileItem>
                    |> menuItemsFor
                    |> List.map (fun x -> x.ToPrimitiveContextMenuItem())
                ),
                ref = containerRef,
                onSpawn =
                    (fun e ->
                        let trigger =
                            e
                            |> FileExplorerHelper.tryGetEventTargetElement
                            |> Option.bind (fun target -> target.closest ("[data-file-item-id]"))

                        match trigger, containerRef.current with
                        | Some trigger, Some container when container.contains (trigger) ->
                            let itemId = trigger.getAttribute "data-file-item-id"

                            match findRowItem itemId with
                            | Some item ->
                                if List.isEmpty (menuItemsFor item) then
                                    None
                                else
                                    Some(box item)
                            | None -> None
                        | _ -> None
                    )
            )

        Html.div [
            prop.ref containerRef
            prop.className "swt:w-full swt:h-full swt:min-h-0"
            prop.children [
                Html.div [
                    prop.ref scrollRef
                    prop.testId "file-explorer-scroll-container"
                    prop.className [
                        scrollContainerClassName
                        "swt:h-full swt:min-h-0 swt:overflow-y-auto"
                    ]
                    prop.children [
                        Html.div [
                            prop.testId "file-explorer-container"
                            prop.ref treeRef
                            prop.role "tree"
                            prop.tabIndex -1
                            prop.ariaLabel ariaLabel

                            prop.onFocus (fun event ->
                                let target = event.target :?> Browser.Types.HTMLElement

                                match target.closest ("[data-file-item-id]") with
                                | Some row -> focusedRowId.current <- Some(row.getAttribute "data-file-item-id")
                                | None -> ()
                            )

                            prop.onBlur (fun event ->
                                let next = event.relatedTarget

                                // Focus that moves to an element outside the tree ends the tracking. A blur without
                                // a target (click on empty space, removal of the row) keeps the last row.
                                let movedOutside =
                                    not (isNull next)
                                    && (
                                        match containerRef.current with
                                        | Some container -> not (container.contains (next :?> Browser.Types.Node))
                                        | None -> true
                                    )

                                if movedOutside then
                                    focusedRowId.current <- None
                                elif isNull next then
                                    // A click on content outside the tree also blurs without a target. The row stays
                                    // tracked only when it is gone by the end of the task, which means it was removed.
                                    let blurred = event.target :?> Browser.Types.HTMLElement

                                    Browser.Dom.window.setTimeout (
                                        (fun () ->
                                            let active = Browser.Dom.document.activeElement

                                            if
                                                Browser.Dom.document.body.contains (blurred :> Browser.Types.Node)
                                                && (isNull active
                                                    || active = (Browser.Dom.document.body :> Browser.Types.Element))
                                            then
                                                focusedRowId.current <- None
                                        ),
                                        0
                                    )
                                    |> ignore
                            )
                            prop.className listClassName
                            prop.style [
                                style.paddingTop spacerTop
                                style.paddingBottom spacerBottom
                            ]
                            prop.children [
                                for (index, _) in virtualRanges do
                                    if index < rows.Length then
                                        let row = rows.[index]

                                        React.memoRender (
                                            TreeRow.Render,
                                            {
                                                Row = row
                                                IsSelected = (selectedId = Some row.Id)
                                                IsHighlighted = highlightedIds.Contains row.Id
                                                IsExpanded = expandedIds.Contains row.Id
                                                Handlers = rowHandlers
                                                TruncateNames = truncateOverflowingItemNames
                                            },
                                            withKey = (fun props -> props.Row.Id)
                                        )
                            ]
                        ]
                    ]
                ]
                contextMenu
            ]
        ]




module FileExplorerExample =
    [<ReactComponent>]
    let Example () =
        let initialItems: FileItem list = [
            FileTree.createFile "resume.pdf" None FileItemIcon.Document
            {
                FileTree.createFolder "My Files" None FileItemIcon.Folder with
                    IsExpanded = false
                    IsLFS = Some true
                    Downloaded = Some false
                    SizeFormatted = Some "2 KB"
                    Children =
                        Some [
                            FileTree.createFile "Project-final.psd" None FileItemIcon.Document
                            |> fun file -> {
                                file with
                                    IsLFS = Some true
                                    Downloaded = Some true
                                    SizeFormatted = Some "6 MB"
                            }
                            {
                                FileTree.createFolder "Subfolder" None FileItemIcon.Folder with
                                    IsExpanded = false
                                    Children =
                                        Some [
                                            FileTree.createFile "nested-file-1.txt" None FileItemIcon.Document
                                            FileTree.createFile "nested-file-2.md" None FileItemIcon.Document
                                            {
                                                FileTree.createFolder "NestedFolder" None FileItemIcon.Folder with
                                                    IsExpanded = false
                                                    Children =
                                                        Some [
                                                            FileTree.createFile
                                                                "Project-2-final.psd"
                                                                None
                                                                FileItemIcon.Document
                                                            FileTree.createFile
                                                                "Project-3-final.psd"
                                                                None
                                                                FileItemIcon.Document
                                                        ]
                                            }
                                        ]
                            }
                        ]
            }
            {
                FileTree.createFolder "Empty Folder" None FileItemIcon.Folder with
                    IsExpanded = false
                    Children = Some []
            }
            FileTree.createFile "notes.txt" None FileItemIcon.Document
        ]

        let handleItemClick (item: FileItem) =
            Browser.Dom.console.log ("Clicked:", item.Name)

        let handleContextMenu (item: FileItem) = [
            ContextMenuItem.create
                "Rename"
                "swt:fluent--rename-24-regular"
                (fun () -> Browser.Dom.console.log ("Rename", item.Name))
            ContextMenuItem.create
                "Delete"
                "swt:fluent--delete-24-regular"
                (fun () -> Browser.Dom.console.log ("Delete", item.Name))
        ]

        Html.div [
            prop.className "swt:p-4"
            prop.children [
                Html.h2 [
                    prop.className "swt:text-2xl swt:font-bold swt:mb-4"
                    prop.text "File Explorer Demo"
                ]
                FileExplorer.FileExplorer(
                    initialItems = initialItems,
                    onItemClick = handleItemClick,
                    onContextMenu = handleContextMenu
                )
            ]
        ]
