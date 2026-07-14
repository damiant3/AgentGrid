using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using AgentGrid.Services;

namespace AgentGrid.Models;

record AgentSlot(string Name, string WorkDir, Color Accent,
    Border Host, Border Frame, System.Diagnostics.Process? Proc, IntPtr Hwnd,
    Ellipse StatusDot, TextBlock TaskLabel, Button CancelBuildBtn, AgentState State);

class ProjectTabState
{
    public ProjectConfig Project { get; }
    public BuildQueueService BuildQueue { get; }
    public List<AgentSlot> Slots { get; } = [];
    public HashSet<IntPtr> OwnedHwnds { get; } = [];
    public HashSet<IntPtr> PreExistingHwnds { get; set; } = [];
    public Dictionary<IntPtr, (int Left, int Top, int Right, int Bottom)> LastKnownPositions { get; } = [];
    public HashSet<uint> LaunchedPids { get; } = [];
    public List<Brush> AccentBrushes { get; } = [];
    public int FocusedSlot { get; set; } = -1;

    public Grid ContentGrid { get; set; } = null!;
    public Border TabButton { get; set; } = null!;

    public RowDefinition? Row0 { get; set; }
    public RowDefinition? Row2 { get; set; }
    public ColumnDefinition? Col0 { get; set; }
    public ColumnDefinition? Col2 { get; set; }

    public ProjectTabState(ProjectConfig project)
    {
        Project = project;
        BuildQueue = new BuildQueueService(project);
    }
}
