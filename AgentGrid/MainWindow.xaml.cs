using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using AgentGrid.Models;
using AgentGrid.Services;

namespace AgentGrid;

public partial class MainWindow : Window
{
    [DllImport("user32.dll")] static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int idx, int val);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int idx);
    [DllImport("user32.dll")] static extern bool MoveWindow(IntPtr h, int x, int y, int w, int ht, bool repaint);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, char[] buf, int max);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    const int GWL_STYLE = -16;
    const int GWL_EXSTYLE = -20;
    const int WS_CHILD = 0x40000000;
    const int WS_VISIBLE = 0x10000000;
    const int WS_CAPTION = 0x00C00000;
    const int WS_THICKFRAME = 0x00040000;
    const int WS_SYSMENU = 0x00080000;
    const int WS_EX_APPWINDOW = 0x00040000;
    const int SW_HIDE = 0;
    const int SW_SHOW = 5;
    const uint WM_CLOSE = 0x0010;

    readonly Dictionary<string, ProjectTabState> _tabs = [];
    string? _activeTabId;

    // One coordination service per Perforce main, NOT per project. Two project
    // configs that submit to the same main are one critical section: Codex was
    // split across two tabs and each handed out its own build token, so an agent
    // in one tab could be cleared to gate and copy up while an agent in the other
    // held the token for the same //Codex/main. Tabs sharing a domain share the
    // service, the queue, the token, and the toolbar readout.
    readonly Dictionary<string, BuildQueueService> _queues = [];

    // Set once the window is closing. Killing an agent normally releases whatever
    // it held -- but the app EXITING is not the fleet giving up its build queue.
    // Without this, OnClosed kills every slot, each KillAgent calls RemoveAgent,
    // and the mailboxes are wiped: the outstanding grant and every queued request
    // deleted from disk. Restarting AgentGrid would then silently strand every
    // agent that was in line. Shutdown leaves the mailbox exactly as it is; the
    // next coordinator adopts the grant and re-admits the requests.
    bool _shuttingDown;
    readonly HashSet<IntPtr> _preExistingHwnds = [];
    bool _loadingToolbar;

    // Activity log, shown by the Log button. In memory only; capped so a
    // multi-day session cannot grow it without bound.
    const int MaxLogEntries = 2000;
    readonly ObservableCollection<string> _log = [];
    Window? _logWindow;
    ListBox? _logList;

    readonly AppConfig _appConfig;
    readonly ProjectService _projectService;

    DispatcherTimer? _dropTimer;
    DispatcherTimer? _stateTimer;
    DispatcherTimer? _focusTimer;

    static readonly Brush HighlightBrush = MakeFrozenBrush(0x00, 0xAA, 0xFF);
    static readonly Brush ActiveTabBrush = MakeFrozenBrush(0x33, 0x33, 0x33);
    static readonly Brush InactiveTabBrush = MakeFrozenBrush(0x22, 0x22, 0x22);
    static readonly Brush TabHoverBrush = MakeFrozenBrush(0x2A, 0x2A, 0x2A);
    static Brush MakeFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }
    static readonly Thickness HighlightThickness = new(3);
    static readonly Thickness NormalThickness = new(2);

    static readonly Brush IdleQueueBrush = MakeFrozenBrush(0x77, 0x77, 0x77);
    static readonly Brush HeldQueueBrush = MakeFrozenBrush(0x55, 0xAA, 0xFF);
    static readonly Brush LongHoldBrush = MakeFrozenBrush(0xCC, 0x88, 0x33);

    // A gate run is ~10 minutes. Past this, the holder is likely doing work that
    // protocol rule 8 says to do WITHOUT the token, and is starving the others.
    static readonly TimeSpan LongHold = TimeSpan.FromMinutes(30);

    static readonly Brush ContextIdleBrush = MakeFrozenBrush(0x99, 0x99, 0x99);
    static readonly Brush ContextHalfBrush = MakeFrozenBrush(0xE0, 0xC0, 0x30);
    static readonly Brush ContextFullBrush = MakeFrozenBrush(0xFF, 0x6A, 0x00);

    public MainWindow(AppConfig appConfig, ProjectService projectService)
    {
        _appConfig = appConfig;
        _projectService = projectService;

        InitializeComponent();

        _preExistingHwnds = SnapshotVisibleWindows();

        BtnLaunchAll.Click += (_, _) => LaunchAll(resume: false);
        BtnResumeAll.Click += (_, _) => LaunchAll(resume: true);
        BtnKillAll.Click += (_, _) => ConfirmKillAll();
        BtnEditProject.Click += (_, _) => EditProject();
        BtnArchivedProjects.Click += (_, _) => ShowArchivedProjects();
        BtnLog.Click += (_, _) => ShowLog();
        BtnDashboard.Click += (_, _) => ShowDashboard();

        BtnPromote.Visibility = Promote.CanPromote ? Visibility.Visible : Visibility.Collapsed;
        BtnPromote.Click += (_, _) => PromoteToStable();

        foreach (var m in ProjectConfig.KnownModels)
            CmbModel.Items.Add(m);
        CmbModel.SelectionChanged += (_, _) => ApplyModelOverride();
        CmbModel.LostFocus += (_, _) => ApplyModelOverride();

        foreach (var projId in _appConfig.TabbedProjectIds.ToList())
        {
            var project = _projectService.LoadProject(projId);
            if (project != null)
                AddProjectTab(project);
        }

        BuildTabStrip();

        if (_tabs.Count > 0)
        {
            var startTab = _appConfig.ActiveTabProjectId ?? _tabs.Keys.First();
            if (_tabs.ContainsKey(startTab))
                SwitchToTab(startTab);
            else
                SwitchToTab(_tabs.Keys.First());
        }

        SizeChanged += (_, _) => RelayoutAll();

        _dropTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _dropTimer.Tick += (_, _) => CheckForDroppedWindows();
        _dropTimer.Start();

        _stateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _stateTimer.Tick += (_, _) => PollAgentStates();
        _stateTimer.Start();

        _focusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _focusTimer.Tick += (_, _) => PollCursorFocus();
        _focusTimer.Start();
    }

    // --- Tab Management ---

    // "//Codex/main/" and "//Codex/main/..." are the same main and must land in
    // the same domain. A project with no P4MainPath keeps its own id as the
    // domain -- there is no shared main to race over, and the id keeps its
    // existing "<id>.coordinator" lock file.
    static string DomainKey(ProjectConfig project)
    {
        var path = project.P4MainPath.Trim();
        if (string.IsNullOrEmpty(path)) return project.Id;

        if (path.EndsWith("...")) path = path[..^3];
        return path.Trim('/').ToLowerInvariant();
    }

    BuildQueueService QueueForDomain(ProjectConfig project)
    {
        var domain = DomainKey(project);
        if (_queues.TryGetValue(domain, out var existing))
        {
            existing.AddProject(project);
            return existing;
        }

        var service = new BuildQueueService(domain, project);
        // Routed across every tab in the domain, not bound to one: the agent a
        // grant is addressed to may live in a different tab than the request that
        // freed the token.
        service.PostToAgent = PostToAgentTerminal;
        service.ObserveAgent = ObserveAgent;
        _queues[domain] = service;
        return service;
    }

    void AddProjectTab(ProjectConfig project)
    {
        var tab = new ProjectTabState(project);
        tab.BuildQueue = QueueForDomain(project);
        tab.PreExistingHwnds = SnapshotVisibleWindows();
        tab.ContentGrid = new Grid();
        tab.ContentGrid.Visibility = Visibility.Collapsed;
        ContentArea.Children.Add(tab.ContentGrid);

        BuildGridForTab(tab);
        EnsureSidecarDirs(tab);

        _tabs[project.Id] = tab;
    }

    void RemoveProjectTab(string projectId)
    {
        if (!_tabs.TryGetValue(projectId, out var tab)) return;

        for (int i = 0; i < tab.Slots.Count; i++)
            KillAgent(tab, i);

        // Only when the LAST project in the domain closes. Releasing on the first
        // would drop the token another still-open tab's fleet is queueing on.
        if (tab.BuildQueue.RemoveProject(projectId) == 0)
        {
            tab.BuildQueue.ReleaseLock();
            _queues.Remove(DomainKey(tab.Project));
        }

        ContentArea.Children.Remove(tab.ContentGrid);
        _tabs.Remove(projectId);

        _appConfig.TabbedProjectIds.Remove(projectId);
        if (_appConfig.ActiveTabProjectId == projectId)
            _appConfig.ActiveTabProjectId = _appConfig.TabbedProjectIds.FirstOrDefault();
        _projectService.SaveAppConfig(_appConfig);

        if (_activeTabId == projectId)
        {
            _activeTabId = null;
            if (_tabs.Count > 0)
                SwitchToTab(_tabs.Keys.First());
            else
                UpdateToolbar(null);
        }

        BuildTabStrip();
    }

    void SwitchToTab(string projectId)
    {
        if (!_tabs.TryGetValue(projectId, out var newTab)) return;

        // Hide outgoing tab's windows
        if (_activeTabId != null && _tabs.TryGetValue(_activeTabId, out var oldTab) && _activeTabId != projectId)
        {
            foreach (var slot in oldTab.Slots)
                if (slot.Hwnd != IntPtr.Zero)
                    ShowWindow(slot.Hwnd, SW_HIDE);
            oldTab.ContentGrid.Visibility = Visibility.Collapsed;
        }

        _activeTabId = projectId;
        newTab.ContentGrid.Visibility = Visibility.Visible;

        _appConfig.ActiveTabProjectId = projectId;
        _projectService.SaveAppConfig(_appConfig);

        UpdateToolbar(newTab);
        UpdateTabStripHighlight();

        Dispatcher.InvokeAsync(() =>
        {
            for (int i = 0; i < newTab.Slots.Count; i++)
            {
                if (newTab.Slots[i].Hwnd != IntPtr.Zero)
                {
                    ShowWindow(newTab.Slots[i].Hwnd, SW_SHOW);
                    RepositionSlot(newTab, i);
                }
            }
        }, DispatcherPriority.Render);
    }

    void UpdateToolbar(ProjectTabState? tab)
    {
        TxtProjectName.Text = tab?.Project.Name ?? "";
        Title = $"AgentGrid [{AppInfo.Channel}] {AppInfo.Version}"
              + (tab != null ? $" -- {tab.Project.Name}" : "");

        _loadingToolbar = true;
        CmbModel.Text = EffectiveProjectModel(tab);
        CmbModel.IsEnabled = tab != null;
        _loadingToolbar = false;
    }

    // The project default model shown in the toolbar. Empty project model
    // falls back to the app-level default so the box is never blank.
    string EffectiveProjectModel(ProjectTabState? tab)
    {
        if (tab == null) return "";
        return string.IsNullOrWhiteSpace(tab.Project.ClaudeModel)
            ? _appConfig.ClaudeModel
            : tab.Project.ClaudeModel;
    }

    // Toolbar override: sets the active project's default model. Applies to
    // future launches only -- running terminals are left untouched.
    void ApplyModelOverride()
    {
        if (_loadingToolbar) return;
        if (_activeTabId == null || !_tabs.TryGetValue(_activeTabId, out var tab)) return;

        var model = CmbModel.Text.Trim();
        if (model == EffectiveProjectModel(tab)) return;

        tab.Project.ClaudeModel = model;
        _projectService.SaveProject(tab.Project);
    }

    // Model resolution: agent override -> project default -> app default.
    string ResolveModel(ProjectTabState tab, int idx)
    {
        var agent = tab.Project.Agents[idx];
        if (!string.IsNullOrWhiteSpace(agent.Model)) return agent.Model!.Trim();
        if (!string.IsNullOrWhiteSpace(tab.Project.ClaudeModel)) return tab.Project.ClaudeModel.Trim();
        return _appConfig.ClaudeModel;
    }

    // --- Tab Strip UI ---

    void BuildTabStrip()
    {
        TabStrip.Children.Clear();

        foreach (var kvp in _tabs)
        {
            var tab = kvp.Value;
            var projId = kvp.Key;

            var closeBtn = new Button
            {
                Content = "x", FontSize = 9, Padding = new Thickness(3, 0, 3, 0),
                Margin = new Thickness(6, 0, 0, 0),
                Background = Brushes.Transparent, Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)),
                BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
            };
            var closeProjId = projId;
            closeBtn.Click += (_, e) => { e.Handled = true; ArchiveTab(closeProjId); };

            var label = new TextBlock
            {
                Text = tab.Project.Name, Foreground = Brushes.White,
                FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            };

            var innerPanel = new StackPanel { Orientation = Orientation.Horizontal };
            innerPanel.Children.Add(label);
            innerPanel.Children.Add(closeBtn);

            var tabBtn = new Border
            {
                Child = innerPanel, Padding = new Thickness(12, 6, 8, 6),
                Margin = new Thickness(1, 2, 1, 0), Cursor = Cursors.Hand,
                Background = projId == _activeTabId ? ActiveTabBrush : InactiveTabBrush,
                CornerRadius = new CornerRadius(4, 4, 0, 0),
            };
            var switchId = projId;
            tabBtn.MouseLeftButtonDown += (_, _) => SwitchToTab(switchId);
            tabBtn.MouseEnter += (_, _) => { if (switchId != _activeTabId) tabBtn.Background = TabHoverBrush; };
            tabBtn.MouseLeave += (_, _) => { tabBtn.Background = switchId == _activeTabId ? ActiveTabBrush : InactiveTabBrush; };

            tab.TabButton = tabBtn;
            TabStrip.Children.Add(tabBtn);
        }

        // "+" button to add new project
        var addBtn = new Border
        {
            Child = new TextBlock { Text = "+", Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)),
                FontSize = 14, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center },
            Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(2, 2, 0, 0),
            Background = Brushes.Transparent, Cursor = Cursors.Hand,
            CornerRadius = new CornerRadius(4, 4, 0, 0),
        };
        addBtn.MouseLeftButtonDown += (_, _) => AddNewProject();
        addBtn.MouseEnter += (_, _) => addBtn.Background = TabHoverBrush;
        addBtn.MouseLeave += (_, _) => addBtn.Background = Brushes.Transparent;
        TabStrip.Children.Add(addBtn);
    }

    void UpdateTabStripHighlight()
    {
        foreach (var kvp in _tabs)
            kvp.Value.TabButton.Background = kvp.Key == _activeTabId ? ActiveTabBrush : InactiveTabBrush;
    }

    void ArchiveTab(string projectId)
    {
        if (!_tabs.TryGetValue(projectId, out var tab)) return;

        bool hasRunning = tab.Slots.Any(s => s.Hwnd != IntPtr.Zero);
        if (hasRunning)
        {
            if (MessageBox.Show($"Archive \"{tab.Project.Name}\"? Running agents will be killed.",
                    "Archive Project", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
        }

        tab.Project.IsArchived = true;
        _projectService.SaveProject(tab.Project);
        RemoveProjectTab(projectId);
    }

    void AddNewProject()
    {
        var setup = new ProjectSetupWindow(_projectService, _appConfig);
        setup.Owner = this;
        if (setup.ShowDialog() == true && setup.ResultProject != null)
        {
            var project = setup.ResultProject;
            if (!_appConfig.TabbedProjectIds.Contains(project.Id))
                _appConfig.TabbedProjectIds.Add(project.Id);
            _appConfig.ActiveTabProjectId = project.Id;
            _projectService.SaveAppConfig(_appConfig);

            AddProjectTab(project);
            BuildTabStrip();
            SwitchToTab(project.Id);
        }
    }

    void ShowArchivedProjects()
    {
        var allProjects = _projectService.ListProjects();
        var archived = allProjects.Where(p => p.IsArchived).ToList();

        if (archived.Count == 0)
        {
            MessageBox.Show("No archived projects.", "Archived Projects",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var listWin = new Window
        {
            Title = "Archived Projects", Width = 500, Height = 400,
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
        };

        var panel = new DockPanel { Margin = new Thickness(16) };

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };
        DockPanel.SetDock(btnPanel, Dock.Bottom);

        var btnUnarchive = new Button
        {
            Content = "Unarchive", Padding = new Thickness(16, 5, 16, 5),
            Background = new SolidColorBrush(Color.FromRgb(0x26, 0x4F, 0x78)),
            Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
            Margin = new Thickness(0, 0, 8, 0), FontSize = 12,
        };
        var btnClose = new Button
        {
            Content = "Close", Padding = new Thickness(16, 5, 16, 5),
            Background = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
            Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
            FontSize = 12,
        };
        btnPanel.Children.Add(btnUnarchive);
        btnPanel.Children.Add(btnClose);
        panel.Children.Add(btnPanel);

        var listView = new ListView
        {
            Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
            ItemsSource = archived,
        };
        var gridView = new GridView();
        gridView.Columns.Add(new GridViewColumn
        {
            Header = "Name", Width = 180,
            DisplayMemberBinding = new System.Windows.Data.Binding("Name"),
        });
        gridView.Columns.Add(new GridViewColumn
        {
            Header = "Directory", Width = 260,
            DisplayMemberBinding = new System.Windows.Data.Binding("BaseDirectory"),
        });
        listView.View = gridView;
        panel.Children.Add(listView);

        btnClose.Click += (_, _) => listWin.Close();
        btnUnarchive.Click += (_, _) =>
        {
            if (listView.SelectedItem is not ProjectConfig selected) return;
            selected.IsArchived = false;
            _projectService.SaveProject(selected);

            if (!_appConfig.TabbedProjectIds.Contains(selected.Id))
                _appConfig.TabbedProjectIds.Add(selected.Id);
            _appConfig.ActiveTabProjectId = selected.Id;
            _projectService.SaveAppConfig(_appConfig);

            AddProjectTab(selected);
            BuildTabStrip();
            SwitchToTab(selected.Id);
            listWin.Close();
        };

        listWin.Content = panel;
        listWin.ShowDialog();
    }

    // Ship the build you just smoke-tested, from the window you smoke-tested it
    // in. The copy is safe with stable running (files are renamed aside), but a
    // RELAUNCH is only offered when this is the only instance -- otherwise it
    // would raise a second stable alongside the live one.
    void PromoteToStable()
    {
        if (MessageBox.Show(
                $"Promote this build to stable?\n\n{AppInfo.Version}\n\n" +
                "The current stable is archived first. A running stable keeps its\n" +
                "build until it is relaunched.",
                "Promote to Stable", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes)
            return;

        string archive;
        try
        {
            archive = Promote.Run();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Promote failed:\n{ex.Message}", "Promote to Stable",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        AppendLog("deploy", $"promoted {AppInfo.Version} to stable (previous stable archived to {archive})");

        if (!Promote.IsOnlyInstance)
        {
            MessageBox.Show(
                "Promoted.\n\nAnother AgentGrid is running, so stable was not relaunched.\n" +
                "Close it and launch from the AgentGrid shortcut to pick this build up.",
                "Promote to Stable", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        bool agentsRunning = _tabs.Values.Any(t => t.Slots.Any(s => s.Hwnd != IntPtr.Zero));
        var prompt = agentsRunning
            ? "Promoted.\n\nRelaunch as stable now? This kills the agents running in this window."
            : "Promoted.\n\nRelaunch as stable now?";

        if (MessageBox.Show(prompt, "Promote to Stable",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            Process.Start(new ProcessStartInfo(Promote.StableExe) { UseShellExecute = true });
            Close(); // OnClosed kills this window's agents and releases its locks
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not launch stable:\n{ex.Message}", "Promote to Stable",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    void EditProject()
    {
        if (_activeTabId == null || !_tabs.TryGetValue(_activeTabId, out var tab)) return;

        // The editor mutates tab.Project in place and saves it to disk, so the
        // config is already live once the dialog closes.
        var editor = new ProjectEditWindow(tab.Project, _appConfig, _projectService);
        editor.Owner = this;
        if (editor.ShowDialog() == true && editor.Saved)
        {
            RehomeQueue(tab);
            RefreshTabPreservingAgents(tab);
            BuildTabStrip();
            UpdateToolbar(tab);
        }
    }

    // Editing P4MainPath moves a project into (or out of) a shared critical
    // section, so the tab has to change services. Without this, setting the Codex
    // main on a second Codex tab would save the field and change nothing: the tab
    // would keep granting from its own private queue.
    void RehomeQueue(ProjectTabState tab)
    {
        var domain = DomainKey(tab.Project);
        if (_queues.TryGetValue(domain, out var current) && ReferenceEquals(current, tab.BuildQueue))
            return;

        var previous = tab.BuildQueue;
        if (previous.RemoveProject(tab.Project.Id) == 0)
        {
            previous.ReleaseLock();
            var stale = _queues.FirstOrDefault(kv => ReferenceEquals(kv.Value, previous)).Key;
            if (stale != null) _queues.Remove(stale);
        }

        tab.BuildQueue = QueueForDomain(tab.Project);
        AppendLog(tab.Project.Name, $"build coordination domain: {domain}");
    }

    // Rebuild a tab's grid to pick up edited names/colors/dirs/plugin buttons
    // WITHOUT tearing down running terminals. The embedded terminal windows stay
    // parented to this window throughout; we just carry their handles into the
    // freshly built slots and reposition them. Agent count is fixed after
    // creation, so slot indices map 1:1 across the rebuild.
    void RefreshTabPreservingAgents(ProjectTabState tab)
    {
        var live = new (IntPtr Hwnd, Process? Proc, AgentState State)[tab.Slots.Count];
        for (int i = 0; i < tab.Slots.Count; i++)
            live[i] = (tab.Slots[i].Hwnd, tab.Slots[i].Proc, tab.Slots[i].State);

        BuildGridForTab(tab);
        EnsureSidecarDirs(tab);

        for (int i = 0; i < tab.Slots.Count && i < live.Length; i++)
        {
            if (live[i].Hwnd == IntPtr.Zero) continue;
            tab.Slots[i] = tab.Slots[i] with
            {
                Hwnd = live[i].Hwnd, Proc = live[i].Proc, State = live[i].State,
            };
            tab.Slots[i].StatusDot.Fill = StateBrush(live[i].State);
        }

        Dispatcher.InvokeAsync(() =>
        {
            for (int i = 0; i < tab.Slots.Count; i++)
            {
                if (tab.Slots[i].Hwnd == IntPtr.Zero) continue;
                ShowWindow(tab.Slots[i].Hwnd, SW_SHOW);
                RepositionSlot(tab, i);
            }
        }, DispatcherPriority.Render);
    }

    void EnsureSidecarDirs(ProjectTabState tab)
    {
        tab.BuildQueue.EnsureSidecarDirs();
    }

    // Coordination messages land in the agent's Claude prompt. Dropped if the
    // terminal isn't running -- the grant file in the sidecar dir is the
    // durable half of the notification, and the log records the drop.
    void PostToAgentTerminal(string agentName, string message)
    {
        if (HoldFor(agentName))
        {
            var pending = _heldForAgent.TryGetValue(agentName, out var list) ? list : _heldForAgent[agentName] = [];
            pending.Add(message);
            ShowHeldCount(agentName, pending.Count);
            AppendLog(agentName, $"(HELD -- you are composing) {message}");
            return;
        }

        foreach (var tab in _tabs.Values)
        {
            var idx = tab.Slots.FindIndex(s => s.Name == agentName);
            if (idx < 0) continue;

            bool delivered = tab.Slots[idx].Hwnd != IntPtr.Zero;
            AppendLog($"{tab.Project.Name}/{agentName}",
                delivered ? message : $"(NOT DELIVERED -- terminal not running) {message}");

            SendTextToAgent(tab, idx, message);
            return;
        }
    }

    // --- Focus Polling ---

    void PollCursorFocus()
    {
        if (_activeTabId == null || !_tabs.TryGetValue(_activeTabId, out var tab)) return;

        var myHwnd = new WindowInteropHelper(this).Handle;
        if (myHwnd == IntPtr.Zero) return;
        var fg = GetForegroundWindow();
        if (fg != myHwnd && !tab.OwnedHwnds.Contains(fg)) return;

        if (!GetCursorPos(out var pt)) return;

        try
        {
            var wpfPt = PointFromScreen(new Point(pt.X, pt.Y));
            for (int i = 0; i < tab.Slots.Count; i++)
            {
                var frame = tab.Slots[i].Frame;
                if (frame.ActualWidth <= 0 || frame.ActualHeight <= 0) continue;
                var topLeft = frame.TransformToAncestor(this).Transform(new Point(0, 0));
                var rect = new Rect(topLeft, new Size(frame.ActualWidth, frame.ActualHeight));
                if (rect.Contains(wpfPt))
                {
                    FocusSlot(tab, i);
                    return;
                }
            }
        }
        catch { }
    }

    void FocusSlot(ProjectTabState tab, int idx)
    {
        if (tab.FocusedSlot == idx) return;
        int prev = tab.FocusedSlot;
        tab.FocusedSlot = idx;

        if (prev >= 0 && prev < tab.Slots.Count)
        {
            tab.Slots[prev].Frame.BorderBrush = tab.AccentBrushes[prev];
            tab.Slots[prev].Frame.BorderThickness = NormalThickness;
        }

        tab.Slots[idx].Frame.BorderBrush = HighlightBrush;
        tab.Slots[idx].Frame.BorderThickness = HighlightThickness;

        if (tab.Slots[idx].Hwnd != IntPtr.Zero)
            InputService.FocusTerminal(tab.Slots[idx].Hwnd, new WindowInteropHelper(this).Handle);
    }

    // --- State Tracking ---

    void PollAgentStates()
    {
        // BEFORE the queues poll: their rollup reads this tick's observations
        // through ObserveAgent, and a stale one would publish a terminal that has
        // since died as running.
        RefreshObservations();

        // Once per SERVICE, not once per tab: two tabs sharing a domain share the
        // service, and polling it twice a tick would run the admission and grant
        // paths twice over the same mailboxes.
        foreach (var queue in _queues.Values)
            queue.Poll();

        foreach (var kvp in _tabs)
        {
            var tab = kvp.Value;

            for (int i = 0; i < tab.Slots.Count; i++)
            {
                var slot = tab.Slots[i];
                var buildState = tab.BuildQueue.GetBuildState(slot.Name);
                var sidecarStatus = tab.BuildQueue.GetAgentStatus(slot.Name);

                var cancelVis = buildState is AgentState.Building or AgentState.WaitingForBuild
                    ? Visibility.Visible : Visibility.Collapsed;
                if (slot.CancelBuildBtn.Visibility != cancelVis)
                    slot.CancelBuildBtn.Visibility = cancelVis;

                UpdateContextReadout(tab, i, slot);

                AgentState state;

                if (slot.Hwnd == IntPtr.Zero && slot.Proc == null)
                    state = AgentState.Idle;
                else if (buildState is AgentState.Building or AgentState.WaitingForBuild)
                    state = buildState;
                else if (slot.State is AgentState.Launching or AgentState.Initializing)
                    state = slot.State;
                else if (sidecarStatus != null)
                    state = sidecarStatus.State;
                else if (slot.Hwnd != IntPtr.Zero)
                    state = AgentState.Working;
                else
                    state = slot.State;

                if (state != slot.State)
                {
                    // The agent's self-reported task is worth logging, but not worth
                    // a label in the header: it painted over the buttons, and the
                    // status dot already carries the state.
                    var task = sidecarStatus?.Task;
                    AppendLog($"{tab.Project.Name}/{slot.Name}",
                        $"{slot.State} -> {state}" + (task != null ? $"  ({task})" : ""));

                    tab.Slots[i] = slot with { State = state };
                    slot.StatusDot.Fill = StateBrush(state);
                }
            }

            var summary = QueueSummary(tab);
            if (summary != tab.LastQueueSummary)
            {
                // Skip the startup transition into "idle" -- it is not a queue move.
                if (tab.LastQueueSummary != "")
                    AppendLog(tab.Project.Name, $"build queue: {summary}");
                tab.LastQueueSummary = summary;
            }

            UpdateCoordinatorState(tab);

            if (tab.Project.Id == _activeTabId)
                UpdateQueueReadout(tab);
        }

        if (_dashWindow != null)
            UpdateDashboard();
            SyncComposeFonts();
    }

    // Everything we can see about each agent without asking it, taken once a tick
    // and shared by the slot headers and the fleet rollup. Keyed by agent name,
    // which is already required to be unique across a domain's tabs (the mailbox
    // lookup in BuildQueueService assumes it).
    readonly Dictionary<string, AgentObservation> _observations = [];

    void RefreshObservations()
    {
        _observations.Clear();
        foreach (var tab in _tabs.Values)
            for (int i = 0; i < tab.Slots.Count; i++)
            {
                var slot = tab.Slots[i];
                var (pct, last, atRest) = ContextService.Observe(slot.WorkDir, ResolveModel(tab, i));
                _observations[slot.Name] = new AgentObservation(slot.Hwnd != IntPtr.Zero, pct, last, atRest);
            }
    }

    AgentObservation? ObserveAgent(string agentName) => _observations.GetValueOrDefault(agentName);

    // How full the agent's context window is, straight out of its transcript, so
    // it is current every turn -- including the turn right after Init, with
    // nothing to ask the agent for. Blank when there is no transcript to read
    // (never launched, or a Claude Code layout we no longer recognize): the
    // failure mode of an unreadable number must be silence, not a wrong number.
    void UpdateContextReadout(ProjectTabState tab, int idx, AgentSlot slot)
    {
        var pct = _observations.GetValueOrDefault(slot.Name)?.ContextPercent;
        var text = pct is int p ? $"{p}%" : "";
        if (slot.ContextText.Text == text) return;

        slot.ContextText.Text = text;
        slot.ContextText.Foreground =
            pct is int full && full >= 75 ? ContextFullBrush :
            pct is int half && half >= 50 ? ContextHalfBrush :
            ContextIdleBrush;
    }

    // The toolbar answers the only three questions the queue raises: who holds the
    // build token, how long they have held it, and who is behind them. A hold that
    // has run long is the signal to go look at that agent -- there is no timeout,
    // the human is the timeout (Cancel Build revokes it).
    void UpdateQueueReadout(ProjectTabState tab)
    {
        // An observer does not run the queue, so it has no holder to report. Say
        // that, rather than "free" -- which would read as "the token is available"
        // when the coordinating instance may well have just granted it.
        if (!tab.BuildQueue.IsCoordinator)
        {
            TxtQueue.Text = $"build token: coordinated by {tab.BuildQueue.CoordinatedBy}";
            TxtQueue.Foreground = IdleQueueBrush;
            return;
        }

        var holder = tab.BuildQueue.CurrentBuilder;
        if (holder == null)
        {
            TxtQueue.Text = "build token: free";
            TxtQueue.Foreground = IdleQueueBrush;
            return;
        }

        var held = tab.BuildQueue.TokenHeldFor ?? TimeSpan.Zero;
        var clock = held.TotalHours >= 1
            ? $"{(int)held.TotalHours}:{held.Minutes:00}:{held.Seconds:00}"
            : $"{held.Minutes:00}:{held.Seconds:00}";

        var waiting = tab.BuildQueue.GetQueueOrder().Where(n => n != holder).ToList();
        var queued = waiting.Count > 0 ? $"   queued: {string.Join(" > ", waiting)}" : "";

        TxtQueue.Text = $"build token: {holder} {clock}{queued}";
        TxtQueue.Foreground = held >= LongHold ? LongHoldBrush : HeldQueueBrush;
    }

    // Whether this instance coordinates a project can change while running: the
    // instance holding the lock may exit, and this one takes over on the next
    // tick. Log the transition and keep the toolbar honest about it.
    void UpdateCoordinatorState(ProjectTabState tab)
    {
        var role = tab.BuildQueue.IsCoordinator
            ? "coordinator"
            : $"observer -- coordinated by {tab.BuildQueue.CoordinatedBy}";

        if (role != tab.LastCoordinatorRole)
        {
            if (tab.LastCoordinatorRole != "")
                AppendLog(tab.Project.Name, $"role: {role}");
            tab.LastCoordinatorRole = role;
        }

        if (tab.Project.Id != _activeTabId) return;

        TxtProjectName.Text = tab.BuildQueue.IsCoordinator
            ? tab.Project.Name
            : $"{tab.Project.Name}  (read-only -- coordinated by {tab.BuildQueue.CoordinatedBy})";
    }

    static string QueueSummary(ProjectTabState tab)
    {
        var queue = tab.BuildQueue.GetQueueOrder();
        var builder = tab.BuildQueue.CurrentBuilder;
        if (builder == null && queue.Count == 0) return "idle";

        var parts = new List<string>();
        if (builder != null)
            parts.Add($"{builder}(building)");
        foreach (var name in queue.Where(n => n != builder))
            parts.Add($"{name}(waiting)");
        return string.Join(" -> ", parts);
    }

    // --- Activity Log ---

    void AppendLog(string source, string message)
    {
        _log.Add($"{DateTime.Now:HH:mm:ss}  {source}  {message}");
        while (_log.Count > MaxLogEntries) _log.RemoveAt(0);
        if (_logList != null && _log.Count > 0)
            _logList.ScrollIntoView(_log[^1]);
    }

    void ShowLog()
    {
        if (_logWindow != null)
        {
            _logWindow.Activate();
            return;
        }

        var list = new ListBox
        {
            ItemsSource = _log,
            Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
            BorderThickness = new Thickness(0),
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
            FontSize = 11,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);

        // Coordinator messages are long -- wrap rather than scroll sideways.
        var template = new DataTemplate();
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("."));
        text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        text.SetValue(TextBlock.ForegroundProperty,
            new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC)));
        template.VisualTree = text;
        list.ItemTemplate = template;

        var win = new Window
        {
            Title = "AgentGrid -- Activity Log",
            Width = 900, Height = 520,
            Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = list,
        };
        win.Closed += (_, _) => { _logWindow = null; _logList = null; };

        _logWindow = win;
        _logList = list;
        win.Show();

        if (_log.Count > 0) list.ScrollIntoView(_log[^1]);
    }

    // --- Fleet Dashboard ---
    //
    // One section per DOMAIN, not per tab. A fleet bigger than one grid is split
    // across several project configs that all submit to the same Perforce main,
    // and showing it per tab would put half the fleet behind a tab switch --
    // which is exactly the view a manager agent must not be given.

    Window? _dashWindow;
    TextBlock? _dashText;

    void ShowDashboard()
    {
        if (_dashWindow != null)
        {
            _dashWindow.Activate();
            return;
        }

        var text = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0xDD, 0xDD, 0xDD)),
            Margin = new Thickness(12),
        };

        var win = new Window
        {
            Title = "AgentGrid -- Fleet Dashboard",
            Width = 1100, Height = 520,
            Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer
            {
                Content = text,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
        };
        win.Closed += (_, _) => { _dashWindow = null; _dashText = null; };

        _dashWindow = win;
        _dashText = text;
        win.Show();

        UpdateDashboard();
    }

    void UpdateDashboard()
    {
        if (_dashText == null) return;

        var sb = new System.Text.StringBuilder();
        foreach (var queue in _queues.Values)
        {
            if (queue.Fleet is not FleetStatus fleet) continue;
            if (sb.Length > 0) sb.Append('\n');

            var role = queue.IsCoordinator ? "coordinator" : $"observer -- coordinated by {queue.CoordinatedBy}";
            // A project with no P4MainPath has its own id for a domain, which
            // names nothing a human recognizes. Head it with the projects instead.
            var heading = fleet.Domain.Contains('/')
                ? fleet.Domain
                : string.Join(" + ", fleet.Agents.Select(a => a.Project).Distinct());
            sb.Append($"{heading}    ({role})\n");

            var holder = fleet.TokenHolder;
            var waiting = fleet.Queue.Where(n => n != holder).ToList();
            sb.Append(holder == null
                ? "build token: free\n\n"
                : $"build token: {holder} {fleet.TokenHeldMinutes ?? 0:0.0}m" +
                  (waiting.Count > 0 ? $"   queued: {string.Join(" > ", waiting)}" : "") + "\n\n");

            sb.Append(Row("AGENT", "PROJECT", "SAYS", "SEEN", "TASK", "CLAIM", "CTX", "QUIET", "TERM"));
            foreach (var a in fleet.Agents)
                sb.Append(Row(
                    a.Agent,
                    a.Project,
                    a.BuildState is AgentState.Building or AgentState.WaitingForBuild
                        ? a.BuildState.ToString() : a.State.ToString(),
                    Seen(a),
                    a.Task ?? "--",
                    a.Claim.Count > 0 ? string.Join(" ", a.Claim) : "--",
                    a.ContextPercent is int p ? $"{p}%" : "--",
                    Quiet(a.LastActivityUtc),
                    a.TerminalRunning ? "up" : "down"));

            foreach (var a in fleet.Agents)
                foreach (var other in a.ConflictsWith)
                    if (string.CompareOrdinal(a.Agent, other) < 0)
                        sb.Append($"\n!  claim overlap: {a.Agent} <-> {other}   ({string.Join(" ", a.Claim)})");
        }

        _dashText.Text = sb.Length == 0 ? "No fleet yet." : sb.ToString();
    }

    // The observed half of "idle", which the agent cannot misreport: true when its
    // last turn ended, so it is sitting at the prompt. Kept separate from TERM
    // rather than folded into it, because the two are answers to different
    // questions and neither may hide the other. TERM is only what THIS instance
    // can see -- an observer owns no terminals and reads them all down -- whereas
    // this comes off the transcript and is the same from any instance.
    static string Seen(FleetAgent a) =>
        a.AtRest switch { true => "at rest", false => "working", _ => "--" };

    // Time since Claude Code last wrote the agent's transcript.
    static string Quiet(DateTime? lastActivityUtc)
    {
        if (lastActivityUtc is not DateTime last) return "--";
        var quiet = DateTime.UtcNow - last;
        if (quiet.TotalHours >= 1) return $"{(int)quiet.TotalHours}h{quiet.Minutes:00}";
        return $"{quiet.Minutes}:{quiet.Seconds:00}";
    }

    static string Row(string agent, string project, string says, string seen,
        string task, string claim, string ctx, string quiet, string term) =>
        Fit(agent, 8) + Fit(project, 11) + Fit(says, 15) + Fit(seen, 9) +
        Fit(task, 40) + Fit(claim, 26) + Fit(ctx, 6) + Fit(quiet, 8) + term + "\n";

    static string Fit(string s, int width) =>
        (s.Length > width - 1 ? s[..(width - 2)] + "~" : s).PadRight(width);

    static Brush StateBrush(AgentState state) => state switch
    {
        AgentState.Idle => new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)),
        AgentState.Launching => new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0x33)),
        AgentState.Initializing => new SolidColorBrush(Color.FromRgb(0x33, 0xCC, 0xCC)),
        AgentState.Working => new SolidColorBrush(Color.FromRgb(0x33, 0xCC, 0x33)),
        AgentState.Building => new SolidColorBrush(Color.FromRgb(0x33, 0x77, 0xCC)),
        AgentState.WaitingForBuild => new SolidColorBrush(Color.FromRgb(0xCC, 0x88, 0x33)),
        AgentState.Error => new SolidColorBrush(Color.FromRgb(0xCC, 0x33, 0x33)),
        _ => Brushes.Gray,
    };

    // --- Window Enumeration ---

    HashSet<IntPtr> SnapshotVisibleWindows()
    {
        var set = new HashSet<IntPtr>();
        EnumWindows((hwnd, _) => {
            if (IsWindowVisible(hwnd)) set.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return set;
    }

    IntPtr FindNewWindow(HashSet<IntPtr> before, string? matchDir = null)
    {
        IntPtr found = IntPtr.Zero;
        IntPtr fallback = IntPtr.Zero;
        EnumWindows((hwnd, _) => {
            if (!IsWindowVisible(hwnd)) return true;
            if (before.Contains(hwnd)) return true;
            int len = GetWindowTextLength(hwnd);
            if (len <= 0) return true;

            if (matchDir != null)
            {
                var title = GetTitle(hwnd);
                if (title.Contains(matchDir, StringComparison.OrdinalIgnoreCase) ||
                    title.Contains(System.IO.Path.GetFileName(matchDir), StringComparison.OrdinalIgnoreCase))
                {
                    found = hwnd;
                    return false;
                }
                fallback = hwnd;
                return true;
            }

            found = hwnd;
            return false;
        }, IntPtr.Zero);
        return found != IntPtr.Zero ? found : fallback;
    }

    static string GetTitle(IntPtr hwnd)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0) return "";
        var buf = new char[len + 1];
        GetWindowText(hwnd, buf, buf.Length);
        return new string(buf, 0, len);
    }

    void CheckForDroppedWindows()
    {
        var myHwnd = new WindowInteropHelper(this).Handle;
        if (myHwnd == IntPtr.Zero) return;

        var source = PresentationSource.FromVisual(this);
        if (source == null) return;
        var dpiX = source.CompositionTarget.TransformToDevice.M11;
        var dpiY = source.CompositionTarget.TransformToDevice.M22;

        EnumWindows((hwnd, _) => {
            if (!IsWindowVisible(hwnd)) return true;
            if (hwnd == myHwnd) return true;
            if (GetParent(hwnd) != IntPtr.Zero) return true;

            GetWindowThreadProcessId(hwnd, out uint pid);

            // Find which tab owns this PID
            ProjectTabState? ownerTab = null;
            foreach (var kvp in _tabs)
            {
                if (kvp.Value.OwnedHwnds.Contains(hwnd)) return true;
                if (kvp.Value.LaunchedPids.Contains(pid))
                    ownerTab = kvp.Value;
            }
            if (ownerTab == null) return true;

            // Only dock into active tab
            if (_activeTabId == null || !_tabs.TryGetValue(_activeTabId, out var activeTab))
                return true;
            if (ownerTab != activeTab) return true;

            GetWindowRect(hwnd, out var wr);

            bool moved = false;
            if (ownerTab.LastKnownPositions.TryGetValue(hwnd, out var prev))
                moved = prev.Left != wr.Left || prev.Top != wr.Top;
            ownerTab.LastKnownPositions[hwnd] = (wr.Left, wr.Top, wr.Right, wr.Bottom);
            if (!moved) return true;

            int cx = (wr.Left + wr.Right) / 2;
            int cy = (wr.Top + wr.Bottom) / 2;

            int quadrant = FindQuadrantAtScreenPoint(activeTab, cx, cy);
            if (quadrant < 0) return true;
            if (activeTab.Slots[quadrant].Hwnd != IntPtr.Zero) return true;

            ShowWindow(hwnd, SW_HIDE);
            EmbedWindow(activeTab, quadrant, hwnd);
            return true;
        }, IntPtr.Zero);
    }

    int FindQuadrantAtScreenPoint(ProjectTabState tab, int screenX, int screenY)
    {
        try
        {
            var wpfPt = PointFromScreen(new Point(screenX, screenY));
            for (int i = 0; i < tab.Slots.Count; i++)
            {
                var host = tab.Slots[i].Host;
                if (host.ActualWidth <= 0 || host.ActualHeight <= 0) continue;
                var topLeft = host.TransformToAncestor(this).Transform(new Point(0, 0));
                var rect = new Rect(topLeft, new Size(host.ActualWidth, host.ActualHeight));
                if (rect.Contains(wpfPt)) return i;
            }
        }
        catch { }
        return -1;
    }

    // --- Grid Building ---

    void BuildGridForTab(ProjectTabState tab)
    {
        var grid = tab.ContentGrid;
        grid.Children.Clear();
        grid.RowDefinitions.Clear();
        grid.ColumnDefinitions.Clear();
        tab.Slots.Clear();
        tab.AccentBrushes.Clear();
        tab.FocusedSlot = -1;

        int count = Math.Min(tab.Project.AgentCount, tab.Project.Agents.Count);
        if (count <= 0) return;

        if (count == 1)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var panel = BuildAgentPanel(tab, 0);
            Grid.SetRow(panel, 0);
            Grid.SetColumn(panel, 0);
            grid.Children.Add(panel);
        }
        else if (count == 2)
        {
            tab.Col0 = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
            var colSplit = new ColumnDefinition { Width = new GridLength(5) };
            tab.Col2 = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };

            grid.ColumnDefinitions.Add(tab.Col0);
            grid.ColumnDefinitions.Add(colSplit);
            grid.ColumnDefinitions.Add(tab.Col2);
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var panel0 = BuildAgentPanel(tab, 0);
            Grid.SetRow(panel0, 0);
            Grid.SetColumn(panel0, 0);
            grid.Children.Add(panel0);

            var panel1 = BuildAgentPanel(tab, 1);
            Grid.SetRow(panel1, 0);
            Grid.SetColumn(panel1, 2);
            grid.Children.Add(panel1);

            var vSplitter = new GridSplitter
            {
                Width = 5, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
                Cursor = Cursors.SizeWE,
            };
            Grid.SetColumn(vSplitter, 1);
            grid.Children.Add(vSplitter);
            vSplitter.DragDelta += (_, _) => RelayoutAll();
        }
        else
        {
            // 4-agent 2x2 layout
            tab.Col0 = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
            var colSplit = new ColumnDefinition { Width = new GridLength(5) };
            tab.Col2 = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };

            tab.Row0 = new RowDefinition { Height = new GridLength(1, GridUnitType.Star) };
            var rowSplit = new RowDefinition { Height = new GridLength(5) };
            tab.Row2 = new RowDefinition { Height = new GridLength(1, GridUnitType.Star) };

            grid.ColumnDefinitions.Add(tab.Col0);
            grid.ColumnDefinitions.Add(colSplit);
            grid.ColumnDefinitions.Add(tab.Col2);
            grid.RowDefinitions.Add(tab.Row0);
            grid.RowDefinitions.Add(rowSplit);
            grid.RowDefinitions.Add(tab.Row2);

            int[,] positions = { { 0, 0 }, { 0, 2 }, { 2, 0 }, { 2, 2 } };
            for (int i = 0; i < Math.Min(count, 4); i++)
            {
                var panel = BuildAgentPanel(tab, i);
                Grid.SetRow(panel, positions[i, 0]);
                Grid.SetColumn(panel, positions[i, 1]);
                grid.Children.Add(panel);
            }

            var vSplitter = new GridSplitter
            {
                Width = 5, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
                Cursor = Cursors.SizeWE,
            };
            Grid.SetColumn(vSplitter, 1);
            Grid.SetRowSpan(vSplitter, 3);
            grid.Children.Add(vSplitter);
            vSplitter.DragDelta += (_, _) => RelayoutAll();

            var hSplitter = new GridSplitter
            {
                Height = 5, HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
                ResizeDirection = GridResizeDirection.Rows, Cursor = Cursors.SizeNS,
            };
            Grid.SetRow(hSplitter, 1);
            Grid.SetColumnSpan(hSplitter, 3);
            grid.Children.Add(hSplitter);
            hSplitter.DragDelta += (_, _) => RelayoutAll();

            var centerGrip = new Border
            {
                Width = 9, Height = 9,
                Background = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)),
                CornerRadius = new CornerRadius(2), Cursor = Cursors.SizeAll,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetRow(centerGrip, 1);
            Grid.SetColumn(centerGrip, 1);
            grid.Children.Add(centerGrip);

            Point? dragStart = null;
            double startRow0 = 0, startRow2 = 0, startCol0 = 0, startCol2 = 0;
            centerGrip.MouseLeftButtonDown += (_, e) =>
            {
                dragStart = e.GetPosition(grid);
                startRow0 = tab.Row0!.ActualHeight; startRow2 = tab.Row2!.ActualHeight;
                startCol0 = tab.Col0!.ActualWidth; startCol2 = tab.Col2!.ActualWidth;
                centerGrip.CaptureMouse(); e.Handled = true;
            };
            centerGrip.MouseMove += (_, e) =>
            {
                if (dragStart == null) return;
                var pos = e.GetPosition(grid);
                double dx = pos.X - dragStart.Value.X, dy = pos.Y - dragStart.Value.Y;
                tab.Col0!.Width = new GridLength(Math.Max(50, startCol0 + dx), GridUnitType.Star);
                tab.Col2!.Width = new GridLength(Math.Max(50, startCol2 - dx), GridUnitType.Star);
                tab.Row0!.Height = new GridLength(Math.Max(50, startRow0 + dy), GridUnitType.Star);
                tab.Row2!.Height = new GridLength(Math.Max(50, startRow2 - dy), GridUnitType.Star);
                RelayoutAll();
            };
            centerGrip.MouseLeftButtonUp += (_, _) => { dragStart = null; centerGrip.ReleaseMouseCapture(); };
        }
    }

    Border BuildAgentPanel(ProjectTabState tab, int idx)
    {
        var agentCfg = tab.Project.Agents[idx];
        var color = ParseColor(agentCfg.AccentColor);
        var name = agentCfg.Name;
        var dir = agentCfg.WorkDir;

        var header = new DockPanel { Background = new SolidColorBrush(color), Height = 32 };

        var statusDot = new Ellipse
        {
            Width = 10, Height = 10,
            Fill = StateBrush(AgentState.Idle),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(statusDot, Dock.Left);
        header.Children.Add(statusDot);

        // How full this agent's context window is. Docked Left immediately after
        // the dot, so it sits in fixed space beside it and the WorkDir label --
        // which is the element that ellipsizes -- absorbs the slack.
        var contextText = new TextBlock
        {
            Foreground = ContextIdleBrush, FontSize = 11, FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
        };
        DockPanel.SetDock(contextText, Dock.Left);
        header.Children.Add(contextText);

        var label = new TextBlock
        {
            Text = $"  {name.ToUpper()}  --  {dir}",
            Foreground = Brushes.White, FontWeight = FontWeights.Bold,
            FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        DockPanel.SetDock(label, Dock.Left);
        // NOTE: added to the header AFTER btnPanel. A DockPanel gives space to
        // whatever docks first, so a long WorkDir would otherwise starve the
        // buttons to zero width. The buttons dock first and keep their size; the
        // label takes what is left and ellipsizes. Same reason the top toolbar
        // docks its right-hand group first.

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var btnInit = MakeBtn("Init", Color.FromRgb(0x2A, 0x6A, 0x6A));
        var capturedTab = tab;
        var capturedIdx = idx;
        btnInit.Click += (_, _) => SendTextToAgent(capturedTab, capturedIdx,
            capturedTab.Project.Agents[capturedIdx].InitPromptOverride ?? capturedTab.Project.InitPromptTemplate);
        btnPanel.Children.Add(btnInit);

        foreach (var pb in tab.Project.PluginButtons)
        {
            var btnColor = ParseColor(pb.Color);
            var btn = MakeBtn(pb.Label, btnColor);
            var command = pb.Command;
            btn.Click += (_, _) => SendTextToAgent(capturedTab, capturedIdx, command);
            btnPanel.Children.Add(btn);
        }

        // Visible only while this agent is queued or holding the build token;
        // cancels/revokes without touching the terminal.
        var btnCancelBuild = MakeBtn("Cancel Build", Color.FromRgb(0xB8, 0x6A, 0x00));
        btnCancelBuild.Visibility = Visibility.Collapsed;
        btnCancelBuild.Click += (_, _) => ConfirmCancelBuild(capturedTab, capturedIdx);
        btnPanel.Children.Add(btnCancelBuild);

        btnPanel.Children.Add(MakeSeparator());

        var btnLaunch = MakeBtn("Launch", color);
        var btnResume = MakeBtn("Resume (-r)", color);
        var btnKill = MakeBtn("Kill", Color.FromRgb(0x8B, 0x00, 0x00));
        btnPanel.Children.Add(btnLaunch);
        btnPanel.Children.Add(btnResume);
        btnPanel.Children.Add(btnKill);
        DockPanel.SetDock(btnPanel, Dock.Right);
        header.Children.Add(btnPanel);
        header.Children.Add(label);

        var hostBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x0C, 0x0C, 0x0C)),
        };

        var (composeBar, composeBox, heldText) = MakeComposeBar(name, color, capturedTab, capturedIdx);

        var innerGrid = new Grid();
        innerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        innerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        innerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(header, 0);
        Grid.SetRow(hostBorder, 1);
        Grid.SetRow(composeBar, 2);
        innerGrid.Children.Add(header);
        innerGrid.Children.Add(hostBorder);
        innerGrid.Children.Add(composeBar);

        var accentBrush = new SolidColorBrush(color);
        accentBrush.Freeze();
        tab.AccentBrushes.Add(accentBrush);

        var frame = new Border
        {
            BorderBrush = accentBrush,
            BorderThickness = NormalThickness, Margin = new Thickness(2),
            Background = new SolidColorBrush(Color.FromRgb(0x0C, 0x0C, 0x0C)),
            Child = innerGrid,
        };

        var slot = new AgentSlot(name, dir, color, hostBorder, frame, null, IntPtr.Zero,
            statusDot, contextText, btnCancelBuild, AgentState.Idle, composeBox, heldText, composeBar);
        tab.Slots.Add(slot);

        // The terminal is a native child window, so WPF layout does NOT move it:
        // it keeps whatever rect it was last given and paints over any WPF content
        // that has since moved under it. Anything that resizes the host has to
        // reposition it, and the compose bar growing with the terminal's font is
        // one such thing -- the bar reached 33 px, the host shrank, the terminal
        // did not, and it painted over the top 13 px of the box the human was
        // typing into. Hooking the host rather than the window's own resize keeps
        // that true for every future cause.
        hostBorder.SizeChanged += (_, _) => RepositionSlot(capturedTab, capturedIdx);

        btnLaunch.Click += (_, _) => LaunchAgent(capturedTab, capturedIdx, resume: false);
        btnResume.Click += (_, _) => LaunchAgent(capturedTab, capturedIdx, resume: true);
        btnKill.Click += (_, _) => ConfirmKillAgent(capturedTab, capturedIdx);

        return frame;
    }

    static Border MakeSeparator() => new Border
    {
        Width = 1, Background = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)),
        Margin = new Thickness(4, 4, 4, 4),
    };

    // Compose here rather than typing into the terminal. Everything AgentGrid
    // sends goes through InputService's single global send gate, so a prompt
    // written here cannot interleave with a coordinator message; two characters
    // streams landing in one Windows Terminal input line is exactly what typing
    // directly into the terminal risks, and it is not detectable afterwards.
    (Border Bar, TextBox Box, TextBlock Held) MakeComposeBar(
        string name, Color accent, ProjectTabState tab, int idx)
    {
        // No FontSize here or on the box: both inherit it from the bar Border, so
        // SyncComposeFonts only has to set one property to move the whole line.
        var prompt = new TextBlock
        {
            Text = $"{name} >",
            Foreground = new SolidColorBrush(accent),
            FontFamily = ComposeFont,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0),
        };
        DockPanel.SetDock(prompt, Dock.Left);

        var held = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xCC, 0x88, 0x33)),
            FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        DockPanel.SetDock(held, Dock.Right);

        // Tighter than MakeBtn's default, which is sized for the slot header. Left
        // alone, the button and not the text is what sets the bar's height.
        var send = MakeBtn("Send", accent);
        send.Padding = new Thickness(8, 0, 8, 0);
        send.Margin = new Thickness(3, 1, 0, 1);
        DockPanel.SetDock(send, Dock.Right);

        var box = new TextBox
        {
            Background = new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x18)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE)),
            CaretBrush = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 0, 4, 1),
            FontFamily = ComposeFont,
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            // Bounded, and low. The bar sits in an Auto grid row, so an unbounded
            // box makes the compose area bid for whatever its wrapped text wants:
            // at a zoomed-in font size that measured 77 px for one line of prose,
            // taken out of the terminal, and clipped outright when the quadrant
            // could not spare it. Past this it scrolls internally instead.
            MinLines = 1, MaxLines = 2,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Enter sends. Shift+Enter starts a new line. " +
                      "Coordinator messages to this agent are held while there is text here.",
        };

        void Send()
        {
            var text = box.Text.Trim();
            if (text.Length == 0) return;
            if (tab.Slots[idx].Hwnd == IntPtr.Zero)
            {
                AppendLog($"{tab.Project.Name}/{name}", "(NOT SENT -- terminal not running)");
                return;
            }
            SendTextToAgent(tab, idx, text);
            box.Clear();
        }

        // Clearing the box is as much a release as sending is: the human has
        // stopped composing either way, and a held message must not wait for a
        // send that is never coming.
        box.TextChanged += (_, _) =>
        {
            if (box.Text.Trim().Length == 0) FlushHeld(name);
        };

        send.Click += (_, _) => Send();
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || (Keyboard.Modifiers & ModifierKeys.Shift) != 0) return;
            e.Handled = true;
            Send();
        };

        var bar = new DockPanel { LastChildFill = true };
        bar.Children.Add(prompt);
        bar.Children.Add(held);
        bar.Children.Add(send);
        bar.Children.Add(box);

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x0C, 0x0C, 0x0C)),
            Padding = new Thickness(2, 0, 3, 0),
            Child = bar,
        };
        SetComposeFontSize(border, DefaultComposeFontSize);

        return (border, box, held);
    }

    static readonly FontFamily ComposeFont = new("Cascadia Mono, Consolas, Courier New");

    // Only until the first measurement lands, which is within a tick of the
    // terminal being embedded.
    const double DefaultComposeFontSize = 12;

    // A Border is not a Control and so has no FontSize of its own, but FontSize
    // is an INHERITED dependency property: set on any element it flows down to
    // every descendant that has not set its own. That is what lets one write here
    // move the prompt and the box together.
    static void SetComposeFontSize(Border bar, double size) =>
        bar.SetValue(System.Windows.Documents.TextElement.FontSizeProperty, size);

    static double ComposeFontSize(Border bar) =>
        (double)bar.GetValue(System.Windows.Documents.TextElement.FontSizeProperty);

    // Keep each compose box's text the size of the terminal text above it, so it
    // reads as part of that pane rather than as a control bolted under it. The
    // terminal's rendered row height is the only live measure of its zoom
    // (TerminalMetrics explains why), and it is read off the UI thread because
    // the first read into a terminal costs tens of milliseconds.
    bool _measuringFonts;
    int _fontTick;

    void SyncComposeFonts()
    {
        if (_measuringFonts || ++_fontTick % 2 != 0) return;

        var targets = new List<(Border Bar, IntPtr Hwnd)>();
        foreach (var tab in _tabs.Values)
            foreach (var slot in tab.Slots)
                if (slot.Hwnd != IntPtr.Zero)
                    targets.Add((slot.ComposeBar, slot.Hwnd));

        if (targets.Count == 0) return;

        // A UI-thread read, so it is taken here and not in the task.
        var perDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var advance = ComposeAdvanceRatio;
        if (advance <= 0) return;

        _measuringFonts = true;
        System.Threading.Tasks.Task.Run(() =>
        {
            var widths = targets.Select(t => TerminalMetrics.CellWidth(t.Hwnd)).ToList();

            Dispatcher.BeginInvoke(() =>
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    if (widths[i] is not double cellPixels) continue;

                    // Cell width is physical pixels of one advance; FontSize is
                    // device-independent and an EM size, so both conversions are
                    // needed or the box tracks the zoom at the wrong scale.
                    var size = cellPixels / perDip / advance;
                    if (size is < 6 or > 32) continue;
                    if (Math.Abs(ComposeFontSize(targets[i].Bar) - size) < 0.4) continue;

                    SetComposeFontSize(targets[i].Bar, size);
                }
                _measuringFonts = false;
            });
        });
    }

    // Advance width of the compose font as a fraction of its em size, taken from
    // the font itself rather than written down: it is the other half of the cell
    // width conversion, and a constant here would silently be wrong the moment
    // the font stack resolves to Consolas instead of Cascadia Mono.
    static double ComposeAdvanceRatio
    {
        get
        {
            if (_advanceRatio is double cached) return cached;

            double ratio = 0;
            try
            {
                if (new Typeface(ComposeFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal)
                        .TryGetGlyphTypeface(out var glyphs) &&
                    glyphs.CharacterToGlyphMap.TryGetValue('M', out var index))
                    ratio = glyphs.AdvanceWidths[index];
            }
            catch { }

            _advanceRatio = ratio;
            return ratio;
        }
    }

    static double? _advanceRatio;

    // A coordinator message typed into a terminal the human is mid-sentence in
    // interleaves with what they are typing, and neither half is recoverable. So
    // hold it while their compose box has text and deliver when they send or
    // clear. Safe to defer because the typed copy is only the convenient half:
    // the build-grant and inbox files land on disk regardless of this.
    readonly Dictionary<string, List<string>> _heldForAgent = [];

    bool HoldFor(string agentName)
    {
        foreach (var tab in _tabs.Values)
        {
            var idx = tab.Slots.FindIndex(s => s.Name == agentName);
            if (idx >= 0) return tab.Slots[idx].Compose.Text.Trim().Length > 0;
        }
        return false;
    }

    void FlushHeld(string agentName)
    {
        if (!_heldForAgent.TryGetValue(agentName, out var pending) || pending.Count == 0) return;
        _heldForAgent.Remove(agentName);
        ShowHeldCount(agentName, 0);

        foreach (var message in pending)
            PostToAgentTerminal(agentName, message);
    }

    void ShowHeldCount(string agentName, int count)
    {
        foreach (var tab in _tabs.Values)
        {
            var idx = tab.Slots.FindIndex(s => s.Name == agentName);
            if (idx < 0) continue;
            var label = tab.Slots[idx].HeldText;
            label.Text = count == 1 ? "1 held" : $"{count} held";
            label.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
    }

    void SendTextToAgent(ProjectTabState tab, int idx, string text)
    {
        var slot = tab.Slots[idx];
        if (slot.Hwnd == IntPtr.Zero) return;
        var parentHwnd = new WindowInteropHelper(this).Handle;
        _ = InputService.SendText(slot.Hwnd, parentHwnd, text);
    }

    Button MakeBtn(string text, Color bg) => new Button
    {
        Content = text, Margin = new Thickness(2), Padding = new Thickness(10, 2, 10, 2),
        Background = new SolidColorBrush(Color.FromArgb(0xCC, bg.R, bg.G, bg.B)),
        Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66)),
        FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
    };

    // --- Agent Lifecycle ---

    async void LaunchAll(bool resume)
    {
        if (_activeTabId == null || !_tabs.TryGetValue(_activeTabId, out var tab)) return;
        for (int i = 0; i < tab.Slots.Count; i++)
        {
            LaunchAgent(tab, i, resume);
            await System.Threading.Tasks.Task.Delay(800);
        }
    }

    void ConfirmKillAll()
    {
        if (_activeTabId == null || !_tabs.TryGetValue(_activeTabId, out var tab)) return;
        bool any = tab.Slots.Any(s => s.Hwnd != IntPtr.Zero);
        if (!any) return;
        if (MessageBox.Show("Kill ALL running agents?", "Confirm Kill All",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            for (int i = 0; i < tab.Slots.Count; i++) KillAgent(tab, i);
    }

    void LaunchAgent(ProjectTabState tab, int idx, bool resume)
    {
        // Recycle the slot WITHOUT touching the mailbox. Relaunching a terminal is
        // not the agent withdrawing from the build queue: the request file is the
        // agent's statement of intent, and it outlives its terminal. Resume All
        // after a restart used to delete every queued request and the outstanding
        // grant, one KillAgent at a time, silently emptying a queue four agents
        // were waiting in.
        KillAgent(tab, idx, releaseToken: false);
        var slot = tab.Slots[idx];
        var model = ResolveModel(tab, idx);
        var args = resume
            ? $"--dangerously-skip-permissions --model {model} -r"
            : $"--dangerously-skip-permissions --model {model}";

        tab.Slots[idx] = slot with { State = AgentState.Launching };
        slot.StatusDot.Fill = StateBrush(AgentState.Launching);

        var before = SnapshotVisibleWindows();

        var psi = new ProcessStartInfo("wt.exe")
        {
            Arguments = $"-w -1 -d \"{slot.WorkDir}\" -- pwsh -NoExit -Command \"claude {args}\"",
            UseShellExecute = false,
        };

        try
        {
            var proc = Process.Start(psi);
            tab.Slots[idx] = tab.Slots[idx] with { Proc = proc };

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            int attempts = 0;

            var workDir = slot.WorkDir;
            timer.Tick += (_, _) =>
            {
                attempts++;
                if (attempts > 75) { timer.Stop(); return; }

                var hwnd = FindNewWindow(before, workDir);
                if (hwnd == IntPtr.Zero) return;

                timer.Stop();
                GetWindowThreadProcessId(hwnd, out uint termPid);
                if (termPid != 0) tab.LaunchedPids.Add(termPid);
                before.Add(hwnd);
                ShowWindow(hwnd, SW_HIDE);
                EmbedWindow(tab, idx, hwnd);
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to launch {slot.Name}: {ex.Message}",
                "Launch Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    void EmbedWindow(ProjectTabState tab, int idx, IntPtr hwnd)
    {
        var parentHwnd = new WindowInteropHelper(this).Handle;

        int style = GetWindowLong(hwnd, GWL_STYLE);
        style &= ~(WS_CAPTION | WS_THICKFRAME | WS_SYSMENU);
        style |= WS_CHILD | WS_VISIBLE;
        SetWindowLong(hwnd, GWL_STYLE, style);

        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        exStyle &= ~WS_EX_APPWINDOW;
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);

        SetParent(hwnd, parentHwnd);
        ShowWindow(hwnd, SW_SHOW);

        tab.OwnedHwnds.Add(hwnd);
        tab.Slots[idx] = tab.Slots[idx] with { Hwnd = hwnd };
        RepositionSlot(tab, idx);
    }

    void RepositionSlot(ProjectTabState tab, int idx)
    {
        var slot = tab.Slots[idx];
        if (slot.Hwnd == IntPtr.Zero) return;
        var host = slot.Host;
        if (host.ActualWidth <= 0 || host.ActualHeight <= 0) return;

        var source = PresentationSource.FromVisual(this);
        if (source == null) return;
        var dpiX = source.CompositionTarget.TransformToDevice.M11;
        var dpiY = source.CompositionTarget.TransformToDevice.M22;

        var p = host.TransformToAncestor(this).Transform(new Point(0, 0));
        MoveWindow(slot.Hwnd,
            (int)(p.X * dpiX), (int)(p.Y * dpiY),
            (int)(host.ActualWidth * dpiX), (int)(host.ActualHeight * dpiY),
            true);
    }

    void RelayoutAll()
    {
        if (_activeTabId == null || !_tabs.TryGetValue(_activeTabId, out var tab)) return;
        Dispatcher.InvokeAsync(() =>
        {
            for (int i = 0; i < tab.Slots.Count; i++) RepositionSlot(tab, i);
        }, DispatcherPriority.Render);
    }

    void ConfirmCancelBuild(ProjectTabState tab, int idx)
    {
        var slot = tab.Slots[idx];
        var role = tab.BuildQueue.CurrentBuilder == slot.Name
            ? "build token" : "queued build request";
        if (MessageBox.Show($"Cancel {slot.Name.ToUpper()}'s {role}?", "Cancel Build",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            tab.BuildQueue.CancelAgent(slot.Name);
    }

    void ConfirmKillAgent(ProjectTabState tab, int idx)
    {
        var slot = tab.Slots[idx];
        if (slot.Hwnd == IntPtr.Zero) return;
        if (MessageBox.Show($"Kill agent {slot.Name.ToUpper()}?", "Confirm Kill",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            KillAgent(tab, idx);
    }

    // releaseToken: true for a human pressing Kill (killing a wedged agent is how
    // you free its token). false when we are only recycling the terminal.
    void KillAgent(ProjectTabState tab, int idx, bool releaseToken = true)
    {
        var slot = tab.Slots[idx];

        if (slot.Hwnd != IntPtr.Zero)
        {
            int style = GetWindowLong(slot.Hwnd, GWL_STYLE);
            style &= ~WS_CHILD;
            SetWindowLong(slot.Hwnd, GWL_STYLE, style);
            SetParent(slot.Hwnd, IntPtr.Zero);
            tab.OwnedHwnds.Remove(slot.Hwnd);

            PostMessage(slot.Hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        if (slot.Proc != null)
        {
            try { if (!slot.Proc.HasExited) slot.Proc.Kill(true); } catch { }
        }

        if (releaseToken && !_shuttingDown)
            tab.BuildQueue.RemoveAgent(slot.Name);

        tab.Slots[idx] = slot with { Proc = null, Hwnd = IntPtr.Zero, State = AgentState.Idle };
        slot.StatusDot.Fill = StateBrush(AgentState.Idle);
    }

    protected override void OnClosed(EventArgs e)
    {
        _shuttingDown = true;
        _dropTimer?.Stop();
        _stateTimer?.Stop();
        _focusTimer?.Stop();
        foreach (var kvp in _tabs)
            for (int i = 0; i < kvp.Value.Slots.Count; i++)
                KillAgent(kvp.Value, i);

        foreach (var queue in _queues.Values)
            queue.ReleaseLock();

        base.OnClosed(e);
    }

    // --- Helpers ---

    static Color ParseColor(string hex)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return Color.FromRgb(0x26, 0x4F, 0x78); }
    }
}
