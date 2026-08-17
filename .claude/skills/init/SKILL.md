---
description: >-
  Session initialization for AgentGrid -- read all live docs and source,
  verify .p4config, check Perforce status, check memory. Run this at the
  start of every session.
shell: powershell
---

You are initializing a new AgentGrid session. Follow every step below in
order. Do not skip steps. Do not summarize early. Complete all steps
before reporting status to the user.

## Step 1 -- Orient

You are working on **AgentGrid** at `D:\Projects\AgentGrid` -- the WPF
desktop app that embeds and coordinates the Claude Code agent fleet
working on the Codex project. This is a support tool: breaking it blocks
the entire Codex workflow.

## Step 2 -- Read mandatory docs (directly, not via agent)

Read ALL of the following with the Read tool. Do them in parallel:

- `CLAUDE.md` -- project rules (if not already in context)
- `agentgrid-backlog.md` -- this repo's register of open capabilities. A
  green build is not the absence of work; the register is where the work
  is. Report its open entries in Step 7.
- `docs/Agents/CoordinationProtocol.md` -- the sidecar protocol agents use
- All source files in `AgentGrid/` (skip `bin/` and `obj/`):
  - `AgentGrid/App.xaml.cs`
  - `AgentGrid/MainWindow.xaml` and `MainWindow.xaml.cs`
  - `AgentGrid/Models/ProjectConfig.cs`
  - `AgentGrid/Models/ProjectTabState.cs`
  - `AgentGrid/Services/BuildQueueService.cs`
  - `AgentGrid/Services/InputService.cs`
  - `AgentGrid/Services/ProjectService.cs`
  - `AgentGrid/ProjectEditWindow.xaml` and `.xaml.cs`
  - `AgentGrid/ProjectSetupWindow.xaml` and `.xaml.cs`

## Step 3 -- Read Codex context (the project this tool serves)

Read directly, in parallel with Step 2:

- `D:\Projects\NewRepository\CLAUDE.md` -- the Codex project's rules,
  which set the bar for rigor
- `D:\Projects\NewRepository\README.md` -- orientation to what the
  agents are building
- `D:\Projects\NewRepository\docs\Agents\PerforceProcess.md` -- the
  shelve/revert/sync workflow the coordination service enforces

## Step 4 -- Check .p4config

Check that `.p4config` exists in `D:\Projects\AgentGrid`. If it does
not, create it with this content:

```
P4PORT=localhost:1666
P4USER=damian
P4CLIENT=BigWhite_AgentGrid
```

If it exists, verify the client is `BigWhite_AgentGrid`.

## Step 5 -- Check Perforce status

Run these in parallel (PowerShell tool):

1. `p4 changes -s pending -c BigWhite_AgentGrid` -- pending CLs
2. `p4 changes -s shelved -c BigWhite_AgentGrid` -- shelved CLs
3. `p4 opened` -- files opened on disk
4. `p4 changes -s submitted -m 5` -- recent submissions

Remember: Perforce marks synced files read-only. `p4 edit <file>`
before modifying anything; `p4 add <file>` for new files.

## Step 6 -- Check memory

Read the memory index at
`C:\Users\Damian\.claude\projects\D--Projects-AgentGrid\memory\MEMORY.md`
and every memory file listed there. Handoff notes from prior sessions
are ground truth for prior context; if they conflict with the code,
trust the code but flag the discrepancy.

## Step 7 -- Report

After ALL steps complete, report to the user:

- **Working directory** and build status expectation
- **Backlog:** the open entries in `agentgrid-backlog.md`, one line each
- **Perforce state:** pending CLs, shelved CLs, opened files (one line each)
- **Handoff notes:** anything relevant from memory, especially unverified
  work the previous session left behind
- End with: "Ready for instructions."

Keep the report compact -- no headers larger than bold text, no
repeating doc contents. Just the status.
