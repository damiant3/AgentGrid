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
    Ellipse StatusDot, TextBlock ContextText, Button CancelBuildBtn, AgentState State,
    TextBox Compose, TextBlock HeldText, Border ComposeBar);

class ProjectTabState
{
    public ProjectConfig Project { get; }

    // Assigned by MainWindow from its per-Perforce-main registry, NOT constructed
    // here: two project configs that submit to the same main share one token, so
    // they share one service. See MainWindow.QueueForDomain.
    public BuildQueueService BuildQueue { get; set; } = null!;
    public List<AgentSlot> Slots { get; } = [];
    public HashSet<IntPtr> OwnedHwnds { get; } = [];
    public HashSet<IntPtr> PreExistingHwnds { get; set; } = [];
    public Dictionary<IntPtr, (int Left, int Top, int Right, int Bottom)> LastKnownPositions { get; } = [];
    public HashSet<uint> LaunchedPids { get; } = [];
    public List<Brush> AccentBrushes { get; } = [];
    public int FocusedSlot { get; set; } = -1;

    // Last build-queue rollup we logged for this project, so Poll only logs changes.
    public string LastQueueSummary { get; set; } = "";

    // Last coordinator/observer role we logged, same reason.
    public string LastCoordinatorRole { get; set; } = "";

    public Grid ContentGrid { get; set; } = null!;
    public Border TabButton { get; set; } = null!;

    public RowDefinition? Row0 { get; set; }
    public RowDefinition? Row2 { get; set; }
    public ColumnDefinition? Col0 { get; set; }
    public ColumnDefinition? Col2 { get; set; }

    public ProjectTabState(ProjectConfig project)
    {
        Project = project;
    }
}
