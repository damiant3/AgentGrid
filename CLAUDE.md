# CLAUDE.md -- AgentGrid

## What This Is

AgentGrid is a WPF desktop application (.NET 9, C#) that launches and
embeds multiple Claude Code CLI terminals in a single window. Each
embedded terminal runs Claude Code against a separate workspace,
enabling one human to supervise a fleet of agents working simultaneously.

## On Session Start

### 1. Read the docs

Before writing any code, read ALL of the following:

- **This file**
- **All source files** in `AgentGrid/` -- there are only a handful; read them all

### 2. Check memory

Read all memory files in the Claude Code memory directory for this project.

Look specifically for:
- **Handoff notes** from prior sessions -- decisions made, work in progress, known issues
- **User preferences** -- how the user wants to work
- **Project state** -- what's been done, what's next

If memory files exist, treat them as ground truth for prior context. If
they conflict with what you observe in the code, trust the code but
flag the discrepancy.

### 3. Before ending a session

Write a handoff memory summarizing:
- What you changed and why
- What's broken or unfinished
- What the next agent should do first
- Any decisions the user made during the session

## Tech Stack

- **Framework**: WPF (.NET 9, `net9.0-windows`)
- **Language**: C#
- **Window embedding**: Win32 interop (`SetParent`, `MoveWindow`, `SetWindowLong`)
- **Terminal host**: Windows Terminal (`wt.exe`)
- **CLI**: Claude Code (`claude`)
- **Build**: `dotnet build` / `dotnet run`

## Architecture

Source files:

- `MainWindow.xaml` / `.cs` -- grid layout, toolbar, Win32 interop, process management, window embedding, drag-to-dock
- `ProjectSetupWindow.xaml` / `.cs` -- new project creation (manual dirs or git clone)
- `ProjectEditWindow.xaml` / `.cs` -- edit project config, agents, plugin buttons
- `Models/ProjectConfig.cs` -- app config, project config, agent config models
- `Models/ProjectTabState.cs` -- runtime state for each project tab
- `Services/ProjectService.cs` -- JSON persistence for projects and app config
- `Services/BuildQueueService.cs` -- sidecar file protocol for coordinating builds across agents
- `Services/InputService.cs` -- Win32 text injection and focus management for embedded terminals

### Agent Slots

Configurable agent slots (1, 2, or 4) in a resizable grid with splitters.
Each agent has a name, working directory, accent color, and optional
per-agent init prompt override.

### Window Embedding Flow

1. Snapshot all visible windows before launch
2. Start `wt.exe` with Claude Code command
3. Poll for new window (up to 15s)
4. Strip window chrome, reparent as WS_CHILD into the WPF host
5. Position to fill the host border

### Drag-to-Dock

A 500ms timer polls for windows from PIDs we launched that have moved
since last check. If a window's center is over an empty quadrant, it
gets embedded there.

### Build Queue

Sidecar file protocol for serializing builds across agents:
- Agent writes `build-request` to request the build lock
- AgentGrid writes `build-grant` when it's the agent's turn
- Agent writes `build-complete` when done
- Status tracked via `status.json` per agent

## The Rules

### 1. Read before you write

Do not modify code you have not read. The Win32 interop has subtle
invariants -- wrong style flags crash the embedded window or make it
unresponsive.

### 2. One thing at a time

Do one thing. Test it. Then do the next thing. WPF + Win32 interop is
brittle -- batch changes surface as mysterious visual glitches.

### 3. Build and run to verify

```powershell
dotnet build AgentGrid/AgentGrid.csproj
dotnet run --project AgentGrid/AgentGrid.csproj
```

Every change that touches layout, embedding, or process management must
be visually verified by running the app. Type checking alone does not
catch Win32 interop bugs.

### 4. Keep it minimal

- No unnecessary abstractions
- No speculative features
- No comments unless the WHY is non-obvious
- No refactoring beyond what the task requires

### 5. Keep it working

AgentGrid is a daily-use tool. If you're unsure about a change, ask
before applying it.

## What Not To Do

- Do not add NuGet packages without asking -- the app is intentionally dependency-free beyond WPF
- Do not add abstractions for things that only happen once
- Do not create documentation files beyond this CLAUDE.md unless asked

## Known Gaps

- No .sln file (single .csproj only)
- No error recovery if Windows Terminal isn't installed
- No persistence of window layout between sessions
- The drag-to-dock detection is heuristic and can misfire
