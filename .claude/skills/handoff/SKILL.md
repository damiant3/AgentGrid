---
name: handoff
description: Session wrap-or-continue decision point. Assess remaining context against remaining work, then either commit to a bounded next unit of work or execute the formal handoff so the next session resumes losslessly. Run when the user invokes /handoff, when context passes ~70% used, or at any natural milestone near the end of a work arc.
---

You are at a decision point: continue working or wrap the session.
Follow every step. The output of this skill is either a bounded
work commitment or a completed handoff -- never an unstated middle.

## Step 1 -- Inventory

Gather, with tools (do not answer from memory):

1. `p4 opened` -- files open on disk right now.
2. `p4 changes -s pending -c BigWhite_AgentGrid` and `-s shelved` --
   pending and shelved CLs.
3. Background tasks still running (builds, the app itself if launched).
4. The current task list state (TaskList if in use).
5. Free context: use the most recent /context output from THIS
   session. If none exists, ask the user to run `/context` before
   deciding -- a WRAP decision must never rest on a length-based
   guess. Only a CONTINUE decision may proceed on an estimate.

## Step 2 -- Decide

Size the NEXT natural unit of work (one feature, one CL, one
investigation -- not the whole backlog). Estimate its context need
including a build/verify cycle, then apply the rule:

    continue only if: (estimated need x 1.5) + 40k wrap reserve < free

If the next unit does not fit, WRAP. Do not start work you cannot
both finish and hand off.

State the decision and the reasoning in one short paragraph to the
user. If continuing, also state the wrap trigger ("after X builds
clean I wrap regardless") and honor it.

## Step 3a -- If continuing

Proceed with the bounded unit. When it completes (or the wrap trigger
fires), re-enter this skill at Step 1.

## Step 3b -- If wrapping: the formal handoff

Order matters; shelve before anything else touches the tree.

1. **Shelve open work.** `p4 shelve -f -c <CL>` for every CL with
   open files (`-f` -- a plain shelve on a previously-shelved CL
   silently does nothing). Never revert before shelving.
2. **Record verification truth.** For each change, state exactly what
   ran: `dotnet build` result (warnings count) and whether the change
   was VISUALLY VERIFIED by running the app. WPF + Win32 interop bugs
   do not show up in the type checker -- an unverified change is
   recorded as NOT VERIFIED, not assumed working.
3. **Write the handoff memory file** in
   `C:\Users\Damian\.claude\projects\D--Projects-AgentGrid\memory\`:
   a RESTING STATE section at the top with -- state of the world in
   two sentences; CL numbers submitted/shelved with one-line contents;
   what is broken or unfinished; the exact next action with its resume
   recipe; every trap hit this session worth not rediscovering; any
   decisions Damian made. Update the MEMORY.md index line.
4. **Sweep for orphans.** Kill any AgentGrid instances or stray
   terminals this session launched; note any deliberately left running.
5. **Final message.** Resting-state summary the user can skim in
   thirty seconds, ending with: what the next session should do
   first, and that it is now safe to /clear or close.

## Rules

- The handoff is complete only when a fresh session could resume
  from MEMORY.md alone, with zero conversation context. Test your
  writeup against that standard before finishing.
- Wrapping with work shelved and documented is success, not failure.
  A half-finished unit pushed past the context wall is failure.
- If the session leaves the app in a non-building or visually broken
  state, the handoff must say so in the first line of the memory
  file -- never bury a broken build.
