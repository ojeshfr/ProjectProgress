# ProjectProgress

ProjectProgress is a native Windows dashboard for milestones recorded in a local project. It displays the status and evidence written in the project notes. It does not estimate effort from file counts, code size or Git history.


[Website](https://ojeshfr.github.io/ProjectProgress/) · [Download Windows x64](https://github.com/ojeshfr/ProjectProgress/releases/download/v1.0.1/ProjectProgress-Flux-v1.0.1-windows-x64.zip)

![ProjectProgress showing synthetic milestones and evidence](fold-start.png)

*The screenshot shows synthetic sample data.*

ProjectProgress combines a C# WPF interface with a Rust data reader.

## Get started

Use the Windows x64 package with the .NET 8 Windows Desktop Runtime installed. Open ProjectProgress.exe, choose a local project folder, and select Refresh. View contains five themes and five layouts. Tab moves between controls, arrow keys select within each radio group, and Escape closes View.

The theme transition folds the previous content into four panels. Layout changes show the destination immediately while milestone markers travel along curved paths. The app bypasses motion when Windows client-area animation is disabled or high contrast is enabled. No animation runs at idle. Large theme captures above four million pixels skip the fold.

The application is unsigned. Windows may show a reputation warning. Follow your organization's normal review process.

## Progress notes

The reader checks these files in order and uses the first containing recognized records.

1. docs/PROGRESS.md
2. PROGRESS.md
3. docs/ROADMAP.md
4. ROADMAP.md

Use a Markdown checklist or a table. For example,

    - [x] Foundation accepted
    - [ ] Accessibility review

    | Milestone | Status | Evidence |
    | --- | --- | --- |
    | M0 Foundation | Verified | Local smoke test reviewed |
    | M1 Accessibility | In progress | Keyboard review pending |
    | M2 Packaging | Planned | |

A checked item (`[x]`) counts as verified. Items marked `[ ]`, `[-]`, `[~]` or `[/]` are open. Task lists may use `-`, `*`, `+` or numbered markers. Lines inside fenced code blocks are ignored.

Tables use the first column for the title, the second for the status, and the optional third for evidence text. A title beginning with M and a digit followed by a space can carry a milestone ID, such as M0. Avoid pipe characters inside cells.

When the second column heading is Status, every row with a title counts toward the total, whatever its status says. In other tables, a row counts only when its status is, or begins with, a recognized status: verified locally, verified, implemented, tested, complete, completed, done, in progress, blocked, not started, deferred, pending, open, todo, planned, failed, rolled back or reverted. Matching ignores ASCII case.

Only these exact statuses count as verified: done, complete, completed, verified, verified locally, "implemented, verified locally" and "implemented, tested, verified locally". Any added wording removes credit, including a harmless note such as "Verified (Windows)". Put notes in the evidence column. The reader does not check evidence text for contradictions, and it trusts a checked box, so update the status or clear the box when work fails or is rolled back.

The reader trusts the recorded checkbox or status. It displays evidence text without opening or validating it. Completion is the number of recorded verified items divided by the number of recorded items. It does not measure effort. The reader examines at most 64 KiB per file, skipping a line cut by that limit, and reports up to 150 items. When a file exceeds 64 KiB, or the chosen file holds more than 150 items, the data is marked partial. The app still lists the items it read, hides the progress bar and states that overall progress is unknown. An oversized file with no recognized items in the part read also marks the results of a later file as partial. Title, status and evidence text are limited to 240, 100 and 500 characters respectively.

If no file contains a recognized item, progress is Unknown. A read error or timeout also shows an unknown state with guidance. Choose Copy agent prompt to copy this text into a coding agent.

> Inspect this project and create or update docs/PROGRESS.md. List stable milestones with explicit Verified, In progress, or Planned status and cite a real test, log, or accepted review for each Verified item. Do not invent percentages or mark untested work Verified.

The example in examples/demo is synthetic. Select that folder to try the reader.

### Optional verified checks

Checks displays a separate count from a trusted producer's local TSV ledger. Choose a file named name.tsv in the application folder's status directory or in %LOCALAPPDATA%\ProjectProgress\status. The filename uses ASCII letters, digits, dots, underscores or hyphens and is at most 80 characters. The app does not create a producer or persist the ledger selection across launches.

The UTF-8 header contains PROJECTPROGRESS-CHECKS, version 1, and an update timestamp separated by tabs. Each following line has six tab-separated fields in this order.

    id    milestone-id    title    state    evidence-label    verified-at

Use actual tabs between fields. States are planned, active or verified. Timestamps use UTC format YYYY-MM-DDTHH:MM:SSZ. IDs must be unique. A verified row earns credit only when its evidence label is a permitted relative path and its timestamp is no later than the header timestamp. Otherwise it counts as planned. Evidence labels are never opened. The ledger limit is 64 KiB and 256 rows. Checks displays verified progress out of the total, with separate active and planned counts. The scrollable details group checks by milestone and list outstanding work first within each group. Verified checks show the recorded evidence label and UTC verification time as plain text. These counts remain separate from milestone completion.

While a ledger is selected and the window is visible and not minimized, the app checks its modification time every 20 seconds. Refresh also rereads it. Clear ledger stops the check.

### Agents panel (local metadata feed)

Select **Agents** next to **Copy progress summary** to toggle the collapsible **Agents** section for the selected local project. Each agent card shows the agent name, provider, model, short task label, honest state (`queued`, `running`, `testing`, `waiting`, `complete`, `failed`), UTC observation time, freshness or stale label, and source.

**No automatic discovery yet:** ProjectProgress does not scan the machine for running processes, poll provider APIs or CLIs, or scrape raw transcripts. It only reads explicit local metadata published for the selected project:

- If no feed folder exists for the project, it displays `No agent status data connected.` rather than claiming nothing is running.
- If the feed folder exists with zero agent files, it displays `Agent status feed connected · 0 agents recorded.`
- Active states (`queued`, `running`, `testing`, `waiting`) whose latest `observedAt` timestamp is older than 10 minutes are shown as `Stale · no current claim` with their last observed state and time, and are never counted as currently running.
- Terminal states (`complete`, `failed`) remain visible as `Historical` records.
- Malformed, oversized, future-dated, or mismatched files are rejected and disclosed without hiding valid rows.

#### Local metadata contract

The publisher (`publish-agent-status.ps1`) and reader store per-agent JSON files at:

    %LOCALAPPDATA%\ProjectProgress\agents\<project-hash>\<safe-agent-id>.json

`<project-hash>` is the lowercase SHA-256 hex digest of the UTF-8 (no BOM) uppercase invariant canonical local project directory path (trailing separators trimmed except a drive root such as `C:\`). Both reader and publisher reject UNC/network paths, reparse points, unsafe IDs (including Windows reserved device basenames even with extensions such as `CON.foo` or `COM1.x`, and trailing dots), mixed `projectPath`/`projectHash`/`agentId`, control characters, unknown properties, invalid state enums (publisher normalizes valid `-State` values to lowercase), future timestamps (> 30s ahead of UTC), files larger than 8 KiB, and feeds exceeding 32 agent files or 64 directory entries (reporting unavailable with no current claim on overflow). Publishing takes a local project mutex before the per-agent mutex, rejects strictly older `observedAt` timestamps so stale events cannot overwrite newer records (identical-second updates are allowed as last-writer-wins under the lock so rapid same-second transitions succeed), writes a uniquely scoped temporary file in the same directory, and replaces the target atomically using a uniquely scoped same-directory backup so the previous record stays intact on failure.

A developer can use `-ArchiveCompleted` when publishing a new agent to a full feed. It moves the oldest eligible `complete` or `failed` record whose UTC observation is more than one hour old. Other states, malformed records, and linked paths are ineligible. If there is no eligible record or the archive already has 256 entries, the publish is refused.

```powershell
.\publish-agent-status.ps1 -ProjectPath 'D:\repos\MyApp' -AgentId 'codex-2' `
    -AgentName 'Reviewer' -Provider 'coordinator' -Task 'Review build' -State queued -ArchiveCompleted
```

The original JSON bytes move into the feed's `.completed-archive` directory under a unique name. The dashboard skips that directory. Later publishes reject events older than the newest archived observation for the same agent, including when the switch is omitted. `-Remove` affects only the live record. The publisher does not overwrite, prune, or serve archived records. If a new publish fails after its archive move, the moved record remains preserved.

Never pass prompts, secrets, credentials, account tokens, or raw transcript excerpts in `-Task` or `-StateDetail`.

#### Coordinator lifecycle integration examples

1. **Initial empty feed or dispatch (`queued` -> `running` -> `testing` -> `complete`/`failed`):**

```powershell
# Optional: connect an empty feed before dispatching workers
.\publish-agent-status.ps1 -ProjectPath 'D:\repos\MyApp' -InitializeFeed

# Worker dispatched
.\publish-agent-status.ps1 -ProjectPath 'D:\repos\MyApp' -AgentId 'codex-1' `
  -AgentName 'Codex Worker 1' -Provider 'openai-codex' -Model 'gpt-5.3-codex' `
  -Task 'Implement schema validation' -State 'running' -Source 'codex-json'

# Running test suite
.\publish-agent-status.ps1 -ProjectPath 'D:\repos\MyApp' -AgentId 'codex-1' `
  -AgentName 'Codex Worker 1' -Provider 'openai-codex' -Model 'gpt-5.3-codex' `
  -Task 'Run verification tests' -State 'testing' -Source 'codex-json'

# Verified completion
.\publish-agent-status.ps1 -ProjectPath 'D:\repos\MyApp' -AgentId 'codex-1' `
  -AgentName 'Codex Worker 1' -Provider 'openai-codex' -Model 'gpt-5.3-codex' `
  -Task 'Implement schema validation' -State 'complete' -Source 'codex-json'
```

2. **Codex (`codex exec --json`) structured lifecycle events:** A coordinator consuming JSONL events from `codex exec --json` maps verified lifecycle events (`thread.started`/`turn.started` -> `running`, tool/test verification -> `testing`, `turn.completed` -> `complete`, `turn.failed` -> `failed`) and refreshes heartbeats while work is actively observed, keeping `-Task` concise.

3. **Antigravity (`agy conversations list` / agent view):** `agy conversations list` is read-only and `"active"` means an open session rather than guaranteed running work, while agent view waiting states include `approve`, `choose`, `input`, and `error`. A coordinator publishes verified wait/session transitions explicitly:

```powershell
.\publish-agent-status.ps1 -ProjectPath 'D:\repos\MyApp' -AgentId 'agy-review' `
  -AgentName 'Antigravity Session' -Provider 'antigravity' -Model 'gemini-3' `
  -Task 'Awaiting user approval on schema' -State 'waiting' -StateDetail 'approve' `
  -Source 'agy-session'

# Remove an agent file when dismissed
.\publish-agent-status.ps1 -ProjectPath 'D:\repos\MyApp' -AgentId 'agy-review' -Remove
```

### Permissions and data

The app runs as the current user. It requests no elevation. The dashboard works offline. Once at launch it checks the official GitHub release endpoint for a newer stable version without sending project information, settings, tokens, or telemetry. Updates are not installed automatically. It reads the selected local folder's recognized notes, an explicitly selected app-local ledger, and (when the Agents panel is expanded) bounded per-agent JSON metadata files in `%LOCALAPPDATA%\ProjectProgress\agents\<project-hash>`. Network paths and redirected or linked paths are rejected. It does not walk the project tree, edit project files, run builds, invoke external CLIs on polling, or open evidence labels.

The app writes theme and layout preferences to %LOCALAPPDATA%\ProjectProgress\StudioView.json. Keep project notes free of secrets because titles and evidence appear on screen. The helper runs locally without a command shell, with bounded output and an eight-second timeout.

## Build and test

Use 64-bit Windows and a 64-bit PowerShell process. Installations are not performed by the scripts. The build requires an installed .NET 8 SDK with the Windows Desktop targeting pack and a Rust MSVC toolchain with the x86_64-pc-windows-msvc target and linker. The SDK is selected by global.json. NuGet package sources are cleared and the projects have no package dependencies.

From the source root, run

    .\build.ps1
    .\test.ps1
    .\test-publisher.ps1

The build writes the framework-dependent app to artifacts/windows-x64 and intermediate files to artifacts/build-work. The test writes to artifacts/test-work. Each work or output directory must be empty before a run. Use the OutputDirectory, BuildDirectory or WorkDirectory parameters to choose other locations. The test runs the Rust unit tests and a hidden WPF rendering test with the synthetic demo. Add -IncludeScaleTest to run the Rust test that creates 2,000 temporary files and a 128 MiB file.

The test checks 25 saved theme and layout combinations with motion bypassed and enabled, selected milestone retention, rapid switches, animation cleanup, the accessibility policy and the helper's local read boundaries. It renders the WPF preview without showing a window. Physical keyboard navigation, screen readers, actual Windows accessibility setting changes, display smoothness and idle CPU require desktop verification.

The Windows build needs the .NET 8 Windows Desktop Runtime to run. Keep ProjectProgressData.exe beside ProjectProgress.exe.