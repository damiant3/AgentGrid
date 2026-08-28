using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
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
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int w, int h, uint flags);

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
    const uint SWP_NOZORDER = 0x0004;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_ASYNCWINDOWPOS = 0x4000;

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

    static readonly Brush HeldBrush = MakeFrozenBrush(0xCC, 0x88, 0x33);

    static readonly Brush ColdBrush = MakeFrozenBrush(0x6A, 0x9E, 0xC8);

    // Longer than the longest prompt-cache TTL, so past this an agent's context is
    // certainly no longer cached and its next turn re-sends the whole thing as
    // fresh input. AgentGrid cannot observe a cache directly; the transcript's
    // write time is the proxy, and a sound one, because a turn is the single event
    // that both writes that file and refreshes the cache.
    static readonly TimeSpan ColdAfter = TimeSpan.FromHours(1);

    static bool IsCold(DateTime? lastActivityUtc) =>
        lastActivityUtc is DateTime t && DateTime.UtcNow - t >= ColdAfter;

    static readonly Brush ContextIdleBrush = MakeFrozenBrush(0x99, 0x99, 0x99);
    static readonly Brush ContextHalfBrush = MakeFrozenBrush(0xE0, 0xC0, 0x30);
    static readonly Brush ContextFullBrush = MakeFrozenBrush(0xFF, 0x6A, 0x00);

    public MainWindow(AppConfig appConfig, ProjectService projectService)
    {
        _appConfig = appConfig;
        _projectService = projectService;

        InitializeComponent();

        InputService.Log = line => Dispatcher.BeginInvoke(() => AppendLog("delivery", line));

        _preExistingHwnds = SnapshotVisibleWindows();

        BtnLaunchAll.Click += (_, _) => LaunchAll(resume: false);
        BtnResumeAll.Click += (_, _) => LaunchAll(resume: true);
        BtnKillAll.Click += (_, _) => ConfirmKillAll();
        BtnParkAll.Click += (_, _) => ConfirmParkFleet();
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
            var why = _wakeHeld.Contains(agentName)
                ? "context cache cold since wake" : "text in this agent's prompt";
            AppendLog(agentName, $"(HELD -- {why}) {message}");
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

        // Before any state moves, so the 100 ms poll simply retries: a focus
        // change while a delivery is mid-flight is the reported trigger for the
        // typed line stranding unsubmitted (GRID-5), and a send is over in well
        // under a second.
        if (InputService.SendInFlight) return;

        int prev = tab.FocusedSlot;
        tab.FocusedSlot = idx;

        if (prev >= 0 && prev < tab.Slots.Count)
        {
            tab.Slots[prev].Frame.BorderBrush = tab.AccentBrushes[prev];
            tab.Slots[prev].Frame.BorderThickness = NormalThickness;
        }

        tab.Slots[idx].Frame.BorderBrush = HighlightBrush;
        tab.Slots[idx].Frame.BorderThickness = HighlightThickness;

        if (tab.Slots[idx].Hwnd != IntPtr.Zero && !_hungTerminals.Contains(tab.Slots[idx].Name))
            InputService.FocusTerminal(tab.Slots[idx].Hwnd, new WindowInteropHelper(this).Handle);
    }

    // --- State Tracking ---

    void PollAgentStates()
    {
        // BEFORE anything that can post to an agent: a wake fans grants, fleet
        // messages and claim-overlap notices into every terminal at once, and each
        // one of those lands on an expired prompt cache.
        var now = DateTime.Now;
        if (now - _lastTick >= WakeGap) HoldForWake(now - _lastTick);
        _lastTick = now;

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

        RefreshPendingInput();
    }

    // Everything we can see about each agent without asking it, taken once a tick
    // and shared by the slot headers and the fleet rollup. Keyed by agent name,
    // which is already required to be unique across a domain's tabs (the mailbox
    // lookup in BuildQueueService assumes it).
    readonly Dictionary<string, AgentObservation> _observations = [];

    // Terminals whose UI thread has stopped pumping messages. Every synchronous
    // window call into one of these -- SetFocus under AttachThreadInput, a UIA
    // read, SetParent, SetWindowLong -- blocks OUR dispatcher for as long as the
    // terminal stays wedged, and a cross-process WS_CHILD already ties the two
    // input queues together. So the hung set is checked before every such call,
    // and the deferral is logged so a frozen pane is a named condition in the Log
    // rather than a mystery gray rectangle.
    readonly HashSet<string> _hungTerminals = [];

    void RefreshObservations()
    {
        _observations.Clear();
        foreach (var tab in _tabs.Values)
            for (int i = 0; i < tab.Slots.Count; i++)
            {
                var slot = tab.Slots[i];
                var (pct, last, atRest) = ContextService.Observe(slot.WorkDir, ResolveModel(tab, i));
                _observations[slot.Name] = new AgentObservation(slot.Hwnd != IntPtr.Zero, pct, last, atRest);

                if (slot.Hwnd == IntPtr.Zero)
                {
                    _hungTerminals.Remove(slot.Name);
                }
                else
                {
                    bool hung = IsHungAppWindow(slot.Hwnd);
                    if (hung ? _hungTerminals.Add(slot.Name) : _hungTerminals.Remove(slot.Name))
                        AppendLog($"{tab.Project.Name}/{slot.Name}", hung
                            ? "terminal window is NOT RESPONDING -- focus, prompt reads and un-embed deferred until it recovers"
                            : "terminal window responding again");
                }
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

    // Built as inlines rather than one string so the QUIET cell can carry its own
    // colour. After a break the question this window is opened to answer is which
    // agents have gone cold, because those are the ones whose next turn re-sends
    // their whole context -- and QUIET is already the figure that says so.
    void UpdateDashboard()
    {
        if (_dashText == null) return;

        _dashText.Inlines.Clear();
        foreach (var queue in _queues.Values)
        {
            if (queue.Fleet is not FleetStatus fleet) continue;
            if (_dashText.Inlines.Count > 0) Plain("\n");

            var role = queue.IsCoordinator ? "coordinator" : $"observer -- coordinated by {queue.CoordinatedBy}";
            // A project with no P4MainPath has its own id for a domain, which
            // names nothing a human recognizes. Head it with the projects instead.
            var heading = fleet.Domain.Contains('/')
                ? fleet.Domain
                : string.Join(" + ", fleet.Agents.Select(a => a.Project).Distinct());
            Plain($"{heading}    ({role})\n");

            var holder = fleet.TokenHolder;
            var waiting = fleet.Queue.Where(n => n != holder).ToList();
            Plain(holder == null
                ? "build token: free\n"
                : $"build token: {holder} {fleet.TokenHeldMinutes ?? 0:0.0}m" +
                  (waiting.Count > 0 ? $"   queued: {string.Join(" > ", waiting)}" : "") + "\n");

            var cold = fleet.Agents.Where(a => IsCold(a.LastActivityUtc)).Select(a => a.Agent).ToList();
            if (cold.Count > 0)
                Coloured($"cold ({cold.Count}): {string.Join(", ", cold)}" +
                         "   -- waking each re-sends its whole context uncached\n", ColdBrush);
            Plain("\n");

            Plain(Row("AGENT", "PROJECT", "SAYS", "SEEN", "TASK", "CLAIM", "CTX", "QUIET", "TERM"));
            foreach (var a in fleet.Agents)
                AppendAgentRow(a);

            foreach (var a in fleet.Agents)
                foreach (var other in a.ConflictsWith)
                    if (string.CompareOrdinal(a.Agent, other) < 0)
                        Plain($"\n!  claim overlap: {a.Agent} <-> {other}   ({string.Join(" ", a.Claim)})");
        }

        if (_dashText.Inlines.Count == 0) Plain("No fleet yet.");
    }

    void AppendAgentRow(FleetAgent a)
    {
        Plain(Fit(a.Agent, 8) + Fit(a.Project, 11) +
              Fit(a.BuildState is AgentState.Building or AgentState.WaitingForBuild
                  ? a.BuildState.ToString() : a.State.ToString(), 15) +
              Fit(Seen(a), 9) +
              Fit(a.Task ?? "--", 40) +
              Fit(a.Claim.Count > 0 ? string.Join(" ", a.Claim) : "--", 26) +
              Fit(a.ContextPercent is int p ? $"{p}%" : "--", 6));

        var quiet = Fit(Quiet(a.LastActivityUtc), 8);
        if (IsCold(a.LastActivityUtc)) Coloured(quiet, ColdBrush); else Plain(quiet);

        Plain((a.TerminalRunning ? "up" : "down") + "\n");
    }

    // A Run with no Foreground inherits the TextBlock's, which is what every cell
    // but a cold QUIET wants.
    void Plain(string text) => _dashText!.Inlines.Add(new Run(text));

    void Coloured(string text, Brush brush) =>
        _dashText!.Inlines.Add(new Run(text) { Foreground = brush });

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

        // Coordinator messages waiting on this agent's prompt to clear. Docked
        // Left with the dot and the context figure, in fixed space: it is a nag
        // and it must not be the thing that gets ellipsized away.
        var heldText = new TextBlock
        {
            Foreground = HeldBrush, FontSize = 11, FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Visibility = Visibility.Collapsed,
            Cursor = Cursors.Hand,
            // A TextBlock with a null Background hit-tests only on its glyphs, so
            // the click lands on the gaps between letters and nowhere else.
            Background = Brushes.Transparent,
            ToolTip = "Messages waiting on this agent. Click to deliver -- if its "
                    + "session has gone cold that costs a full re-send of its context.",
        };
        heldText.MouseLeftButtonDown += (_, _) => ReleaseWakeHold(name);
        DockPanel.SetDock(heldText, Dock.Left);
        header.Children.Add(heldText);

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

        var innerGrid = new Grid();
        innerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        innerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(header, 0);
        Grid.SetRow(hostBorder, 1);
        innerGrid.Children.Add(header);
        innerGrid.Children.Add(hostBorder);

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
            statusDot, contextText, btnCancelBuild, AgentState.Idle, heldText);
        tab.Slots.Add(slot);

        // The terminal is a native child window, so WPF layout does NOT move it:
        // it keeps whatever rect it was last given and paints over any WPF content
        // that has since moved under it. Anything that resizes the host has to
        // reposition it, so the reposition hangs off the host's own size rather
        // than the window's.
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

    // A coordinator message typed into a terminal the human is mid-sentence in
    // interleaves with what they are typing, and neither half is recoverable. So
    // hold it while there is text sitting in that agent's Claude Code prompt and
    // deliver when the prompt clears -- by being submitted or emptied, which are
    // the same event here. Safe to defer because the typed copy is only the
    // convenient half: the build-grant and inbox files land on disk regardless.
    //
    // There is deliberately NO timeout. A pinned message is shown in the slot
    // header until it moves, and the human releasing the pin IS the timeout --
    // the same rule the build token is held under.
    readonly Dictionary<string, List<string>> _heldForAgent = [];

    // Last read of each running terminal's prompt, taken off the UI thread by
    // RefreshPendingInput. Absent means unreadable, which delivers: an unreadable
    // prompt is not evidence of a human typing into it, and a message that is
    // never typed is the worse failure.
    readonly Dictionary<string, bool> _pendingInput = [];

    // The second reason to hold, and the expensive one. Sleep expires every Claude
    // session's prompt cache, and the first turn after that re-sends the agent's
    // ENTIRE context as fresh input -- a fleet five agents deep is millions of
    // tokens spent to say hello. So a wake types nothing into anyone until the
    // human spends that agent himself. Nothing is lost by waiting: the durable
    // half of every notification (the build-grant and inbox files) lands on disk
    // either way, which is the same reason the prompt hold above is safe.
    readonly HashSet<string> _wakeHeld = [];

    // A gap at least this long means the cheapest prompt cache (5 minutes) is
    // certainly gone. Leaning towards holding is deliberate: a held message costs
    // latency and is one click from delivery, an unheld one costs a full uncached
    // re-send of a context that can run to hundreds of thousands of tokens.
    static readonly TimeSpan WakeGap = TimeSpan.FromMinutes(5);
    DateTime _lastTick = DateTime.Now;

    // The poll timer does not tick while the machine is suspended, so a gap in it
    // IS the sleep. Nothing else has to be subscribed to, and unlike
    // PowerModeChanged this also catches hibernate and a box that was simply
    // wedged. It does NOT catch a machine left awake and idle -- the caches die
    // there too, and the dashboard's QUIET column is what shows that.
    void HoldForWake(TimeSpan gap)
    {
        var held = new List<string>();
        foreach (var tab in _tabs.Values)
            foreach (var slot in tab.Slots)
                if (slot.Hwnd != IntPtr.Zero && _wakeHeld.Add(slot.Name))
                    held.Add(slot.Name);

        AppendLog("wake", held.Count == 0
            ? $"{FormatGap(gap)} gap in the poll timer; no agents running"
            : $"{FormatGap(gap)} gap in the poll timer, so every context cache is cold. " +
              $"Holding messages for {string.Join(", ", held)} until each is spent " +
              "(type into it, or click its HELD badge).");
    }

    static string FormatGap(TimeSpan gap) =>
        gap.TotalHours >= 1 ? $"{(int)gap.TotalHours}h{gap.Minutes:00}m" : $"{gap.Minutes}m";

    // The human deciding to spend this agent. Lifts ONLY the wake hold: text
    // sitting in the prompt still holds the message, because typing over what he
    // is mid-sentence in is the failure the other hold exists to prevent.
    void ReleaseWakeHold(string agentName)
    {
        if (!_wakeHeld.Remove(agentName)) return;
        FlushHeld(agentName);
    }

    bool HoldFor(string agentName) =>
        _wakeHeld.Contains(agentName) || _pendingInput.GetValueOrDefault(agentName);

    // One UIA pass over the running terminals per tick. Off the UI thread: the
    // first read into a terminal costs ~45 ms (TerminalMetrics explains why), and
    // paying that on the dispatcher would stutter the whole grid.
    bool _readingPrompts;

    void RefreshPendingInput()
    {
        if (_readingPrompts) return;

        var targets = new List<(string Name, IntPtr Hwnd)>();
        foreach (var tab in _tabs.Values)
            foreach (var slot in tab.Slots)
                if (slot.Hwnd != IntPtr.Zero)
                    targets.Add((slot.Name, slot.Hwnd));

        // A terminal that has gone away cannot be pinning anything, and leaving a
        // stale true behind would hold its next launch's messages forever.
        foreach (var name in _pendingInput.Keys.ToList())
            if (!targets.Any(t => t.Name == name))
                _pendingInput.Remove(name);

        // Same for the wake hold, and for a second reason: the session whose cache
        // went cold died with that terminal, so holding its successor's messages
        // would be charging a relaunched agent for a break it never took.
        _wakeHeld.RemoveWhere(n => !targets.Any(t => t.Name == n));

        // Hung is excluded AFTER the liveness cleanup above: a wedged terminal is
        // not a dead one, and treating it as gone would release its wake hold. A
        // UIA read executes on the terminal's UI thread, so probing a hung one
        // just parks the reader thread until the terminal recovers -- and every
        // other agent's prompt goes unread behind it. Its last reading stands.
        var readable = targets.Where(t => !_hungTerminals.Contains(t.Name)).ToList();
        if (readable.Count == 0) return;

        _readingPrompts = true;
        System.Threading.Tasks.Task.Run(() =>
        {
            var reads = readable.Select(t => (t.Name, Pending: TerminalMetrics.PendingInput(t.Hwnd))).ToList();

            Dispatcher.BeginInvoke(() =>
            {
                foreach (var (name, pending) in reads)
                {
                    if (pending is not bool pinned)
                    {
                        _pendingInput.Remove(name);
                        FlushHeld(name);
                        continue;
                    }

                    // Text appearing in a cold agent's prompt is the human
                    // choosing to spend it, so it ends the wake hold. The pin then
                    // holds the message the ordinary way until the line is sent,
                    // which is when delivery has become free anyway.
                    if (pinned && !_pendingInput.GetValueOrDefault(name))
                        _wakeHeld.Remove(name);

                    _pendingInput[name] = pinned;
                    if (!pinned) FlushHeld(name);
                }
                _readingPrompts = false;
            });
        });
    }

    // Guarded on HoldFor rather than on the caller's one reason, so a message
    // held for BOTH reasons is not released by either one clearing alone.
    void FlushHeld(string agentName)
    {
        if (HoldFor(agentName)) return;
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
            label.Text = count == 1 ? "1 HELD" : $"{count} HELD";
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

    // The cheap half of the break. Compacting an agent costs a read of its context
    // at the CACHED price and leaves it small, so the first turn after the break
    // re-sends a compacted context instead of a full one. Doing this on the way
    // back instead would pay the uncached read first and save nothing.
    //
    // Sent with SendTextToAgent, deliberately bypassing the message hold: the hold
    // exists to stop the COORDINATOR typing over the human, and this is the human.
    // It clears any wake hold for the same reason -- he is spending these agents.
    void ConfirmParkFleet()
    {
        if (_activeTabId == null || !_tabs.TryGetValue(_activeTabId, out var tab)) return;

        var running = Enumerable.Range(0, tab.Slots.Count)
            .Where(i => tab.Slots[i].Hwnd != IntPtr.Zero).ToList();
        if (running.Count == 0) return;

        var names = string.Join(", ", running.Select(i => tab.Slots[i].Name));
        if (MessageBox.Show(
                $"Compact {running.Count} running agent(s) now?\n\n{names}\n\n" +
                "Each loses the detail of its session and keeps a summary, so do this " +
                "on the way out rather than mid-task.",
                "Park Fleet", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        // A project saved with the box emptied would otherwise send a bare Enter to
        // every agent, which looks exactly like a park that did nothing.
        var prompt = string.IsNullOrWhiteSpace(tab.Project.ParkPromptTemplate)
            ? ProjectConfig.DefaultParkPrompt
            : tab.Project.ParkPromptTemplate;

        foreach (var i in running)
        {
            ReleaseWakeHold(tab.Slots[i].Name);
            SendTextToAgent(tab, i, prompt);
            AppendLog($"{tab.Project.Name}/{tab.Slots[i].Name}", "parked (park prompt sent)");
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

        // SWP_ASYNCWINDOWPOS, because MoveWindow is synchronous with the TARGET's
        // thread: it delivers WM_WINDOWPOSCHANGING to the terminal and waits, so a
        // wedged terminal froze the whole grid from inside a splitter drag. Posted
        // asynchronously, a hung pane simply keeps its stale rect until it
        // recovers, and the recovery applies the newest position.
        var p = host.TransformToAncestor(this).Transform(new Point(0, 0));
        SetWindowPos(slot.Hwnd, IntPtr.Zero,
            (int)(p.X * dpiX), (int)(p.Y * dpiY),
            (int)(host.ActualWidth * dpiX), (int)(host.ActualHeight * dpiY),
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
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
            // SetWindowLong and SetParent both deliver synchronous messages to the
            // terminal's thread, so un-embedding a HUNG terminal blocks the
            // dispatcher until it recovers -- and OnClosed kills every slot, so one
            // wedged pane turned "close the app" into an Application Hang. A hung
            // window stays embedded and just gets the queued WM_CLOSE; it processes
            // the close if it ever recovers, and dies with us if it does not.
            if (!IsHungAppWindow(slot.Hwnd))
            {
                int style = GetWindowLong(slot.Hwnd, GWL_STYLE);
                style &= ~WS_CHILD;
                SetWindowLong(slot.Hwnd, GWL_STYLE, style);
                SetParent(slot.Hwnd, IntPtr.Zero);
            }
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
