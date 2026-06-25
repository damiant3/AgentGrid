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
    public string DefaultBaseDirectory { get; set; } = "";
    public string ClaudeModel { get; set; } = "claude-sonnet-4-6";
}

public class ProjectConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public string BaseDirectory { get; set; } = "";
    public WorkspaceStrategy DefaultStrategy { get; set; } = WorkspaceStrategy.AutoDetect;
    public string InitPromptTemplate { get; set; } = DefaultInitPrompt;
    public string SidecarRoot { get; set; } = "";
    public int AgentCount { get; set; } = 4;
    public bool IsArchived { get; set; }
    public List<AgentConfig> Agents { get; set; } = [];
    public List<PluginButton> PluginButtons { get; set; } = [];

    public const string DefaultInitPrompt =
        "Hello! Please read CLAUDE.md, check your memory for handoff instructions, " +
        "review any stale handoffs, and report ready status.";

    public static List<PluginButton> DefaultPluginButtons =>
    [
        new() { Label = "Merge Down", Command = "please run a merge-down from main into my stream, resolve, and submit", Color = "#2A5A2A" },
        new() { Label = "Copy Up", Command = "please copy-up my stream to main, resolve, and submit", Color = "#2A4A6A" },
    ];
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
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentState { Idle, Launching, Initializing, Working, Building, WaitingForBuild, Error }

public class AgentStatus
{
    public AgentState State { get; set; } = AgentState.Idle;
    public string? Task { get; set; }
    public DateTime? Timestamp { get; set; }
}
