# AgentGrid -- open capabilities

Domain backlog, same rules as the Codex app and quire registers: an entry
says what is still missing and nothing else, a closed entry is DELETED
rather than annotated, and a gap that is still real is never quietly
dropped. Every claim here is measured or carries a file and line; a
number nobody re-measured is not evidence.

| # | Capability | State of the gap |
|---|---|---|
| GRID-2 | **Nothing in this repo exercises the coordination queue, so every claim about it is an assertion with no runner** | There is no .sln, no test project, and no runner of any kind: `dotnet build AgentGrid/AgentGrid.csproj` is the whole of verification, and it type-checks the queue without ever running it. The protocol paths that decide who gates against main -- admission order across a coordinator restart, the shelve gate, the seed-path refusal, single-grant under the cross-process lock, adoption of an outstanding grant on failover, withdrawal of a cancelled request -- are all reachable only by driving five live agents and a real Perforce server, which is why each of them has been found in the field rather than at a desk. `BuildQueueService` touches the filesystem for its inputs (mailbox directories) and shells out to `p4` for its checks, so the arm is a fake sidecar root plus a stub for `RunP4`, neither of which exists. **Cost when it fires:** a queue bug is not visible until it has already stranded or double-granted a lane, and the measurement then costs a fleet afternoon. Every entry this register has closed so far was found that way. |
