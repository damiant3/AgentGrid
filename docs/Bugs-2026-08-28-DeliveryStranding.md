# 2026-08-28 -- Fleet-message delivery strands unsubmitted (for the Potato debug session)

Written by root (commander) at Damian's direction, same day as the
observations. Everything below is what was OBSERVED; the candidate
mechanisms are listed as candidates and none of them is measured yet
(the L-MECHANISM discipline: a mechanism that explains a symptom is not
its cause until a fix moves the symptom).

## The symptom

A `[fleet message from X]` line delivered by the coordinator's typed-line
path sits in the recipient's Claude Code INPUT BUFFER in what the UI
presents as a delay-send / queued state, and never submits. The agent
never sees it; nothing errors on any side. Damian manually pumped
"quite a few" such messages through the day by focusing the window and
pressing Enter.

## Observations, in order

1. Damian's first report: a window "catches a focusing, and somehow that
   puts the message in delay send mode... it sits in a buffer and it
   doesn't get delivered."
2. **Focus by the user is NOT necessary.** A hung message was found in
   blu's buffer around 14:05 "even though I wasn't on the page" -- so
   whatever flips the input into the delayed state does not require the
   user to have focused that window. Whether AgentGrid's own
   focus/foreground handling during delivery does it, or the recipient
   session's busy state does, is unmeasured.
3. **The sender-side proof chain stops one step short.** root's five
   dispatch files (13:40-13:50, nine messages total across blu, fester,
   reek, val, red) all reached `outbox/sent/`, which
   `CoordinationProtocol.md` names as the delivery proof. `sent/` proves
   the coordinator parsed and attempted the type-in; today shows it does
   NOT prove submission into the recipient's conversation. At ~14:10 the
   fleet dashboard showed no recipient's status or task text had moved,
   and Damian then found one of the blu messages physically sitting in
   blu's input buffer.
4. Damian recalls an earlier coordinator<->agent dispatch "from this
   chat box" that avoided interruption and did not strand. Something
   changed between then and now -- a claude update, a Windows Terminal
   update, or the introduction of Claude Code's queued-message /
   delay-send input state are the obvious suspects, none confirmed.
5. The Claude Code harness's own inter-session route (ListAgents +
   SendMessage between peer sessions, e.g. `cobblestone-blu-ed`) exists
   as an alternative; whether IT strands under the same conditions is
   also unverified -- root sent agentgrid-53 one message by that route
   at ~14:10 asking for a verify-and-repump behavior, and delivery of
   that message itself was never confirmed.

## Why this is expensive

A dispatch that lands in `sent/` and then strands is worse than a
failed one: the commander believes the lane was dispatched, the lane
idles, and the failure is only visible to a human walking the windows.
This is the L-UNHEARD shape (a detector/channel nobody reads) applied to
the delivery hop: the wire is not connected and every record says it is.

## Relation to the existing register

- **GRID-3** is the same machinery one gap over: `InputService.SendText`
  normalizes CRLF to LF because a WM_CHAR carriage return IS Enter to
  Windows Terminal, and sleeps at 128-character chunk boundaries; GRID-3
  worries a MULTI-line body splits at a burst boundary. Today's failure
  is the single-line sibling: the text arrives and the SUBMIT does not
  take -- Enter lost, Enter swallowed by a focus transition, or the
  recipient session holding the input in a queued/delay-send state it
  never releases.
- **GRID-4** (wedged WT UI thread) may be adjacent: a wedged or busy UI
  thread at the moment the Enter arrives would also eat the submit.

## Instruments the debug session should build first

1. **Read-back after send.** After `SendText` + Enter, read the prompt
   buffer back (the UIA `TextPattern` read already exists for prompt
   reads) and assert it is EMPTY; log and retry the Enter if not. This
   converts a silent strand into a counted, named event -- and is
   probably the fix as well as the instrument.
2. **Log focus/foreground transitions** around each delivery with
   timestamps, so the "catches a focusing" observation gets a
   correlation rather than a memory.
3. **Busy-vs-at-prompt arms.** Deliver to a session mid-turn and to one
   sitting at its prompt; today's evidence does not say whether busy
   state is the trigger. The dashboard's `atRest` field is the ground
   truth for the arm.
4. **The regression question.** Find what changed since the era Damian
   remembers as non-stranding: claude/WT versions, and whether the
   delay-send input state is new in the recipient UI.

## Workaround in force meanwhile (fleet side)

Register-first dispatching: assignments land in `CurrentPlan.md` on main
before any message, so a stranded message self-heals at the lane's next
merge-down; message volume held to course-corrections; root verifies
reaction (status/activity change) at each pulse and resends ONCE on no
reaction.
