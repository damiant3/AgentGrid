# CLAUDE.md — AgentGrid

## What This Is

AgentGrid is a WPF desktop application (.NET 9, C#) that launches,
embeds, and coordinates multiple Claude Code CLI terminals in a single
window. It exists to orchestrate parallel agent sessions for the
**Codex** project — a self-sustaining compiler, language, and operating
system at `D:\Projects\Cobblestone`. Each embedded terminal runs
Claude Code against a separate workspace, enabling one human to
supervise a fleet of agents working simultaneously.

Beyond embedding terminals, AgentGrid is the fleet's **coordination
service**: it serializes build/submit access through a token protocol
so agents stop racing each other to main. See
`docs/Agents/CoordinationProtocol.md`.

## Session Start

**On session start, run `/init`.** This is non-negotiable. The `/init`
skill reads all live docs and source, verifies `.p4config`, checks
Perforce status, and loads memory. Do not skip it. Do not substitute
your own init sequence. The skill is at `.claude/skills/init/SKILL.md`.

If the user's first message asks you to initialize, run `/init`. If
you are unsure whether init has been done, run `/init`.

## Session End

Run `/handoff` (`.claude/skills/handoff/SKILL.md`) when context passes
~70% used or at any natural milestone near the end of a work arc. It
either commits to a bounded next unit of work or executes the formal
handoff: shelve, record verification truth, write the handoff memory.

## Docs

- `agentgrid-backlog.md` -- this repo's register of open capabilities.
  Same rules as the Codex app and quire registers: an entry says what is
  still missing, a closed entry is DELETED rather than annotated. Read it
  before deciding AgentGrid is finished; a green run is not the absence
  of work.
- `docs/Agents/CoordinationProtocol.md` — the sidecar file protocol
  fleet agents use to request build tokens; AgentGrid implements the
  granting side
- `D:\Projects\Cobblestone\CLAUDE.md` — the Codex project's rules
- `D:\Projects\Cobblestone\docs\Agents\PerforceProcess.md` — the
  gate dance the coordination service enforces

## Tech Stack

- **Framework**: WPF (.NET 9, `net9.0-windows`)
- **Language**: C#
- **Window embedding**: Win32 interop (`SetParent`, `SetWindowPos`, `SetWindowLong`)
- **Terminal host**: Windows Terminal (`wt.exe`)
- **CLI**: Claude Code (`claude`) with `--dangerously-skip-permissions`
- **Model**: configurable per-agent, per-project, and app-wide (see Model
  Resolution below); `AppConfig.ClaudeModel` (`claude-opus-5[1m]`) is the
  final fallback default
- **Build**: `dotnet build` / `dotnet run`

## Architecture

- `MainWindow.xaml.cs` — the bulk of the logic: Win32 interop, process
  management, window embedding, drag-to-dock, tab strip, focus polling
- `AppInfo.cs` — instance identity: channel (`stable`/`dev`) and build stamp,
  both shown in the title bar
- `deploy.ps1` — the only sanctioned way to install a build (see Deployment)
- `Models/ProjectConfig.cs` — persisted config: `AppConfig`,
  `ProjectConfig`, `AgentConfig`, `AgentStatus`, `BuildRequest`
- `Models/ProjectTabState.cs` — per-project runtime state (slots,
  owned HWNDs, launched PIDs, build queue, grid refs)
- `Services/BuildQueueService.cs` — the coordination service (see below)
- `Services/ProjectService.cs` — config persistence
  (`%APPDATA%/AgentGrid/`), git clone/worktree setup
- `Services/InputService.cs` — types text into embedded terminals
  (`SendText`) and focuses them (`FocusTerminal`)
- `Services/ContextService.cs` — how full each agent's context window is,
  read from its Claude Code transcript (see Context Readout below)
- `Services/TerminalMetrics.cs` — whether the human has text sitting unsent
  in an agent's prompt (see Message Holding below)
- `Services/Promote.cs` — in-app dev-to-stable promote (see Deployment)
- `ProjectSetupWindow` / `ProjectEditWindow` — project creation and edit
  dialogs

Projects are config-driven: N agents (1, 2, or 4) per project, multiple
projects as tabs. Agent names/dirs/colors/models live in project JSON
under `%APPDATA%/AgentGrid/projects/`.

### Window Embedding Flow

1. Snapshot all visible windows before launch
2. Start `wt.exe` with Claude Code command
3. Poll for new window (up to 15s)
4. Strip window chrome, reparent as WS_CHILD into the WPF host
5. Position to fill the host border

Tab switching hides/shows embedded Win32 windows (all remain children
of the main window HWND). Killing un-embeds then posts WM_CLOSE — never
kill by PID alone.

`KillAgent(tab, idx, releaseToken)` — **the flag decides whether the agent's
mailbox is wiped, and getting it wrong silently empties the build queue.**
`true` (the default) is a human pressing Kill: killing a wedged agent is how you
free its token, so `RemoveAgent` deletes its protocol files. `false` is
`LaunchAgent` recycling the slot before a Launch/Resume — relaunching a terminal
is NOT the agent withdrawing from the queue. The request file is the agent's
statement of intent and it outlives its terminal. Resume All after a restart
once deleted four queued requests and an outstanding grant, one KillAgent at a
time. Shutdown is a third case: `_shuttingDown` suppresses the wipe entirely
(the app exiting is not the fleet giving up its queue).

### Drag-to-Dock

A 500ms timer polls for windows from PIDs we launched that have moved
since last check. If a window's center is over an empty quadrant of the
active tab, it gets embedded there.

### Coordination Service (BuildQueueService)

Serializes the fleet's build/submit critical section per project.
Protocol spec: `docs/Agents/CoordinationProtocol.md`. Summary:

1. Agent shelves its CL, drops `build-request` (JSON: `{cl, note}`)
   into `<sidecarRoot>/<agent>/`
2. AgentGrid verifies the CL has shelved files (`p4 files @=<cl>`);
   unshelved requests are DENIED. The same listing answers a second
   question at no extra cost: if none of the shelved files sit under
   `ProjectConfig.SeedPaths`, the request cannot invalidate anyone's gate
   and is refused as NO TOKEN NEEDED instead of queued. Agents queued for
   docs constantly, and every one of those holds is a gate run of someone
   else's waiting. Empty `SeedPaths` disables the check, so a project that
   has never declared what affects its seed behaves as before. The depot
   and stream segments come off the path before matching -- every path in
   the domain starts with them, so a fragment of `codex/` matched against
   the raw path hits `//Codex/` and passes everything. A request body it cannot read a CL out of is
   also DENIED — never queued as a legacy unverified request. It used to fall
   through to that path, so one typo in the JSON turned the shelve gate off
   silently. Field aliases (`cl`/`changelist`/`change`, quoted or not) and a
   `build-request.*` near-miss filename are accepted, because agents write
   `build-request.json` constantly and an unseen request strands them forever
3. Requests queue FIFO
4. On grant, the agent is told to merge down from main FIRST, always.
   The reason is NOT that Perforce refuses a copy-up from an unmerged
   stream; the fleet retired that explanation in flight and it must not
   come back. The token holds main still from the moment of the grant, so
   the merge-down is how the agent's source becomes the head the token is
   protecting, and gating before it certifies source nobody will submit.
   The head CL of
   `ProjectConfig.P4MainPath` is read at grant time and passed along as
   information, not as a condition. It used to be a condition -- the
   head was recorded at request time and compared at grant, and the
   merge-down was ordered only if main had advanced in between. That
   measured the drift while an agent WAITED IN THE QUEUE, not the drift
   it accumulated while WORKING, and with an empty queue those two
   moments are milliseconds apart: the check essentially never fired,
   and agents were cleared to build against streams tens of changelists
   stale
5. Notification is dual: a `build-grant` JSON file in the sidecar dir
   AND a `[AgentGrid coordinator]` message typed directly into the
   agent's terminal via `InputService.SendText`
6. Agent writes `build-complete` to release the token

### Fleet Messages

The same mailboxes carry agent-to-agent notes, because the alternative
agents were using was the depot: submit to a dev stream, copy up to main,
recipient merges down. Two merges and minutes to deliver one line.

An agent writes `<agentDir>/outbox/<file>` containing `{to, text}`; the
coordinator routes it, writing a copy into each recipient's `inbox/` and
typing `[fleet message from <agent>]` into their terminal. `to` names an
agent or is `fleet`, which fans out to the domain **without echoing back
to the sender**. Agents still only ever write to their OWN directory --
the routing is what preserves that rule, and it is why the sender does
not simply drop the file in the recipient's inbox itself.

Three things to keep true:

- **Only the lock holder routes.** An observer that routed would deliver
  every message twice.
- **The inbox file is the durable half.** A typed notification is lost if
  the terminal is down; unlike a build grant, the message survives it,
  and the recipient deletes the file once absorbed.
- **A message is left to settle for a second before it is read.** Nothing
  makes an agent write the file atomically, and a torn read parses as
  malformed -- which the sender is then told, for a message that was
  fine.
- **`outbox/sent/` is a DELIVERY receipt and the protocol sells it to
  agents as one**, so only a message that reached a mailbox may be moved
  there; anything undeliverable goes to `outbox/failed/`. The archive used
  to happen before the parse and before `Deliver`, which put a message with
  a typo'd recipient in `sent/` -- and the one check the doc tells senders
  to trust then said yes to a message nobody received. Undeliverable must
  still LEAVE `outbox/`, or it is re-read and re-refused every tick.

`EnsureSidecarDirs` writes a `.agentgrid` pointer file into each agent
workspace root so agents can discover their mailbox (it carries the
`inbox` and `outbox` paths too). p4 commands run
with the agent's WorkDir as working directory so its `.p4config`
applies; `P4MainPath` empty disables Perforce checks (pure FIFO), and
the path is normalized to `/...` form before use. A coordinator polls
only the agent dirs of its own domain's projects -- sidecar roots are
shared across project configs, and unrelated tabs must not act as rival
coordinators over the same mailboxes.

**The unit of serialization is the Perforce main, not the project.**
`MainWindow._queues` holds one `BuildQueueService` per domain, where the
domain is the normalized `P4MainPath` (`//Codex/main/` and
`//Codex/main/...` are the same domain) or the project id when
`P4MainPath` is empty. Tabs in the same domain share the service, the
queue, the token, the lock, and the toolbar readout; `Poll()` runs once
per service, not once per tab. Codex was split across two project
configs -- blu/fester/reek/val in one, red in the other -- and each
granted its OWN token for `//Codex/main`, so red could be told GO while
val held it. That is the exact race the token exists to prevent, arriving
through the config layer instead of the protocol. Editing `P4MainPath`
re-homes the tab (`RehomeQueue`); a service is dropped and its lock
released only when its LAST project closes.

Threading: `Poll()` is called from a 1s DispatcherTimer; p4 calls are
async but continuations return to the dispatcher, so all state stays
on the UI thread. `_admitting`/`_granting` guard re-entry across ticks.

### Deployment

**`deploy.ps1` is the only way a build gets installed. Never hand-copy a
build to a new folder.** There is one install root with two named channels:

```
Desktop\AgentGrid\
  stable\   the live fleet. Desktop AgentGrid.lnk points here.
  dev\      the build under test.
```

```powershell
./deploy.ps1 dev        # build the working tree, install to dev
./deploy.ps1 promote    # copy dev's bytes into stable. no rebuild.
./deploy.ps1 status     # what is installed in each channel, what is running
```

Windows will not let you overwrite a running exe, but it WILL let you rename
one. `Install-Files` renames in-use files into `_old\` and copies the new build
into the same directory, so a channel can be reinstalled while it is running
and the new build takes effect on next launch. This is why no deploy ever needs
to invent a folder to escape a file lock -- which is exactly how the app once
accumulated four indistinguishable copies on the Desktop (`AgentGrid`,
`-next`, `-B`, `-B-next`), none of which could be told apart without hex-diving
the assembly. Do not recreate that.

`promote` never rebuilds: the artifact proven in dev is the artifact that ships.

**A dev build can also promote itself, from the window you smoke-tested it in**
(toolbar "Promote to Stable", `Services/Promote.cs`, dev channel only). It needs
no console, no repo, and no script: `dev\` and `stable\` are siblings under one
install root, so a running dev build can find stable on its own. It archives the
outgoing stable to `_old\stable-<stamp>\` first, and offers to relaunch as
stable -- but only when it is the ONLY instance running, since relaunching
otherwise would raise a second stable next to the live one. This is the normal
path; `deploy.ps1 promote` is the same operation from a console.

Every build stamps `Version` + a build timestamp (csproj `StampBuildTime`) and
every install carries a `channel` file. Both land in the title bar:
`AgentGrid [dev] 1.1.0 (20260714-0845) -- Codex`. An instance you cannot
identify at a glance is a bug.

### Running Two Instances

**Two instances means two INSTALLS -- dev beside stable.** A second launch of
the SAME install surfaces the running window and exits (`App.ClaimInstance`, a
named mutex keyed on the install directory). It has to: every instance writes
the shared config during its MainWindow ctor, and before the guard, "launch,
see nothing, launch again" against a wedged instance piled up stable processes
that crashed each other out of that write -- 95 startup crashes across five
bursts on 2026-08-27..28, ending in a hard reboot.

Instances share one config (`%APPDATA%/AgentGrid/`) -- tab state is last-writer-
wins, which is harmless. What is NOT harmless is two instances granting build
tokens for the same Perforce main, so `BuildQueueService` takes a **cross-process
coordinator lock**, held as an open write handle with `FileShare.Read`. The lock
is named for the DOMAIN, so it says which main it guards:
`<sidecarRoot>/codex-main.coordinator` for `//Codex/main/...`, falling back to
`<sidecarRoot>/<projectId>.coordinator` for a project with no `P4MainPath`.

- The lock is the OPEN HANDLE, not the file's existence. A crashed instance's
  handle dies with the process, so the next instance acquires cleanly and a
  stale file on disk is harmless.
- The holder coordinates. Any other instance is an **observer**: it still reads
  `status.json` and shows the fleet, but never admits requests, never grants,
  never deletes mailbox files (`RemoveAgent` and `CancelAgent` both no-op). The
  toolbar says `(read-only -- coordinated by ...)`.
- Acquisition is retried every poll tick, so if the coordinating instance exits,
  another takes over within a second without a restart.
- **On acquiring the lock, the new coordinator adopts any outstanding
  `build-grant`** (`AdoptOutstandingGrant`), including its `grantedAt`, so the
  hold clock survives the handover. Starting with an empty queue instead would
  hand the token to the next requester while the previous holder is still
  building -- the exact double-grant the lock exists to prevent. Outstanding
  `build-request` files need no such care: ordinary polling re-admits them.

### Model Resolution

The `--model` flag passed to `claude` is resolved at launch time by
`MainWindow.ResolveModel`, most-specific first:

1. `AgentConfig.Model` — per-agent override (Edit Project dialog, Model column)
2. `ProjectConfig.ClaudeModel` — project default (toolbar Model box, or Edit Project)
3. `AppConfig.ClaudeModel` — app-wide fallback

Because the model is read at launch, changing it (toolbar or Edit Project)
never touches running terminals — it only affects the next Launch/Resume of
each agent. This is deliberate: editing a project must not bust live Claude
sessions. `EditProject` rebuilds the grid via `RefreshTabPreservingAgents`,
which carries the live terminal HWNDs into the freshly built slots instead of
killing them (agent count is fixed after creation, so slot indices map 1:1).

### Context Readout

Each slot header shows how full that agent's context window is, in per cent,
amber at 50 and orange at 75. `ContextService` reads it from the horse's
mouth: Claude Code keeps a JSONL transcript per workspace under
`%USERPROFILE%\.claude\projects\<mangled-workdir>\`, and the last assistant
record's `usage` (its three INPUT fields summed) IS the context that turn
carried. No estimate, no `/context` round trip, no cooperation from the agent.

The same record answers a second question at no extra cost: `stop_reason`
says whether that turn ENDED. `tool_use` means Claude Code is still working
it; anything else means the agent is sitting at its prompt. That is the
`SEEN` column on the dashboard and `atRest` in the rollup, and it is the
signal a manager assigns work off -- it needs no cooperation from the agent
and, unlike an inactivity timer, no threshold, so a ten minute gate run
still reads as working. `SEEN` and `TERM` stay separate columns: `TERM` is
only what THIS instance can see and an observer reads every terminal down,
so folding them would let a false `down` hide a true `at rest`.

Two things to keep true:

- **The window is 1M for every current model except Haiku (200K), and it is
  NOT read off the `[1m]` suffix.** `claude-fable-5` carries no suffix and is
  still 1M; reading the suffix put a 532K-deep agent at 266 per cent.
- **An unreadable number must show as blank, never as a wrong number.** The
  transcript layout is undocumented, so a future Claude Code release can move
  it; every lookup then misses and the header simply shows nothing. Re-reads
  are gated on the file's write time -- five agents times a multi-MB
  transcript on a 1 s timer is otherwise megabytes per second of pointless IO
  on the UI thread.

### Message Holding

A coordinator message typed into a terminal the human is mid-sentence in
interleaves with what they are typing, and neither half is recoverable. So a
message to an agent whose Claude Code prompt already holds text is HELD, and
typed when that prompt clears -- submitted or emptied, which are the same
event here. The slot header shows `N HELD` in amber until it moves.

`TerminalMetrics.PendingInput` answers it off the terminal itself, with no
control of our own for the human to remember to use. Claude Code's input box
is readable through UIA's TextPattern: `❯ some text` is a pin, a bare `❯` is
not, and an agent working a tool call renders no box at all. This replaced a
compose box docked under each terminal, which cost a row of every quadrant,
was easy to forget, and whose height changes desynced the embedded terminal
from its host.

Three things to keep true:

- **An unreadable prompt DELIVERS.** A message that is never typed is a worse
  failure than one typed a beat early, so a terminal UIA cannot read is not
  treated as pinned. Same principle as the blank context figure, opposite
  direction, because the costs are not symmetric.
- **The prompt search is bounded to the last few lines.** With no box on
  screen an unbounded scan walks up into scrollback and reads a quoted `> `
  out of some tool's output as a pin.
- **There is no timeout, and the header is why.** The human releasing the pin
  is the timeout, the same rule the build token is held under.

## Cold Contexts: Waking and Parking

An agent's conversation IS its prompt, so the price of its next turn is set by
whether that conversation is still cached. While it is, a turn re-reads it at
the cached rate; once the cache expires, the next turn re-sends the whole thing
as fresh input. For a fleet five agents deep in a run, that is millions of
tokens to say hello, and it is charged for the FIRST turn after the expiry
whatever that turn happens to be.

That last clause is the one that decides the design, and it is what makes the
obvious fix wrong: **compacting on the way back does not avoid the cost, it
pays it.** `/compact` is a turn, and one that must read the entire transcript.
Compacting is worth doing on the way OUT, while the cache is still warm, which
is the whole of Park Fleet below.

Three mechanisms, all of them about the same arithmetic.

### The wake hold

`MainWindow.PollAgentStates` compares wall-clock against the previous tick. The
1 s timer does not fire while the machine is suspended, so **a gap in it IS the
sleep** -- nothing to subscribe to, and it catches hibernate and a merely wedged
box, neither of which `PowerModeChanged` reports. Past `WakeGap` (5 minutes, the
shortest cache TTL, so a gap that long means the cheapest cache is certainly
gone) every running agent is added to `_wakeHeld`.

That is the second reason `HoldFor` can be true, and it composes with the
prompt pin above rather than replacing it: `FlushHeld` is guarded on `HoldFor`
itself, so a message held for both reasons is not released by either one
clearing alone. It matters because a wake is exactly when the coordinator
fans grants, fleet messages and overlap notices into every terminal at once,
and each of those would land on an expired cache without the human asking for
any of it.

A wake hold ends when the human spends that agent, which is either text
appearing in its prompt (he is typing into it) or a click on the `N HELD`
badge. The badge lifts ONLY the wake hold: with text in the prompt the message
still waits, because typing over him is the failure the pin exists for.

- **The hold is bounded to what is TYPED, and that is why holding is safe.**
  The durable half of every notification -- the `build-grant` file, the inbox
  copy -- lands on disk either way.
- **There is no timeout here either**, for the same reason as the pin.
- **A queued agent's GO can be held by this.** He is at the machine when it
  happens and the badge is on screen, so it is one click; the alternative is
  spending the whole fleet's context to deliver a message he was about to read
  anyway.
- **It catches sleep, not idleness.** A machine left awake loses its caches
  just the same, with no gap to detect. That is what the dashboard's cold
  reading is for.

### Reading coldness

`IsCold` is `LastActivityUtc` older than an hour -- longer than the longest
cache TTL, so past it the context is certainly no longer cached. AgentGrid
cannot observe a cache directly; the transcript's write time is the proxy, and
a sound one, because a turn is the single event that both writes that file and
refreshes the cache. The dashboard colours the `QUIET` cell and heads the
domain with `cold (N): ...`, which is the question the window is opened to
answer after a break: which agents cost a full re-send to touch.

### Park Fleet

Toolbar button, active tab, every running agent, confirmed first. It sends
`ProjectConfig.ParkPromptTemplate` (per project, editable in Edit Project),
which defaults to a `/compact` carrying instructions on what to preserve. It
deliberately bypasses the message hold -- that hold stops the COORDINATOR
typing over the human, and this is the human -- and clears any wake hold for
the same reason.

Two constraints on the template, both load-bearing and both enforced rather
than documented-and-hoped:

- **It must be ONE LINE.** A body with a line break can submit at the break and
  send its tail as a separate prompt (GRID-3). `ProjectEditWindow` flattens
  newlines on save rather than refusing to save over a stray one.
- **A slash command only runs as one when the line STARTS with it.** "Write
  your state, then /compact" is read as prose and compacts nothing, so the
  guidance rides as arguments to `/compact` instead of as a sentence before it.

## The Rules

### 1. Read before you write

Same as Codex. Do not modify code you have not read. The Win32 interop
has subtle invariants — wrong style flags crash the embedded window or
make it unresponsive.

### 2. One thing at a time

Do one thing. Test it. Then do the next thing. WPF + Win32 interop is
brittle — batch changes surface as mysterious visual glitches.

### 3. Build and run to verify

```powershell
dotnet build AgentGrid/AgentGrid.csproj
dotnet run --project AgentGrid/AgentGrid.csproj
```

Every change that touches layout, embedding, or process management must
be visually verified by running the app. Type checking alone does not
catch Win32 interop bugs.

### 4. Match the Codex standard

This tool serves the Codex project. Hold it to the same standard:
- No unnecessary abstractions
- No speculative features
- No refactoring beyond what the task requires
- No comments, except the two cases in rule 6

### 5. Keep it working

AgentGrid is a daily-use tool. Breaking it blocks the entire Codex
development workflow. If you're unsure about a change, ask before
applying it.

### 6. Comments are banned, with two exceptions

Default to none. A comment that explains code the reader is already
looking at competes with that code as a source of truth, and it loses
while still being believed. The code cannot go stale against itself.

**Write a comment only when it carries one of these:**

- **Hidden state.** Something true of this code that is NOT visible at
  this code: an invariant enforced somewhere else, a flag whose wrong
  value breaks something distant and silently, a required ordering. The
  `releaseToken` note on `KillAgent` is the model -- the flag decides
  whether an agent's mailbox is wiped, and nothing at the call site says
  so. So is the note on why the buttons dock before the label.
- **Expensive rediscovery.** Behaviour of things we do NOT own, which
  cost real time to find and would cost it again: Win32 style-flag
  requirements, what the default WPF ComboBox template does to your
  colours, how Windows Terminal's input site treats WM_KEYDOWN, the shape
  of `p4` output, the fact that Windows will rename a running exe but not
  overwrite it.

Everything else goes, and history goes with it: a comment narrating what
a previous version did wrong is the CL's job, not the file's.

**In XAML and csproj, a comment cannot contain `--` at all.** XML forbids
it, so the house dash style is a build error (`MC3000`), which has now
cost a build twice. If a comment there earns its place under the two
cases above, word it without the dash.

Do not sweep the existing comments as a side quest. Delete them in files
you are already changing, and stop producing new ones.

## What Not To Do

- Do not add NuGet packages without asking — the app is intentionally dependency-free beyond WPF
- Do not change agent names or work directories without asking — they correspond to real Perforce workspaces
- Do not remove the `--dangerously-skip-permissions` flag — it's intentional for unattended agent operation
- Do not add abstractions for things that only happen once
- Do not create documentation files beyond CLAUDE.md and `docs/` unless asked

## Source Control

This project uses **Perforce**, not git.

- **Stream**: `//AgentGrid/main`
- **Client**: `BigWhite_AgentGrid`
- **P4PORT**: `localhost:1666`
- **P4USER**: `damian`
- **Config**: `.p4config` in project root

For Perforce workflow details, read:
`D:\Projects\Cobblestone\docs\Agents\PerforceProcess.md`

Key points:
- `p4 edit -c <CL> <file>` before modifying any file (Perforce marks synced files read-only)
- `p4 add <file>` for new files
- Shelve + revert + sync -f before running gates
- On-disk state is the source of truth — there is no staging area
- Keep submit descriptions pure ASCII (no em-dashes, curly quotes)

## Known Gaps

- No .sln file (single .csproj only)
- No error recovery if Windows Terminal isn't installed
- No persistence of window layout between sessions
- The drag-to-dock detection is heuristic and can misfire
- Coordination messages typed into a terminal are dropped if the
  terminal isn't running (the grant file still lands in the sidecar dir)
- No timeout on a held build token — the human IS the timeout. The
  toolbar reads `build token: <agent> <mm:ss>   queued: a > b` and turns
  amber past 30 minutes (a gate run is ~10), which is the cue to go look;
  release a dead or hogging agent's token via the slot's Cancel Build
  button (visible while queued/building; the terminal survives). Kill also
  releases it.
- Agents' self-reported `status.json` task text is logged, not shown in
  the slot header. It used to be a label there and it painted over the
  buttons. The status dot already carries the state; the header's job is
  the buttons. Anything docked into that header must dock BEFORE the
  name/WorkDir label or a long path starves it to zero width.
