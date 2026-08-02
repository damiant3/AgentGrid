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

        BuildAgentRows();
        BuildPluginButtonRows();
        BuildAgentPromptEditors();

        BtnAddPlugin.Click += (_, _) => AddPluginRow(new PluginButton { Label = "", Command = "", Color = "#2A6A6A" });
        BtnSave.Click += (_, _) => Save();
        BtnCancel.Click += (_, _) => { DialogResult = false; Close(); };
    }

    void BuildAgentRows()
    {
        int count = _project.AgentCount;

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

        for (int i = 0; i < count && i < _project.Agents.Count; i++)
        {
            var agent = _project.Agents[i];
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
        var buttons = _project.PluginButtons.Count > 0
            ? _project.PluginButtons
            : ProjectConfig.DefaultPluginButtons;
        foreach (var pb in buttons)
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
        int count = _project.AgentCount;
        for (int i = 0; i < count && i < _project.Agents.Count; i++)
        {
            var agent = _project.Agents[i];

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
        _project.Name = TxtName.Text.Trim();
        _project.InitPromptTemplate = TxtInitPrompt.Text;
        _project.P4MainPath = TxtP4MainPath.Text.Trim();
        _project.SeedPaths = TxtSeedPaths.Text
            .Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var projectModel = CmbModel.Text.Trim();
        // Store blank if it just matches the app default, so the project keeps
        // inheriting future app-default changes.
        _project.ClaudeModel =
            projectModel == _appConfig.ClaudeModel ? "" : projectModel;

        int count = _project.AgentCount;
        for (int i = 0; i < count && i < _agentNames.Count; i++)
        {
            _project.Agents[i].Name = _agentNames[i].Text.Trim();
            _project.Agents[i].WorkDir = _agentDirs[i].Text.Trim();

            if (_agentColors[i].SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
                _project.Agents[i].AccentColor = tag;

            if (i < _agentModels.Count)
            {
                var agentModel = _agentModels[i].Text.Trim();
                _project.Agents[i].Model = string.IsNullOrEmpty(agentModel) ? null : agentModel;
            }

            if (i < _agentPrompts.Count)
            {
                var promptOverride = _agentPrompts[i].Text.Trim();
                _project.Agents[i].InitPromptOverride = string.IsNullOrEmpty(promptOverride) ? null : promptOverride;
            }
        }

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
}
