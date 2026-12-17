import React from "react";
import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fireEvent, fn, userEvent, waitFor, within } from "storybook/test";
import { ActionButton, Main as GitSidebarComponent } from "./GitSidebar.fs.js";
import { okResult } from "../../Util/Interop.fs.js";

const noop = () => {};
const noopWithArg = (_arg: unknown) => {};
const noopWithMessage = (_message: string) => {};
const noopWithSelection = (_request: unknown) => {};
const noopWithPaths = (_paths: string[]) => {};
const noopWithBranch = (_branchName: string) => {};
const noopWithThreshold = (_thresholdMb: number) => {};
const noopWithDownloadPreference = (_downloadLargeFiles: boolean) => {};
const noopOpenRemoteRepository = () => {};
const cancelOperationSpy = fn();
const noopSelectChange = (_change: unknown) =>
  Promise.resolve(okResult<void, string>(undefined));

const baseCallbacks = {
  OnRefresh: noop,
  OnFetch: noop,
  OnPush: noop,
  OnUpdateFromOnline: noop,
  OnPrimarySaveSelection: noopWithSelection,
  OnPrimarySaveAll: noopWithMessage,
  OnCommitSelection: noopWithSelection,
  OnCommitAll: noopWithMessage,
  OnDiscardSelection: noopWithPaths,
  OnConfirmPendingRemoteAction: noop,
  OnCancelPendingRemoteAction: noop,
  OnSaveDownloadLargeFiles: noopWithDownloadPreference,
  OnSaveLfsAutoTrackThreshold: noopWithThreshold,
  OnSaveDiffIndexingLimit: noopWithThreshold,
  OnCreateBranch: noopWithArg,
  OnSwitchBranch: noopWithBranch,
  OnSelectChange: noopSelectChange,
  OnPruneLfsCache: noop,
  OnDedupLfsStorage: noop,
  OnCancelOperation: noop,
};

const buildCallbacks = (
  overrides: Partial<typeof baseCallbacks> = {},
) => ({
  ...baseCallbacks,
  ...overrides,
});

const buildBusyRunStatus = (notice: string) => ({
  // Fable DU: GitSidebarRunStatus.Busy
  tag: 1,
  fields: [notice],
});

const buildProgressRunStatus = (progress: {
  Method?: string;
  Stage?: string;
  ProgressPercent?: number;
}) => ({
  // Fable DU: GitSidebarRunStatus.Progress
  tag: 2,
  fields: [progress],
});

const baseStatus = {
  CurrentBranch: "feature/git-sidebar",
  TrackingBranch: "origin/feature/git-sidebar",
  Ahead: 2,
  Behind: 1,
  IsClean: false,
  IsMergeInProgress: false,
};

const branchOptions = [
  {
    RefName: "feature/git-sidebar",
    DisplayLabel: "feature/git-sidebar",
    Kind: "Local",
    IsCurrent: true,
    IsTracking: false,
  },
  {
    RefName: "main",
    DisplayLabel: "main",
    Kind: "Local",
    IsCurrent: false,
    IsTracking: false,
  },
  {
    RefName: "origin/main",
    DisplayLabel: "origin/main",
    Kind: "Remote",
    IsCurrent: false,
    IsTracking: true,
  },
] as const;

const changedFiles = [
  {
    Path: "README.md",
    OriginalPath: undefined,
    Kind: "Modified",
  },
  {
    Path: "assays/isa.assay.xlsx",
    OriginalPath: undefined,
    Kind: "Added",
  },
  {
    Path: "notes/protocol.md",
    OriginalPath: "notes/protocol-draft.md",
    Kind: "Renamed",
  },
] as const;

const conflictedFiles = [
  ...changedFiles,
  {
    Path: "studies/s-study-01/protocol.md",
    OriginalPath: undefined,
    Kind: "Conflicted",
  },
] as const;

const largeChangedFiles = Array.from({ length: 400 }, (_, index) => ({
  Path: `src/file-${String(index).padStart(3, "0")}.txt`,
  OriginalPath: undefined,
  Kind: "Modified",
}));

function StatefulSidebar(
  props: React.ComponentProps<typeof GitSidebarComponent>,
) {
  const [selectedFile, setSelectedFile] = React.useState<string | undefined>(
    props.selectedFile,
  );

  return (
    <GitSidebarComponent
      {...props}
      selectedFile={selectedFile}
      callbacks={{
        ...props.callbacks,
        OnSelectChange: (change) => {
          setSelectedFile(change.Path);
          return props.callbacks.OnSelectChange(change);
        },
      }}
    />
  );
}

const meta = {
  title: "Page Components/GitSidebar",
  component: GitSidebarComponent,
  tags: ["autodocs"],
  parameters: {
    layout: "fullscreen",
  },
  decorators: [
    (Story) => (
      <div className="swt:h-[760px] swt:w-[340px] swt:bg-base-200 swt:p-4">
        <Story />
      </div>
    ),
  ],
  render: (args) => <StatefulSidebar {...args} />,
} satisfies Meta<typeof GitSidebarComponent>;

export default meta;
type Story = StoryObj<typeof meta>;

export const CleanRepo: Story = {
  args: {
    status: {
      ...baseStatus,
      IsClean: true,
      Ahead: 0,
      Behind: 0,
    },
    changedFiles: [],
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebar")).toHaveTextContent(
      "Your repository is in sync.",
    );
  },
};

export const CleanRepoWithoutUpstream: Story = {
  args: {
    status: {
      ...baseStatus,
      TrackingBranch: undefined,
      IsClean: true,
      Ahead: 0,
      Behind: 0,
    },
    changedFiles: [],
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebar")).toHaveTextContent(
      "No changed files.",
    );
    await expect(canvas.getByTestId("GitSidebar")).not.toHaveTextContent(
      "Your repository is in sync.",
    );
  },
};

export const NotPublishedYet: Story = {
  args: {
    status: {
      ...baseStatus,
      TrackingBranch: undefined,
      IsClean: true,
      Ahead: 0,
      Behind: 0,
    },
    changedFiles: [],
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
    hasRemote: false,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebar")).toHaveTextContent(
      "Not published yet. Save to create the online ARC.",
    );
  },
};

export const ChangedFiles: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    selectedFile: "README.md",
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebarChangeName-1")).toHaveTextContent("isa.assay.xlsx");
    await expect(canvas.getByTestId("GitSidebarChangeDirectory-1")).toHaveTextContent("assays");
    await expect(canvas.queryByTestId("GitSidebarChangeDirectory-0")).toBeNull();
    await expect(canvas.getByTestId("GitSidebarChangeRow-1").offsetHeight).toBe(
      canvas.getByTestId("GitSidebarChangeRow-0").offsetHeight,
    );
    await expect(canvas.getByTestId("GitSidebarChangeRenamedFrom-2")).toHaveAttribute(
      "title",
      "notes/protocol-draft.md",
    );
    await expect(canvas.getByTestId("GitSidebarAheadCount")).toHaveTextContent(/^2$/);
    await expect(canvas.getByTestId("GitSidebarBehindCount")).toHaveTextContent(/^1$/);
    await expect(
      canvas.getByTestId("GitSidebarChangedFilesVirtualContent"),
    ).toBeInTheDocument();
  },
};

export const MarkedSelectionWithoutLastClickedHighlight: Story = {
  render: (args) => <StatefulSidebar {...args} />,
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    selectedFile: "README.md",
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);

    await expect(canvas.getByTestId("GitSidebarChangeRow-0")).not.toHaveClass("swt:border-primary/40");
    await expect(canvas.getByTestId("GitSidebarChangeRow-0")).not.toHaveClass("swt:bg-primary/5");

    await userEvent.click(canvas.getByTestId("GitSidebarChangeRow-1"));
    await expect(canvas.getByTestId("GitSidebarChangeRow-1")).toHaveClass("swt:border-success/40");
    await expect(canvas.getByTestId("GitSidebarChangeRow-1")).toHaveClass("swt:bg-success/10");

    await userEvent.click(canvas.getByTestId("GitSidebarChangeRow-0"));
    await expect(canvas.getByTestId("GitSidebarChangeRow-0")).toHaveClass("swt:border-success/40");
    await expect(canvas.getByTestId("GitSidebarChangeRow-1")).not.toHaveClass("swt:border-success/40");
    await expect(canvas.getByTestId("GitSidebarChangeRow-1")).not.toHaveClass("swt:bg-success/10");
  },
};

export const SlowOpenDoesNotGreyRows: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks({
      OnSelectChange: () =>
        new Promise((resolve) => {
          window.setTimeout(() => resolve(okResult<void, string>(undefined)), 250);
        }),
    }),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);

    await userEvent.click(canvas.getByTestId("GitSidebarChangeRow-0"));
    await expect(canvas.getByTestId("GitSidebarChangeRow-0")).not.toHaveClass("swt:opacity-60");
    await expect(canvas.getByTestId("GitSidebarChangeRow-1")).not.toHaveClass("swt:opacity-60");
  },
};

export const AdvancedActions: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
    remoteRepositoryWebUrl: "https://git.example.org/plant-lab/drought-arc",
    onOpenRemoteRepository: noopOpenRemoteRepository,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebarOpenRemoteRepositoryButton")).toBeEnabled();
    await expect(canvas.getByTestId("GitSidebarPullButton")).toBeEnabled();
    await expect(canvas.getByTestId("GitSidebarPushButton")).toBeEnabled();
    await userEvent.click(canvas.getByTestId("GitSidebarAdvancedActionsButton"));
    await expect(canvas.getByTestId("GitSidebarAdvancedActionsButton")).toHaveClass("swt:btn-primary");
    await expect(canvas.getByTestId("GitSidebarAdvancedActionsDivider")).toBeInTheDocument();
    await expect(canvas.queryByTestId("GitSidebarSyncButton")).toBeNull();
    await expect(canvas.getByTestId("GitSidebarFetchButton")).toBeInTheDocument();
    await expect(canvas.getByTestId("GitSidebarLfsPruneButton")).toBeVisible();
    await expect(canvas.getByTestId("GitSidebarLfsDedupButton")).toBeVisible();
    const downloadLargeFilesCheckbox = canvas.getByTestId("GitSidebarDownloadLargeFilesCheckbox");
    const lfsThresholdInput = canvas.getByTestId("GitSidebarLfsThresholdInput");

    await expect(downloadLargeFilesCheckbox).toBeChecked();
    await expect(lfsThresholdInput).toHaveValue(1);
    await expect(
      Boolean(
        downloadLargeFilesCheckbox.compareDocumentPosition(lfsThresholdInput) &
          Node.DOCUMENT_POSITION_FOLLOWING,
      ),
    ).toBe(true);
  },
};

export const ResponsiveActionLabels: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);

    await expect(canvas.getByTestId("GitSidebarPullButtonLabel")).toHaveClass("swt:truncate");
    await expect(canvas.getByTestId("GitSidebarPullButtonLabel")).toHaveClass(
      "swt:@max-3xs/gitSidebar:sr-only",
    );
  },
};

export const ConflictsPresent: Story = {
  args: {
    status: {
      ...baseStatus,
      IsMergeInProgress: true,
    },
    changedFiles: [
      conflictedFiles[3],
      conflictedFiles[0],
      conflictedFiles[1],
      conflictedFiles[2],
      {
        Path: "README.md",
        OriginalPath: undefined,
        Kind: "Modified",
      },
    ],
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebarMergeBanner")).toHaveTextContent(
      "Resolve all conflicted files before pushing.",
    );
    await expect(canvasElement.querySelectorAll("[data-testid^='GitSidebarChangeRow-']")).toHaveLength(5);
    await expect(canvas.getByTestId("GitSidebarChangeStatusIcon-0")).toBeInTheDocument();
    await expect(canvas.queryByTestId("GitSidebarDiscardChangeButton-0")).toBeNull();
    await expect(canvas.getByTestId("GitSidebarSaveAllButton")).toBeDisabled();
    await expect(canvas.getByTestId("GitSidebarUploadRightAwayCheckbox")).toBeDisabled();
    await userEvent.click(canvas.getByTestId("GitSidebarChangeRow-0"));
    fireEvent.click(canvas.getByTestId("GitSidebarChangeRow-4"), { ctrlKey: true });
    await expect(canvas.getByTestId("GitSidebarDiscardChangeButton-4")).toHaveAttribute(
      "aria-label",
      "Discard change",
    );
  },
};

export const LargeChangedSet: Story = {
  args: {
    status: baseStatus,
    changedFiles: largeChangedFiles,
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebar")).toHaveTextContent("400 files");
    await expect(
      canvas.getByTestId("GitSidebarChangedFilesVirtualContent"),
    ).toBeInTheDocument();
    await expect(canvas.getByTestId("GitSidebarChangeRow-0")).toBeInTheDocument();
    await expect(canvas.queryByTestId("GitSidebarChangeRow-399")).toBeNull();
    const scrollContainer = canvas.getByTestId(
      "GitSidebarChangedFilesScrollContainer",
    ) as HTMLElement;
    const maxScrollTop =
      scrollContainer.scrollHeight - scrollContainer.clientHeight;
    scrollContainer.scrollTop = maxScrollTop;
    await fireEvent.scroll(scrollContainer, {
      target: { scrollTop: maxScrollTop },
    });
    await expect(
      await canvas.findByTestId("GitSidebarChangeRow-399"),
    ).toBeInTheDocument();
  },
};

export const DeletedFile: Story = {
  args: {
    status: baseStatus,
    changedFiles: [
      {
        Path: "obsolete.md",
        OriginalPath: undefined,
        Kind: "Deleted",
      },
    ],
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebarChangeStatusIcon-0")).toHaveClass("swt:text-error");
  },
};

export const ChangeStatusIconColors: Story = {
  args: {
    status: baseStatus,
    changedFiles: [
      {
        Path: "new-file.md",
        OriginalPath: undefined,
        Kind: "Added",
      },
      {
        Path: "changed-file.md",
        OriginalPath: undefined,
        Kind: "Modified",
      },
      {
        Path: "deleted-file.md",
        OriginalPath: undefined,
        Kind: "Deleted",
      },
    ],
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);

    await expect(canvas.getByTestId("GitSidebarChangeStatusIcon-0")).toHaveClass("swt:text-success");
    await expect(canvas.getByTestId("GitSidebarChangeStatusIcon-1")).toHaveClass("swt:text-warning");
    await expect(canvas.getByTestId("GitSidebarChangeStatusIcon-2")).toHaveClass("swt:text-error");
  },
};

export const LongWrappedFile: Story = {
  args: {
    status: baseStatus,
    changedFiles: [
      {
        Path: "src/very/long/path/that/wraps/in/the/sidebar/and/needs/a/fixed/status/icon.txt",
        OriginalPath: undefined,
        Kind: "Modified",
      },
    ],
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebarChangeRow-0")).toHaveClass("swt:items-center");
    await expect(canvas.getByTestId("GitSidebarChangeRow-0")).toHaveAttribute(
      "title",
      "src/very/long/path/that/wraps/in/the/sidebar/and/needs/a/fixed/status/icon.txt",
    );
    await expect(canvas.getByTestId("GitSidebarChangeName-0")).toHaveTextContent("icon.txt");
    await expect(canvas.getByTestId("GitSidebarChangeStatusSlot-0")).toHaveClass("swt:shrink-0");
    await expect(canvas.getByTestId("GitSidebarChangeStatusSlot-0")).toHaveClass("swt:self-center");
  },
};

const discardSelectionSpy = fn();

export const HoverDiscardChange: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks({
      OnDiscardSelection: discardSelectionSpy,
    }),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    discardSelectionSpy.mockClear();
    const canvas = within(canvasElement);

    const row = canvas.getByTestId("GitSidebarChangeRow-0");
    await expect(row).toHaveClass("swt:items-center");
    await expect(row).toHaveClass("swt:min-h-6");

    await userEvent.hover(row);
    await expect(canvas.getByTestId("GitSidebarDiscardChangeButton-0")).toBeInTheDocument();
    await expect(canvas.getByTestId("GitSidebarDiscardChangeButton-0")).toHaveClass("swt:opacity-0");
    await expect(canvas.getByTestId("GitSidebarDiscardChangeButton-0")).toHaveClass(
      "swt:group-hover:opacity-100",
    );

    await userEvent.click(canvas.getByTestId("GitSidebarDiscardChangeButton-0"));
    await expect(discardSelectionSpy).toHaveBeenCalledWith(["README.md"]);
  },
};

export const BusyProgressState: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    runStatus: buildProgressRunStatus({
      Method: "pull",
      Stage: "Receiving objects",
      ProgressPercent: 54,
    }),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebarProgressNotice")).toHaveTextContent(
      "pull | Receiving objects | 54%",
    );
    await expect(canvas.getByTestId("GitSidebarProgressBar")).toBeInTheDocument();
    const fillBar = canvas.getByTestId("GitSidebarProgressBar").firstElementChild;
    await expect(fillBar).toHaveAttribute("style", expect.stringContaining("width: 54%"));
    const sourceControlTitle = canvas.getByTestId("GitSidebarTitle");
    const trackingInfo = canvas.getByText("Tracking origin/feature/git-sidebar");
    expect(
      sourceControlTitle.compareDocumentPosition(canvas.getByTestId("GitSidebarProgressNotice")) &
        Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
    expect(
      canvas.getByTestId("GitSidebarProgressNotice").compareDocumentPosition(trackingInfo) &
        Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
  },
};

export const CancelableUploadProgressState: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    runStatus: buildProgressRunStatus({
      Method: "lfs",
      Stage: "Uploading Git LFS objects",
    }),
    callbacks: buildCallbacks({
      OnCancelOperation: cancelOperationSpy,
    }),
    canCancelOperation: true,
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    cancelOperationSpy.mockClear();
    const canvas = within(canvasElement);

    const cancelButton = canvas.getByTestId("GitSidebarCancelOperationButton");

    await userEvent.click(cancelButton);
    await expect(cancelOperationSpy).toHaveBeenCalledTimes(1);
  },
};

export const ClonePhaseProgressState: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    runStatus: buildProgressRunStatus({
      Method: "clone",
      Stage: "Preparing clone",
    }),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebarProgressNotice")).toHaveTextContent(
      "clone | Preparing clone",
    );
    await expect(canvas.queryByTestId("GitSidebarProgressBar")).not.toBeInTheDocument();
  },
};

export const BusyNoticeState: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    runStatus: buildBusyRunStatus("Pulling from origin/main"),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebarProgressNotice")).toHaveTextContent(
      "Pulling from origin/main",
    );
  },
};

const waitingHeadline = "Waits for downloading raw-data to finish";
const backgroundActivities = [
  { Label: "Downloading raw-data", Detail: "5/12 45%", ProgressPercent: 41.7, Log: undefined },
  { Label: "Freeing notes.bin", Detail: undefined, ProgressPercent: undefined, Log: undefined },
];

export const WaitingForBackgroundActivity: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    runStatus: buildBusyRunStatus("Committing all changes"),
    backgroundActivities,
    busyHeadlineOverride: waitingHeadline,
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebarBusyHeadline")).toHaveTextContent(
      waitingHeadline,
    );
    const background = canvas.getByTestId("GitSidebarBackgroundActivity");
    await expect(background).toHaveTextContent("Downloading raw-data | 5/12 45%");
    await expect(background).toHaveTextContent("Freeing notes.bin");
    await expect(canvas.getByTestId("GitSidebarBackgroundActivityBar-0")).toBeInTheDocument();
    await expect(canvas.queryByTestId("GitSidebarBackgroundActivityBar-1")).not.toBeInTheDocument();
  },
};

const pullSteps = [
  { Label: "Fetching online changes", Detail: undefined, Percent: undefined, IsCurrent: false },
  { Label: "Merging online changes", Detail: undefined, Percent: undefined, IsCurrent: false },
  {
    Label: "Downloading large files",
    Detail: "Downloading LFS objects (2/6), 524 KB",
    Percent: 33,
    IsCurrent: true,
  },
];

const pullLogLines = [
  { Kind: "command", Text: "git fetch origin" },
  { Kind: "stderr", Text: "From https://datahub.example.org/arc" },
  { Kind: "stderr", Text: "Receiving objects: 100% (18/18), done." },
  { Kind: "command", Text: "git merge origin/main" },
  { Kind: "notice", Text: "Already up to date with the tracked branch." },
  { Kind: "command", Text: "git lfs fetch origin main" },
  { Kind: "stdout", Text: "Downloading LFS objects: 33% (2/6), 524 KB | 121 KB/s" },
];

const buildPullProgress = () =>
  buildProgressRunStatus({
    Method: "pull",
    Stage: "Downloading LFS objects (2/6), 524 KB",
    ProgressPercent: 33,
  });

export const PullWithStepsAndLogs: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    runStatus: buildPullProgress(),
    operationSteps: pullSteps,
    operationLog: { Lines: pullLogLines, Omitted: 0 },
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);

    await expect(canvas.getAllByTestId(/^GitSidebarStep-/)).toHaveLength(3);
    await expect(canvas.getByTestId("GitSidebarStepDetail-2")).toHaveTextContent(
      "Downloading LFS objects (2/6), 524 KB",
    );

    await expect(canvas.queryByTestId("GitSidebarLogPanel")).not.toBeInTheDocument();
    await expect(canvas.queryByTestId("GitSidebarCopyLogs")).not.toBeInTheDocument();
    await userEvent.click(canvas.getByTestId("GitSidebarShowLogs"));
    await expect(canvas.getByTestId("GitSidebarCopyLogs")).toBeInTheDocument();

    const panel = canvas.getByTestId("GitSidebarLogPanel");
    await expect(panel).toHaveTextContent("$ git fetch origin");
    await expect(panel).toHaveTextContent("Receiving objects: 100% (18/18), done.");
    await expect(canvas.queryByTestId("GitSidebarLogPanelOmitted-0")).not.toBeInTheDocument();

    await userEvent.click(canvas.getByTestId("GitSidebarShowLogs"));
    await expect(canvas.queryByTestId("GitSidebarLogPanel")).not.toBeInTheDocument();
  },
};

export const PullWithOmittedLogLines: Story = {
  args: {
    ...PullWithStepsAndLogs.args,
    operationLog: { Lines: pullLogLines, Omitted: 1342 },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);

    await userEvent.click(canvas.getByTestId("GitSidebarShowLogs"));

    const panel = canvas.getByTestId("GitSidebarLogPanel");
    await expect(canvas.getByTestId("GitSidebarLogPanelOmitted-0")).toHaveTextContent("1342");
    await expect(panel.firstElementChild?.firstElementChild).toBe(
      canvas.getByTestId("GitSidebarLogPanelOmitted-0"),
    );
  },
};

const longFetchLine =
  "git lfs fetch --include=" +
  Array.from({ length: 40 }, (_, index) => `/assays/assayA/dataset/big${index}.bin`).join(",") +
  " origin HEAD";

export const LongLogLinesScrollInsideTheNotice: Story = {
  args: {
    ...PullWithStepsAndLogs.args,
    operationLog: {
      Lines: [...pullLogLines, { Kind: "command", Text: longFetchLine }],
      Omitted: 0,
    },
    backgroundActivities: [
      {
        Label: "Downloading raw-data",
        Detail: "5/12 45%",
        ProgressPercent: 41.7,
        Log: { Lines: [{ Kind: "command", Text: longFetchLine }], Omitted: 0 },
      },
    ],
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);

    await userEvent.click(canvas.getByTestId("GitSidebarShowLogs"));
    await userEvent.click(canvas.getByTestId("GitSidebarBackgroundShowLogs"));

    const cases = [
      ["GitSidebarProgressNotice", "GitSidebarLogPanel"],
      ["GitSidebarBackgroundActivity", "GitSidebarBackgroundLogPanel"],
    ];

    for (const [noticeId, panelId] of cases) {
      const notice = canvas.getByTestId(noticeId);
      const panel = canvas.getByTestId(panelId);
      // The panel keeps the width of the notice and scrolls sideways for the long line.
      await expect(panel.getBoundingClientRect().right).toBeLessThanOrEqual(
        notice.getBoundingClientRect().right + 1,
      );
      await expect(panel.scrollWidth).toBeGreaterThan(panel.clientWidth);
      await expect(getComputedStyle(panel).overflowX).toBe("auto");
    }
  },
};

export const ProgressNoticeFollowsSidebarSize: Story = {
  args: {
    ...LongLogLinesScrollInsideTheNotice.args,
    backgroundActivities: undefined,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const wrapper = canvasElement.firstElementChild as HTMLElement;
    const root = canvasElement.querySelector('[class*="@container/gitSidebar"]') as HTMLElement;
    const settle = async () => {
      await new Promise(requestAnimationFrame);
      await new Promise(requestAnimationFrame);
    };

    try {
      for (const width of [240, 340, 520]) {
        wrapper.style.width = `${width}px`;
        await settle();

        const notice = canvas.getByTestId("GitSidebarProgressNotice");
        const noticeRect = notice.getBoundingClientRect();
        const rootRect = root.getBoundingClientRect();
        const foldedHeight = noticeRect.height;

        await expect(noticeRect.right).toBeLessThanOrEqual(rootRect.right + 1);
        await expect(noticeRect.width).toBeGreaterThanOrEqual(root.clientWidth - 40);
        await expect(root.scrollWidth).toBeLessThanOrEqual(root.clientWidth + 1);

        await expect(canvas.queryByTestId("GitSidebarCopyLogs")).not.toBeInTheDocument();
        await userEvent.click(canvas.getByTestId("GitSidebarShowLogs"));
        await settle();
        await expect(canvas.getByTestId("GitSidebarCopyLogs")).toBeInTheDocument();

        const openRect = notice.getBoundingClientRect();
        const panelRect = canvas.getByTestId("GitSidebarLogPanel").getBoundingClientRect();
        await expect(openRect.height).toBeGreaterThan(foldedHeight);
        await expect(Math.abs(openRect.width - noticeRect.width)).toBeLessThanOrEqual(1);
        await expect(panelRect.right).toBeLessThanOrEqual(openRect.right + 1);

        await userEvent.click(canvas.getByTestId("GitSidebarShowLogs"));
        await settle();
        await expect(canvas.queryByTestId("GitSidebarCopyLogs")).not.toBeInTheDocument();
        await expect(
          Math.abs(notice.getBoundingClientRect().height - foldedHeight),
        ).toBeLessThanOrEqual(1);
      }
    } finally {
      wrapper.style.width = "";
    }
  },
};

const lastLogTitle = "Committing all changes · demo-arc · 14:32";
const lastLogLines = [
  { Kind: "command", Text: "git add --all" },
  { Kind: "command", Text: "git commit -m \"Add measurements\"" },
  { Kind: "stderr", Text: "error: gpg failed to sign the data" },
  { Kind: "notice", Text: "The commit was not created." },
];

export const IdleWithLastLog: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    errorNotice: "Committing all changes failed.",
    lastLog: { Title: lastLogTitle, Log: { Lines: lastLogLines, Omitted: 0 } },
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);

    await expect(canvas.queryByTestId("GitSidebarLastLogPanel")).not.toBeInTheDocument();
    await userEvent.click(canvas.getByTestId("GitSidebarShowLastLog"));

    const panel = canvas.getByTestId("GitSidebarLastLogPanel");
    await expect(panel).toHaveTextContent(lastLogTitle);
    await expect(panel).toHaveTextContent("$ git add --all");
    await expect(panel).toHaveTextContent("error: gpg failed to sign the data");
    await expect(canvas.getByTestId("GitSidebarCopyLastLog")).toBeInTheDocument();

    await userEvent.click(canvas.getByTestId("GitSidebarShowLastLog"));
    await expect(canvas.queryByTestId("GitSidebarLastLogPanel")).not.toBeInTheDocument();
  },
};

export const CreateBranchModal: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const modal = within(document.body);
    await userEvent.click(canvas.getByTestId("GitSidebarAdvancedActionsButton"));
    await userEvent.click(canvas.getByTestId("GitSidebarCreateBranchButton"));
    const branchNameInput = await modal.findByTestId(
      "GitSidebarBranchNameInput",
    );
    await userEvent.type(
      branchNameInput,
      "feature/new-branch",
    );
    await expect(modal.getByTestId("GitSidebarStartPointSelect")).toHaveTextContent(
      "origin/main",
    );
  },
};

export const SwitchBranchModal: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const modal = within(document.body);
    await userEvent.click(canvas.getByTestId("GitSidebarAdvancedActionsButton"));
    await userEvent.click(canvas.getByTestId("GitSidebarSwitchBranchButton"));
    await expect(modal.getByTestId("GitSidebarSwitchBranchSelect")).toHaveTextContent(
      "main",
    );
    await expect(modal.getByTestId("GitSidebarSwitchBranchSelect")).toHaveTextContent(
      "origin/main",
    );
    await userEvent.click(modal.getByTestId("GitSidebarSwitchBranchSubmit"));
  },
};

export const AdditionalAdvancedAction: Story = {
  decorators: [
    (Story) => (
      <div className="swt:h-full swt:w-[200px]">
        <Story />
      </div>
    ),
  ],
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
    additionalAdvancedAction: (
      <ActionButton
        label="Switch DataHUB"
        iconClassName="swt:fluent--cloud-arrow-right-24-regular"
        isBusy={false}
        onClick={noop}
        testId="GitSidebarAdditionalAdvancedAction"
        tooltipText={"Switch DataHUB\nCopy the current branch and its history to a new private project under another account."}
      />
    ),
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(
      canvas.queryByTestId("GitSidebarAdditionalAdvancedAction"),
    ).not.toBeInTheDocument();
    await userEvent.click(canvas.getByTestId("GitSidebarAdvancedActionsButton"));
    const button = canvas.getByTestId("GitSidebarAdditionalAdvancedAction");
    await expect(button).toHaveAccessibleName("Switch DataHUB");
    const box = button.getBoundingClientRect();
    const hovered = document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2);
    await expect(hovered?.closest("[title]")?.getAttribute("title")).toContain("new private project");
  },
};

const submitPublishRenameSpy = fn();

const publishOwners = [
  { NamespaceId: undefined, Label: "carol (personal)", DisabledReason: undefined },
  { NamespaceId: 11, Label: "nfdi4plants/team-a", DisabledReason: undefined },
  {
    NamespaceId: 12,
    Label: "nfdi4plants/archive",
    DisabledReason: "You may not create projects in this group.",
  },
];

export const PublishOwnerPrompt: Story = {
  args: {
    status: baseStatus,
    changedFiles: [],
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
    hasRemote: false,
    publishRenamePrompt: {
      CurrentName: "My ARC",
      Message: "Choose where to create the DataHUB repository.",
      Owners: publishOwners,
      SelectedNamespaceId: undefined,
    },
    onSubmitPublishRename: submitPublishRenameSpy,
  },
  play: async () => {
    submitPublishRenameSpy.mockClear();
    const modal = within(document.body);

    await expect(await modal.findByTestId("GitSidebarPublishOwner-12")).toBeDisabled();
    await expect(modal.getByTestId("GitSidebarPublishOwnerReason-12")).toBeInTheDocument();
    await expect(modal.getByTestId("GitSidebarPublishOwner-12")).toHaveAccessibleDescription(
      "You may not create projects in this group.",
    );
    await expect(modal.getByTestId("GitSidebarPublishOwner-11")).toBeEnabled();
    await expect(modal.queryByTestId("GitSidebarPublishOwnerReason-11")).not.toBeInTheDocument();

    await expect(modal.getByTestId("GitSidebarPublishOwner-personal")).toBeChecked();
    await userEvent.click(modal.getByTestId("GitSidebarPublishRenameSubmit"));
    await waitFor(() => expect(submitPublishRenameSpy).toHaveBeenCalledTimes(1));
    await expect(submitPublishRenameSpy.mock.calls[0][0].Name).toBe("My ARC");
    await expect(submitPublishRenameSpy.mock.calls[0][0].NamespaceId).toBeUndefined();

    await userEvent.click(modal.getByTestId("GitSidebarPublishOwner-11"));
    await expect(modal.getByTestId("GitSidebarPublishOwner-11")).toBeChecked();
    await userEvent.click(modal.getByTestId("GitSidebarPublishRenameSubmit"));
    await waitFor(() => expect(submitPublishRenameSpy).toHaveBeenCalledTimes(2));
    await expect(submitPublishRenameSpy.mock.calls[1][0].NamespaceId).toBe(11);
  },
};

export const PublishOwnerPromptWithDisabledPersonalOwner: Story = {
  args: {
    ...PublishOwnerPrompt.args,
    publishRenamePrompt: {
      CurrentName: "My ARC",
      Message: "Choose where to create the DataHUB repository.",
      Owners: [
        {
          NamespaceId: undefined,
          Label: "carol (personal)",
          DisabledReason: "DataHUB refused a new repository here.",
        },
        ...publishOwners.slice(1),
      ],
      SelectedNamespaceId: undefined,
    },
  },
  play: async () => {
    submitPublishRenameSpy.mockClear();
    const modal = within(document.body);

    await expect(await modal.findByTestId("GitSidebarPublishOwner-personal")).toBeDisabled();
    await expect(modal.getByTestId("GitSidebarPublishOwner-11")).toBeChecked();
    await userEvent.click(modal.getByTestId("GitSidebarPublishRenameSubmit"));
    await waitFor(() => expect(submitPublishRenameSpy).toHaveBeenCalledTimes(1));
    await expect(submitPublishRenameSpy.mock.calls[0][0].NamespaceId).toBe(11);
  },
};

export const CommitComposer: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const legacyCard = canvas.getByTestId("GitSidebarCommitSection").firstElementChild as HTMLElement;
    await expect(legacyCard).not.toHaveClass("swt:rounded-box");
    await expect(legacyCard).not.toHaveClass("swt:border");
    await expect(canvas.queryByTestId("GitSidebarCommitSelectionButton")).toBeNull();
    await expect(canvas.queryByTestId("GitSidebarCommitSelectionCheckbox-README.md")).toBeNull();

    // Nothing marked: one button fills the row.
    await expect(canvas.queryByTestId("GitSidebarSaveSelectedButton")).toBeNull();
    const uploadCheckbox = canvas.getByTestId("GitSidebarUploadRightAwayCheckbox");
    await expect(uploadCheckbox).toBeChecked();
    const loneBounds = canvas.getByTestId("GitSidebarSaveAllButton").getBoundingClientRect();
    const uploadTop = uploadCheckbox.getBoundingClientRect().top;
    const sectionBounds = canvas.getByTestId("GitSidebarCommitSection").getBoundingClientRect();
    expect(loneBounds.width).toBeGreaterThan(sectionBounds.width / 2);

    await expect(canvas.getByTestId("GitSidebarSaveAllButton")).not.toHaveClass("swt:btn-outline");

    // Marked: two equal buttons share one row and nothing below them moves.
    // Save All stays filled on the left, Save Selected is the outlined one on the right.
    await userEvent.click(canvas.getByTestId("GitSidebarChangeRow-0"));
    const saveSelected = await canvas.findByTestId("GitSidebarSaveSelectedButton");
    const selectedBounds = saveSelected.getBoundingClientRect();
    const allBounds = canvas.getByTestId("GitSidebarSaveAllButton").getBoundingClientRect();
    expect(selectedBounds.top).toBe(allBounds.top);
    expect(selectedBounds.height).toBe(loneBounds.height);
    expect(allBounds.height).toBe(loneBounds.height);
    expect(allBounds.top).toBe(loneBounds.top);
    expect(allBounds.left).toBe(loneBounds.left);
    expect(allBounds.right).toBeLessThanOrEqual(selectedBounds.left);
    expect(Math.abs(selectedBounds.width - allBounds.width)).toBeLessThan(1);
    expect(uploadCheckbox.getBoundingClientRect().top).toBe(uploadTop);
    await expect(canvas.getByTestId("GitSidebarSaveAllButton")).not.toHaveClass("swt:btn-outline");
    await expect(saveSelected).toHaveClass("swt:btn-outline");

    // Ctrl+click deselects the row and the single button returns.
    fireEvent.mouseDown(canvas.getByTestId("GitSidebarChangeRow-0"), { ctrlKey: true });
    fireEvent.click(canvas.getByTestId("GitSidebarChangeRow-0"), { ctrlKey: true });
    await waitFor(() => expect(canvas.queryByTestId("GitSidebarSaveSelectedButton")).toBeNull());
    expect(canvas.getByTestId("GitSidebarSaveAllButton").getBoundingClientRect().width).toBe(loneBounds.width);
  },
};

export const RemoteActionsDisabled: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
    remoteActionsEnabled: false,
    remoteActionsWarning:
      "Sign in to a DataHub account to use fetch, pull, push, or update.",
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByTestId("GitSidebarOpenRemoteRepositoryButton")).toBeDisabled();
    await expect(canvas.getByTestId("GitSidebarPullButton")).toBeDisabled();
    await expect(canvas.getByTestId("GitSidebarPushButton")).toBeDisabled();
    await expect(
      canvas.getByTestId("GitSidebarRemoteAuthWarning"),
    ).toHaveTextContent(
      "Sign in to a DataHub account to use fetch, pull, push, or update.",
    );
  },
};

const openRemoteRepositorySpy = fn();

export const OpenRemoteRepositoryButton: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
    remoteRepositoryWebUrl: "https://git.example.org/plant-lab/drought-arc",
    onOpenRemoteRepository: openRemoteRepositorySpy,
  },
  play: async ({ canvasElement }) => {
    openRemoteRepositorySpy.mockClear();
    const canvas = within(canvasElement);

    await expect(canvas.getByTestId("GitSidebarOpenRemoteRepositoryButton")).toBeEnabled();
    await userEvent.click(canvas.getByTestId("GitSidebarOpenRemoteRepositoryButton"));
    await expect(openRemoteRepositorySpy).toHaveBeenCalledTimes(1);
    await expect(openRemoteRepositorySpy).toHaveBeenCalledWith("https://git.example.org/plant-lab/drought-arc");
  },
};

const lfsDedupUnavailableReason = "Deduplication is not available on this system.";

export const LfsDedupUnavailable: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
    lfsDedupUnavailableReason,
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByTestId("GitSidebarAdvancedActionsButton"));

    const dedupButton = canvas.getByTestId("GitSidebarLfsDedupButton");
    await expect(dedupButton).toBeDisabled();

    // The hover tooltip is the title of whatever the pointer hits over the disabled button.
    const box = dedupButton.getBoundingClientRect();
    const hovered = document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2);
    await expect(hovered?.closest("[title]")?.getAttribute("title")).toBe(lfsDedupUnavailableReason);
  },
};

export const GlobalErrorState: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    errorNotice: "Fetch failed because the remote rejected the request.",
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
  },
};

const saveDiffIndexingLimitSpy = fn();

const diffSettingsArgs = () => ({
  status: baseStatus,
  changedFiles: changedFiles.slice(),
  branchOptions: branchOptions.slice(),
  callbacks: buildCallbacks({
    OnSaveDiffIndexingLimit: saveDiffIndexingLimitSpy,
  }),
  downloadLargeFiles: true,
  lfsAutoTrackThresholdMb: 1,
  diffIndexingLimitMb: 1024,
});

const setNumberInput = async (input: HTMLElement, value: string) => {
  await userEvent.clear(input);
  await userEvent.type(input, value);
};

export const SavesADiffIndexingLimitInTheMemoryRange: Story = {
  args: diffSettingsArgs(),
  play: async ({ canvasElement }) => {
    saveDiffIndexingLimitSpy.mockClear();
    const canvas = within(canvasElement);

    await userEvent.click(canvas.getByTestId("GitSidebarAdvancedActionsButton"));
    const input = canvas.getByTestId("GitSidebarDiffIndexingLimitInput");

    await setNumberInput(input, "0");
    await userEvent.click(canvas.getByTestId("GitSidebarDiffIndexingLimitSaveButton"));
    await expect(canvas.getByTestId("GitSidebarErrorNotice")).toBeVisible();
    await expect(saveDiffIndexingLimitSpy).not.toHaveBeenCalled();

    await setNumberInput(input, "8");
    await userEvent.click(canvas.getByTestId("GitSidebarDiffIndexingLimitSaveButton"));
    await expect(saveDiffIndexingLimitSpy).toHaveBeenCalledTimes(1);
    await expect(saveDiffIndexingLimitSpy).toHaveBeenCalledWith(8);
  },
};

const historyPerson = {
  Name: "Ada Lovelace",
  Email: "ada.lovelace@example.org",
  At: 1_700_000_000,
};

export const WithHistory: Story = {
  args: {
    status: baseStatus,
    changedFiles: changedFiles.slice(),
    branchOptions: branchOptions.slice(),
    callbacks: buildCallbacks(),
    downloadLargeFiles: true,
    lfsAutoTrackThresholdMb: 1,
    diffIndexingLimitMb: 1024,
    history: {
      Commits: [
        {
          Id: "abc1234" + "0".repeat(33),
          ParentIds: [],
          Summary: "Add the first protocol",
          Message: "Add the first protocol",
          Committer: historyPerson,
          Author: historyPerson,
          Branches: [branchOptions[0]],
          IsLocalOnly: true,
        },
      ],
      HasMore: false,
      IsLoadingMore: false,
      LoadError: undefined,
      OnLoadMore: noop,
      OnLoadCommitChanges: () =>
        Promise.resolve(okResult<typeof changedFiles, string>(changedFiles)),
      OnSelectCommitChange: () =>
        Promise.resolve(okResult<void, string>(undefined)),
    },
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);

    await userEvent.click(canvas.getByTestId("GitSidebarHistoryToggle"));
    await expect(canvas.getByTestId("GitSidebarHistoryCommit-0")).toHaveTextContent(
      "Add the first protocol",
    );
  },
};
