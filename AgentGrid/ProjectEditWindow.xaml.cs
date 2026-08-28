using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using AgentGrid.Models;
using AgentGrid.Services;
using Microsoft.Win32;

namespace AgentGrid;

public partial class ProjectEditWindow : Window
{
    readonly ProjectConfig _project;
    readonly AppConfig _appConfig;
    readonly ProjectService _projectService;

    readonly List<TextBox> _agentNames = [];
    readonly List<TextBox> _agentDirs = [];
    readonly List<ComboBox> _agentColors = [];
    readonly List<ComboBox> _agentModels = [];
    readonly List<TextBox> _agentPrompts = [];

    record PluginRow(TextBox Label, TextBox Command, ComboBox Color, Button Remove);
    readonly List<PluginRow> _pluginRows = [];

    static readonly string[] PresetColors =
    [
        "#264F78", "#4B3621", "#2D4A22", "#4A2545",
        "#6B4226", "#1B4D3E", "#3B3B6D", "#5C3317",
        "#2F4F4F", "#4A0E0E", "#3C4F1E", "#4E3B5E",
    ];

    public bool Saved { get; private set; }

    // The grid renders 1, 2, or 2x2. Anything else has no layout.
    static readonly int[] AgentCounts = [1, 2, 4];

    // The rows are rendered from this, not from _project.Agents, so changing the
    // count can re-render without losing what is typed into the boxes. Written
    // back to the project only on Save.
    readonly List<AgentConfig> _agents = [];
    int _agentCount;

    public ProjectEditWindow(ProjectConfig project, AppConfig appConfig, ProjectService projectService)
    {
        _project = project;
        _appConfig = appConfig;
        _projectService = projectService;

        InitializeComponent();
        Title = $"Edit Project -- {project.Name}";

        TxtName.Text = project.Name;
        TxtBaseDir.Text = project.BaseDirectory;
        TxtSourceUrl.Text = string.IsNullOrEmpty(project.SourceUrl) ? "(manual setup)" : project.SourceUrl;
        TxtP4MainPath.Text = project.P4MainPath;
        TxtSeedPaths.Text = string.Join(", ", project.SeedPaths);

        foreach (var m in ProjectConfig.KnownModels)
            CmbModel.Items.Add(m);
        CmbModel.Text = string.IsNullOrWhiteSpace(project.ClaudeModel)
            ? appConfig.ClaudeModel
            : project.ClaudeModel;

        TxtInitPrompt.Text = project.InitPromptTemplate;
        TxtParkPrompt.Text = string.IsNullOrWhiteSpace(project.ParkPromptTemplate)
            ? ProjectConfig.DefaultParkPrompt
            : project.ParkPromptTemplate;

        _agentCount = Math.Max(1, project.AgentCount);
        foreach (var a in project.Agents)
            _agents.Add(new AgentConfig
            {
                Name = a.Name, WorkDir = a.WorkDir, AccentColor = a.AccentColor,
                StrategyOverride = a.StrategyOverride, InitPromptOverride = a.InitPromptOverride,
                Model = a.Model,
            });

        BuildCountPicker();
        BuildAgentRows();
        BuildPluginButtonRows();
        BuildAgentPromptEditors();

        BtnAddPlugin.Click += (_, _) => AddPluginRow(new PluginButton { Label = "", Command = "", Color = "#2A6A6A" });
        BtnSave.Click += (_, _) => Save();
        BtnCancel.Click += (_, _) => { DialogResult = false; Close(); };
    }

    // Add only. Dropping an agent would leave its embedded terminal parented to
    // the main window with no slot to draw it in, and the honest way to remove
    // one is to Kill it first -- which is a decision, not a side effect of
    // editing a project.
    void BuildCountPicker()
    {
        foreach (var n in AgentCounts)
            if (n >= _agentCount) CmbAgentCount.Items.Add(n);
        if (!AgentCounts.Contains(_agentCount)) CmbAgentCount.Items.Insert(0, _agentCount);

        CmbAgentCount.SelectedItem = _agentCount;
        TxtCountNote.Text = "add only; Kill an agent to remove it";

        CmbAgentCount.SelectionChanged += (_, _) =>
        {
            if (CmbAgentCount.SelectedItem is not int chosen || chosen == _agentCount) return;
            HarvestAgents();
            _agentCount = chosen;
            BuildAgentRows();
            BuildAgentPromptEditors();
        };
    }

    // Read the boxes back into _agents so a re-render keeps unsaved edits.
    void HarvestAgents()
    {
        for (int i = 0; i < _agents.Count; i++)
        {
            if (i < _agentNames.Count) _agents[i].Name = _agentNames[i].Text.Trim();
            if (i < _agentDirs.Count) _agents[i].WorkDir = _agentDirs[i].Text.Trim();
            if (i < _agentModels.Count)
            {
                var m = _agentModels[i].Text.Trim();
                _agents[i].Model = string.IsNullOrEmpty(m) ? null : m;
            }
            if (i < _agentColors.Count && _agentColors[i].SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
                _agents[i].AccentColor = tag;
            if (i < _agentPrompts.Count)
            {
                var p = _agentPrompts[i].Text.Trim();
                _agents[i].InitPromptOverride = string.IsNullOrEmpty(p) ? null : p;
            }
        }
    }

    // Grow _agents to the chosen count. A new agent gets a placeholder name and
    // an empty WorkDir on purpose: the workspace it belongs to already exists
    // (it is a Perforce client root), so guessing a path would either be wrong
    // or create an empty directory nobody asked for. Save makes the user fill
    // both in.
    void EnsureAgentSlots()
    {
        while (_agents.Count < _agentCount)
            _agents.Add(new AgentConfig
            {
                Name = $"agent{_agents.Count + 1}",
                AccentColor = PresetColors[_agents.Count % PresetColors.Length],
            });
    }

    void BuildAgentRows()
    {
        EnsureAgentSlots();
        int count = _agentCount;

        AgentEditGrid.Children.Clear();
        _agentNames.Clear();
        _agentDirs.Clear();
        _agentColors.Clear();
        _agentModels.Clear();

        // Build header row
        AgentEditGrid.RowDefinitions.Clear();
        AgentEditGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var hdrNum = new TextBlock { Text = "#", Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)), Margin = new Thickness(0, 0, 0, 4) };
        Grid.SetRow(hdrNum, 0); Grid.SetColumn(hdrNum, 0);
        AgentEditGrid.Children.Add(hdrNum);

        var hdrName = new TextBlock { Text = "Name", Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)), Margin = new Thickness(4, 0, 0, 4) };
        Grid.SetRow(hdrName, 0); Grid.SetColumn(hdrName, 1);
        AgentEditGrid.Children.Add(hdrName);

        var hdrDir = new TextBlock { Text = "Directory", Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)), Margin = new Thickness(4, 0, 0, 4) };
        Grid.SetRow(hdrDir, 0); Grid.SetColumn(hdrDir, 2);
        AgentEditGrid.Children.Add(hdrDir);

        var hdrModel = new TextBlock { Text = "Model", Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)), Margin = new Thickness(4, 0, 0, 4) };
        Grid.SetRow(hdrModel, 0); Grid.SetColumn(hdrModel, 3);
        AgentEditGrid.Children.Add(hdrModel);

        var hdrColor = new TextBlock { Text = "Color", Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)), Margin = new Thickness(4, 0, 0, 4) };
        Grid.SetRow(hdrColor, 0); Grid.SetColumn(hdrColor, 4);
        AgentEditGrid.Children.Add(hdrColor);

        for (int i = 0; i < count && i < _agents.Count; i++)
        {
            var agent = _agents[i];
            int row = i + 1;
            AgentEditGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var numLabel = new TextBlock
            {
                Text = $"{i + 1}",
                Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 2),
            };
            Grid.SetRow(numLabel, row);
            Grid.SetColumn(numLabel, 0);
            AgentEditGrid.Children.Add(numLabel);

            var nameBox = new TextBox
            {
                Text = agent.Name,
                Margin = new Thickness(4, 2, 4, 2),
            };
            Grid.SetRow(nameBox, row);
            Grid.SetColumn(nameBox, 1);
            AgentEditGrid.Children.Add(nameBox);
            _agentNames.Add(nameBox);

            var dirPanel = new DockPanel { Margin = new Thickness(4, 2, 4, 2) };
            var dirBrowse = new Button
            {
                Content = "...", Padding = new Thickness(4, 0, 4, 0),
                Background = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)),
                FontSize = 10, Margin = new Thickness(2, 0, 0, 0),
            };
            DockPanel.SetDock(dirBrowse, Dock.Right);
            var dirBox = new TextBox { Text = agent.WorkDir };
            dirPanel.Children.Add(dirBrowse);
            dirPanel.Children.Add(dirBox);
            int capturedI = i;
            dirBrowse.Click += (_, _) =>
            {
                var dlg = new OpenFolderDialog { Title = $"Select directory for {_agentNames[capturedI].Text}" };
                if (dlg.ShowDialog() == true) _agentDirs[capturedI].Text = dlg.FolderName;
            };
            Grid.SetRow(dirPanel, row);
            Grid.SetColumn(dirPanel, 2);
            AgentEditGrid.Children.Add(dirPanel);
            _agentDirs.Add(dirBox);

            var modelCombo = new ComboBox
            {
                IsEditable = true, Margin = new Thickness(4, 2, 0, 2), FontSize = 11,
                Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D)),
                Foreground = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
            };
            modelCombo.Items.Add("");
            foreach (var m in ProjectConfig.KnownModels)
                modelCombo.Items.Add(m);
            modelCombo.Text = agent.Model ?? "";
            Grid.SetRow(modelCombo, row);
            Grid.SetColumn(modelCombo, 3);
            AgentEditGrid.Children.Add(modelCombo);
            _agentModels.Add(modelCombo);

            var colorCombo = BuildColorCombo(agent.AccentColor);
            Grid.SetRow(colorCombo, row);
            Grid.SetColumn(colorCombo, 4);
            AgentEditGrid.Children.Add(colorCombo);
            _agentColors.Add(colorCombo);
        }
    }

    void BuildPluginButtonRows()
    {
        foreach (var pb in _project.PluginButtons)
            AddPluginRow(pb);
    }

    void AddPluginRow(PluginButton pb)
    {
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };

        var removeBtn = new Button
        {
            Content = "X", Width = 24, Height = 24,
            Background = new SolidColorBrush(Color.FromRgb(0x8B, 0x00, 0x00)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)),
            FontSize = 10, Padding = new Thickness(0),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(removeBtn, Dock.Right);
        row.Children.Add(removeBtn);

        var colorCombo = BuildColorCombo(pb.Color);
        colorCombo.Width = 60;
        colorCombo.Margin = new Thickness(4, 0, 0, 0);
        DockPanel.SetDock(colorCombo, Dock.Right);
        row.Children.Add(colorCombo);

        var labelBox = new TextBox
        {
            Text = pb.Label, Width = 100,
            Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
            Padding = new Thickness(4, 3, 4, 3), FontSize = 12,
        };
        DockPanel.SetDock(labelBox, Dock.Left);
        row.Children.Add(labelBox);

        var commandBox = new TextBox
        {
            Text = pb.Command, Margin = new Thickness(4, 0, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
            Padding = new Thickness(4, 3, 4, 3), FontSize = 12,
        };
        row.Children.Add(commandBox);

        var pluginRow = new PluginRow(labelBox, commandBox, colorCombo, removeBtn);
        _pluginRows.Add(pluginRow);
        PnlPluginButtons.Children.Add(row);

        removeBtn.Click += (_, _) =>
        {
            _pluginRows.Remove(pluginRow);
            PnlPluginButtons.Children.Remove(row);
        };
    }

    void BuildAgentPromptEditors()
    {
        PnlAgentPrompts.Children.Clear();
        _agentPrompts.Clear();

        for (int i = 0; i < _agentCount && i < _agents.Count; i++)
        {
            var agent = _agents[i];

            var label = new TextBlock
            {
                Text = $"{agent.Name.ToUpper()} override:",
                Foreground = new SolidColorBrush(Color.FromRgb(0xAA, 0xAA, 0xAA)),
                FontSize = 11, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 4, 0, 2),
            };
            PnlAgentPrompts.Children.Add(label);

            var promptBox = new TextBox
            {
                Text = agent.InitPromptOverride ?? "",
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                Height = 50, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D)),
                Foreground = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
                Padding = new Thickness(4, 3, 4, 3), FontSize = 12,
                Margin = new Thickness(0, 0, 0, 4),
            };
            PnlAgentPrompts.Children.Add(promptBox);
            _agentPrompts.Add(promptBox);
        }
    }

    ComboBox BuildColorCombo(string currentColor)
    {
        var combo = new ComboBox
        {
            Margin = new Thickness(4, 2, 0, 2),
            Width = 70,
            Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
            FontSize = 12,
        };

        int selectedIdx = 0;
        for (int c = 0; c < PresetColors.Length; c++)
        {
            var color = (Color)ColorConverter.ConvertFromString(PresetColors[c]);
            var rect = new Rectangle
            {
                Width = 40, Height = 14,
                Fill = new SolidColorBrush(color),
                RadiusX = 2, RadiusY = 2,
            };
            var item = new ComboBoxItem { Content = rect, Tag = PresetColors[c] };
            combo.Items.Add(item);

            if (PresetColors[c].Equals(currentColor, StringComparison.OrdinalIgnoreCase))
                selectedIdx = c;
        }

        combo.SelectedIndex = selectedIdx;
        return combo;
    }

    void Save()
    {
        HarvestAgents();

        var live = _agents.Take(_agentCount).ToList();

        for (int i = 0; i < live.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(live[i].Name))
            {
                Warn($"Agent {i + 1} needs a name.");
                return;
            }
            if (string.IsNullOrWhiteSpace(live[i].WorkDir))
            {
                Warn($"Agent {i + 1} ({live[i].Name}) needs a working directory.");
                return;
            }
        }

        // Mailboxes, terminal routing and the fleet rollup are all keyed by agent
        // NAME. Two agents sharing one would share a build-request file and a
        // grant, which is the double-grant the token exists to prevent arriving
        // through the config.
        var duplicate = live.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
        {
            Warn($"Two agents are both named '{duplicate.Key}'. Names must be unique: " +
                 "the coordination mailboxes are keyed by name.");
            return;
        }

        // Only for agents being ADDED, and only when the directory is missing.
        // An existing agent's WorkDir is a Perforce client root that is already
        // there; creating one from a typo would be a silent new empty workspace.
        for (int i = _project.Agents.Count; i < live.Count; i++)
        {
            try { System.IO.Directory.CreateDirectory(live[i].WorkDir); }
            catch (Exception ex)
            {
                Warn($"Could not create {live[i].WorkDir}:\n{ex.Message}");
                return;
            }
        }

        _project.AgentCount = _agentCount;
        _project.Agents = live;

        _project.Name = TxtName.Text.Trim();
        _project.InitPromptTemplate = TxtInitPrompt.Text;
        // Flattened rather than validated: a park prompt with a line break submits
        // at the break and sends its tail as a second prompt, and silently fixing
        // that is better than a dialog refusing to save over a stray newline.
        _project.ParkPromptTemplate = TxtParkPrompt.Text
            .Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        _project.P4MainPath = TxtP4MainPath.Text.Trim();
        _project.SeedPaths = TxtSeedPaths.Text
            .Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var projectModel = CmbModel.Text.Trim();
        // Store blank if it just matches the app default, so the project keeps
        // inheriting future app-default changes.
        _project.ClaudeModel =
            projectModel == _appConfig.ClaudeModel ? "" : projectModel;

        _project.PluginButtons = [];
        foreach (var pr in _pluginRows)
        {
            var label = pr.Label.Text.Trim();
            var command = pr.Command.Text.Trim();
            if (string.IsNullOrEmpty(label) || string.IsNullOrEmpty(command)) continue;
            var color = pr.Color.SelectedItem is ComboBoxItem ci && ci.Tag is string tag
                ? tag : "#2A6A6A";
            _project.PluginButtons.Add(new PluginButton { Label = label, Command = command, Color = color });
        }

        _projectService.SaveProject(_project);

        Saved = true;
        DialogResult = true;
        Close();
    }

    static void Warn(string message) =>
        MessageBox.Show(message, "Edit Project", MessageBoxButton.OK, MessageBoxImage.Warning);
}
