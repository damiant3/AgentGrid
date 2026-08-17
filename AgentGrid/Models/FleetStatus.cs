using System;
using System.Collections.Generic;

namespace AgentGrid.Models;

// What AgentGrid can see about an agent without asking it: whether its terminal
// is up, how full its context window is, and when Claude Code last wrote to its
// transcript. Supplied by MainWindow, which owns the terminals.
record AgentObservation(bool TerminalRunning, int? ContextPercent, DateTime? LastActivityUtc);

// One agent's row in the fleet rollup.
//
// The two halves must stay distinguishable and are never merged into a single
// "state": State/Task/Claim/ReportedAt are what the agent SAYS, and a crashed or
// wedged agent goes on saying Working forever. TerminalRunning/LastActivity are
// what AgentGrid OBSERVES, and that half cannot lie. A manager assigning work off
// the self-report alone hands items to agents that are not there.
record FleetAgent(
    string Project,
    string Agent,
    AgentState State,
    string? Task,
    IReadOnlyList<string> Claim,
    DateTime? ReportedAt,
    bool TerminalRunning,
    int? ContextPercent,
    DateTime? LastActivityUtc,
    AgentState BuildState,
    IReadOnlyList<string> ConflictsWith);

// The whole domain in one file. The unit is the Perforce main, not the project:
// a fleet larger than one tab is split across several project configs that all
// submit to the same main, and an agent reading a per-project rollup would see
// half its fleet.
record FleetStatus(
    string Domain,
    DateTime UpdatedAt,
    string? TokenHolder,
    double? TokenHeldMinutes,
    IReadOnlyList<string> Queue,
    IReadOnlyList<FleetAgent> Agents);
