using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AgentGrid.Models;

public class AppConfig
{
    public string? ActiveProjectId { get; set; }
    public List<string> TabbedProjectIds { get; set; } = [];
    public string? ActiveTabProjectId { get; set; }
    public List<string> RecentProjectIds { get; set; } = [];
    public string DefaultBaseDirectory { get; set; } = @"D:\Projects";
    public string ClaudeModel { get; set; } = "claude-opus-5[1m]";
}

public class ProjectConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public string BaseDirectory { get; set; } = "";
    public WorkspaceStrategy DefaultStrategy { get; set; } = WorkspaceStrategy.AutoDetect;
    public string InitPromptTemplate { get; set; } = DefaultInitPrompt;
    public string ParkPromptTemplate { get; set; } = DefaultParkPrompt;
    public string SidecarRoot { get; set; } = "";
    public int AgentCount { get; set; } = 4;
    public bool IsArchived { get; set; }
    public List<AgentConfig> Agents { get; set; } = [];
    public List<PluginButton> PluginButtons { get; set; } = [];

    // Project-level model. Empty means inherit AppConfig.ClaudeModel.
    // Individual agents can override this via AgentConfig.Model.
    public string ClaudeModel { get; set; } = "";

    // Depot path of the integration target the fleet races to, e.g.
    // "//Codex/main/...". Drives the coordination service's head-CL checks
    // when granting build tokens. Empty disables Perforce checks (the
    // queue still serializes builds).
    public string P4MainPath { get; set; } = "";

    // Workspace-relative path fragments whose modification can invalidate a
    // gate run, e.g. ["codex/compiler/", "codex/foreword/", "seed/"]. A build
    // request whose shelved files touch none of them is refused: it did not
    // need the token and queueing for it starves the agents that do. Empty
    // disables the check, so a project that has never said what affects its
    // seed keeps queueing everything.
    public List<string> SeedPaths { get; set; } = [];

    // Models offered in the model pickers; the field stays free-text editable.
    public static readonly string[] KnownModels =
    [
        "claude-opus-5[1m]",
        "claude-opus-5",
        "claude-opus-4-8[1m]",
        "claude-opus-4-8",
        "claude-fable-5",
        "claude-sonnet-5",
        "claude-haiku-4-5-20251001",
        "claude-opus-4-6[1m]",
    ];

    public const string DefaultInitPrompt =
        "Hello! Please read CLAUDE.md, check your memory for handoff instructions, " +
        "review any stale handoffs, and report ready status.";

    // Sent to every running agent by the toolbar's Park Fleet button, before the
    // human steps away. The point is to spend the fleet's context while its prompt
    // caches are still WARM: compacting now costs a cached read and leaves each
    // agent small, so the first turn after the break re-sends tens of thousands of
    // tokens instead of hundreds of thousands. Compacting after the wake would pay
    // the full uncached read first and save nothing on the turn that hurt.
    //
    // Two constraints on anything written here, both load-bearing:
    //
    // - It must be ONE LINE. A body with a line break can submit at the break and
    //   send its tail as a second prompt (see GRID-3 in agentgrid-backlog.md).
    // - A slash command only runs as one when the line STARTS with it, so the
    //   guidance rides as arguments to /compact rather than as a sentence before
    //   it. "Write your state, then /compact" is read as prose and compacts
    //   nothing.
    public const string DefaultParkPrompt =
        "/compact Preserve exactly: what is shelved and its CL number, what is " +
        "mid-gate, the next action you intended to take, and any claim you hold.";
}

public class PluginButton
{
    public string Label { get; set; } = "";
    public string Command { get; set; } = "";
    public string Color { get; set; } = "#2A6A6A";
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WorkspaceStrategy { AutoDetect, FullClone, Worktree }

public class AgentConfig
{
    public string Name { get; set; } = "";
    public string WorkDir { get; set; } = "";
    public string AccentColor { get; set; } = "#264F78";
    public WorkspaceStrategy? StrategyOverride { get; set; }
    public string? InitPromptOverride { get; set; }

    // Null/empty means inherit the project (or app) model.
    public string? Model { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentState { Idle, Launching, Initializing, Working, Building, WaitingForBuild, Error }

public class AgentStatus
{
    public AgentState State { get; set; } = AgentState.Idle;
    public string? Task { get; set; }
    public DateTime? Timestamp { get; set; }

    // Where this agent is working: path fragments, subsystems, whatever names the
    // ground it is standing on. Two agents whose claims overlap are about to
    // collide, which is the thing a manager agent needs to see and cannot infer
    // from Task prose.
    public List<string> Claim { get; set; } = [];
}

// Body of a sidecar build-request file. An empty file is the legacy form
// (queued with no Perforce verification). See docs/Agents/CoordinationProtocol.md.
public class BuildRequest
{
    public int? Cl { get; set; }
    public string? Note { get; set; }
}
