using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using AgentGrid.Models;
using AgentGrid.Services;
using Microsoft.Win32;

namespace AgentGrid;

public partial class ProjectSetupWindow : Window
{
    readonly ProjectService _projectService;
    readonly AppConfig _appConfig;

    readonly List<TextBox> _agentNames = [];
    readonly List<TextBox> _agentDirs = [];
    readonly List<Button> _agentBrowse = [];
    readonly List<ComboBox> _agentColors = [];

    static readonly string[] DefaultNames = ["alpha", "bravo", "charlie", "delta"];
    static readonly string[] PresetColors =
    [
        "#264F78", "#4B3621", "#2D4A22", "#4A2545",
        "#6B4226", "#1B4D3E", "#3B3B6D", "#5C3317",
        "#2F4F4F", "#4A0E0E", "#3C4F1E", "#4E3B5E",
    ];

    int _agentCount = 4;
    bool _nameManuallyEdited;
    HashSet<string> _existingProjectNames = [];

    public ProjectConfig? ResultProject { get; private set; }

    public ProjectSetupWindow(ProjectService projectService, AppConfig appConfig)
    {
        _projectService = projectService;
        _appConfig = appConfig;
        InitializeComponent();

        TxtBaseDir.Text = appConfig.DefaultBaseDirectory;
        TxtInitPrompt.Text = ProjectConfig.DefaultInitPrompt;

        _existingProjectNames = _projectService.ListProjects()
            .Select(p => p.Name.ToLowerInvariant()).ToHashSet();

        CmbAgentCount.SelectionChanged += (_, _) =>
        {
            _agentCount = CmbAgentCount.SelectedIndex switch { 0 => 1, 1 => 2, _ => 4 };
            RebuildAgentRows();
        };

        BtnEditName.Click += (_, _) =>
        {
            TxtProjectName.IsReadOnly = false;
            TxtProjectName.IsTabStop = true;
            TxtProjectName.Foreground = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE));
            TxtProjectName.Focus();
            TxtProjectName.SelectAll();
            _nameManuallyEdited = true;
        };

        TxtProjectName.TextChanged += (_, _) =>
        {
            if (_nameManuallyEdited) AutoFillAgentDirs();
        };

        RebuildAgentRows();
        LoadExistingProjects();
        WireEvents();
        UpdateDirColumnVisibility();
    }

    void RebuildAgentRows()
    {
        AgentGrid.Children.Clear();
        AgentGrid.RowDefinitions.Clear();
        _agentNames.Clear();
        _agentDirs.Clear();
        _agentBrowse.Clear();
        _agentColors.Clear();

        AgentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var hdrNum = new TextBlock { Text = "#", Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)), Margin = new Thickness(0, 0, 0, 4) };
        Grid.SetRow(hdrNum, 0); Grid.SetColumn(hdrNum, 0);
        AgentGrid.Children.Add(hdrNum);

        var hdrName = new TextBlock { Text = "Name", Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)), Margin = new Thickness(4, 0, 0, 4) };
        Grid.SetRow(hdrName, 0); Grid.SetColumn(hdrName, 1);
        AgentGrid.Children.Add(hdrName);

        var hdrDir = new TextBlock { Text = "Directory", Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)), Margin = new Thickness(4, 0, 0, 4) };
        Grid.SetRow(hdrDir, 0); Grid.SetColumn(hdrDir, 2);
        AgentGrid.Children.Add(hdrDir);

        var hdrColor = new TextBlock { Text = "Color", Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)), Margin = new Thickness(4, 0, 0, 4) };
        Grid.SetRow(hdrColor, 0); Grid.SetColumn(hdrColor, 3);
        AgentGrid.Children.Add(hdrColor);

        for (int i = 0; i < _agentCount; i++)
        {
            int row = i + 1;
            AgentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var numLabel = new TextBlock
            {
                Text = $"{i + 1}",
                Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 2),
            };
            Grid.SetRow(numLabel, row);
            Grid.SetColumn(numLabel, 0);
            AgentGrid.Children.Add(numLabel);

            var nameBox = new TextBox { Text = DefaultNames[i % DefaultNames.Length], Margin = new Thickness(4, 2, 4, 2) };
            nameBox.TextChanged += (_, _) => AutoFillAgentDirs();
            Grid.SetRow(nameBox, row);
            Grid.SetColumn(nameBox, 1);
            AgentGrid.Children.Add(nameBox);
            _agentNames.Add(nameBox);

            var dirPanel = new DockPanel { Margin = new Thickness(4, 2, 4, 2) };
            var dirBrowse = new Button
            {
                Content = "...", Padding = new Thickness(4, 0, 4, 0),
                Background = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
                Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)),
                FontSize = 10, Margin = new Thickness(2, 0, 0, 0),
            };
            DockPanel.SetDock(dirBrowse, Dock.Right);
            var dirBox = new TextBox();
            dirPanel.Children.Add(dirBrowse);
            dirPanel.Children.Add(dirBox);
            int capturedI = i;
            dirBrowse.Click += (_, _) =>
            {
                var dlg = new OpenFolderDialog { Title = $"Select directory for agent {capturedI + 1}" };
                if (dlg.ShowDialog() == true) _agentDirs[capturedI].Text = dlg.FolderName;
            };
            Grid.SetRow(dirPanel, row);
            Grid.SetColumn(dirPanel, 2);
            AgentGrid.Children.Add(dirPanel);
            _agentDirs.Add(dirBox);
            _agentBrowse.Add(dirBrowse);

            var colorCombo = BuildColorCombo(i);
            Grid.SetRow(colorCombo, row);
            Grid.SetColumn(colorCombo, 3);
            AgentGrid.Children.Add(colorCombo);
            _agentColors.Add(colorCombo);
        }

        UpdateDirColumnVisibility();
        AutoFillAgentDirs();
    }

    ComboBox BuildColorCombo(int defaultIdx)
    {
        var combo = new ComboBox
        {
            Margin = new Thickness(4, 2, 0, 2),
            Width = 70,
        };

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
        }

        combo.SelectedIndex = defaultIdx % PresetColors.Length;
        return combo;
    }

    void UpdateDirColumnVisibility()
    {
        bool manual = RbManual.IsChecked == true;
        ColDir.Width = new GridLength(2, GridUnitType.Star);

        for (int i = 0; i < _agentDirs.Count; i++)
        {
            _agentDirs[i].IsReadOnly = !manual;
            _agentDirs[i].Foreground = manual
                ? new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE))
                : new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99));
            if (_agentDirs[i].Parent is DockPanel dp)
            {
                dp.Visibility = Visibility.Visible;
                foreach (var child in dp.Children)
                    if (child is Button b) b.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        PnlClone.Visibility = manual ? Visibility.Collapsed : Visibility.Visible;
        AutoFillAgentDirs();
    }

    void LoadExistingProjects()
    {
        var projects = _projectService.ListProjects();
        LstProjects.ItemsSource = projects.Where(p => !p.IsArchived).ToList();
    }

    void WireEvents()
    {
        RbClone.Checked += (_, _) => { UpdateDirColumnVisibility(); AutoFillProjectName(); };
        RbManual.Checked += (_, _) => { UpdateDirColumnVisibility(); AutoFillProjectName(); };

        TxtGitUrl.TextChanged += (_, _) => { AutoFillProjectName(); AutoFillAgentDirs(); };
        TxtBaseDir.TextChanged += (_, _) => { AutoFillProjectName(); AutoFillAgentDirs(); };

        BtnBrowseBase.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = "Select Base Directory" };
            if (dlg.ShowDialog() == true) TxtBaseDir.Text = dlg.FolderName;
        };

        BtnCreate.Click += async (_, _) => await CreateProject();

        BtnCancel1.Click += (_, _) => { DialogResult = false; Close(); };
        BtnCancel2.Click += (_, _) => { DialogResult = false; Close(); };

        BtnOpen.Click += (_, _) => OpenSelected();
        BtnDelete.Click += (_, _) => DeleteSelected();
    }

    void AutoFillProjectName()
    {
        if (_nameManuallyEdited) return;

        string baseName;
        if (RbClone.IsChecked == true && !string.IsNullOrWhiteSpace(TxtGitUrl.Text))
            baseName = ExtractRepoName(TxtGitUrl.Text.Trim());
        else
            baseName = ExtractDirName(TxtBaseDir.Text.Trim());

        if (string.IsNullOrEmpty(baseName)) return;

        TxtProjectName.Text = MakeUniqueName(baseName);
    }

    string MakeUniqueName(string baseName)
    {
        if (!_existingProjectNames.Contains(baseName.ToLowerInvariant()))
            return baseName;

        for (int n = 2; n < 100; n++)
        {
            var candidate = $"{baseName}{n}";
            if (!_existingProjectNames.Contains(candidate.ToLowerInvariant()))
                return candidate;
        }
        return baseName;
    }

    static string ExtractDirName(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        path = path.TrimEnd('\\', '/');
        var name = System.IO.Path.GetFileName(path);
        return string.IsNullOrEmpty(name) ? "" : name;
    }

    void AutoFillAgentDirs()
    {
        var baseDir = TxtBaseDir.Text.Trim();
        var projectName = TxtProjectName.Text.Trim();
        if (string.IsNullOrEmpty(baseDir)) return;

        bool manual = RbManual.IsChecked == true;

        for (int i = 0; i < _agentDirs.Count; i++)
        {
            if (manual && _agentCount == 1)
            {
                _agentDirs[i].Text = baseDir;
            }
            else
            {
                var agentName = _agentNames[i].Text.Trim();
                if (string.IsNullOrEmpty(agentName)) agentName = DefaultNames[i % DefaultNames.Length];
                if (!string.IsNullOrEmpty(projectName))
                    _agentDirs[i].Text = System.IO.Path.Combine(baseDir, $"{projectName}-{agentName}");
            }
        }
    }

    static string ExtractRepoName(string url)
    {
        url = url.TrimEnd('/');
        if (url.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            url = url[..^4];

        var lastSlash = url.LastIndexOf('/');
        if (lastSlash >= 0)
            return url[(lastSlash + 1)..];

        var lastColon = url.LastIndexOf(':');
        if (lastColon >= 0)
            return url[(lastColon + 1)..];

        return url;
    }

    async Task CreateProject()
    {
        var name = TxtProjectName.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            MessageBox.Show("Enter a project name.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var config = new ProjectConfig
        {
            Name = name,
            BaseDirectory = TxtBaseDir.Text.Trim(),
            InitPromptTemplate = TxtInitPrompt.Text,
            AgentCount = _agentCount,
        };

        if (RbClone.IsChecked == true)
        {
            config.SourceUrl = TxtGitUrl.Text.Trim();
            if (string.IsNullOrEmpty(config.SourceUrl))
            {
                MessageBox.Show("Enter a Git URL.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            config.DefaultStrategy = CmbStrategy.SelectedIndex switch
            {
                1 => WorkspaceStrategy.FullClone,
                2 => WorkspaceStrategy.Worktree,
                _ => WorkspaceStrategy.AutoDetect,
            };
        }

        for (int i = 0; i < _agentCount; i++)
        {
            var agentName = _agentNames[i].Text.Trim();
            if (string.IsNullOrEmpty(agentName)) agentName = DefaultNames[i % DefaultNames.Length];

            var color = PresetColors[0];
            if (_agentColors[i].SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
                color = tag;

            var agent = new AgentConfig
            {
                Name = agentName,
                AccentColor = color,
            };

            if (RbManual.IsChecked == true)
                agent.WorkDir = _agentDirs[i].Text.Trim();

            config.Agents.Add(agent);
        }

        BtnCreate.IsEnabled = false;
        TxtProgress.Text = "Starting...";

        try
        {
            if (RbClone.IsChecked == true)
            {
                await _projectService.CloneAndSetupWorkspaces(config, msg =>
                    Dispatcher.Invoke(() => TxtProgress.Text = msg));
            }
            else
            {
                _projectService.SetupManualWorkspaces(config);
            }

            _projectService.SaveProject(config);

            _appConfig.ActiveProjectId = config.Id;
            if (!_appConfig.TabbedProjectIds.Contains(config.Id))
                _appConfig.TabbedProjectIds.Add(config.Id);
            _appConfig.ActiveTabProjectId = config.Id;
            if (!_appConfig.RecentProjectIds.Contains(config.Id))
                _appConfig.RecentProjectIds.Insert(0, config.Id);
            _projectService.SaveAppConfig(_appConfig);

            ResultProject = config;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            TxtProgress.Text = "";
            MessageBox.Show($"Setup failed:\n{ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BtnCreate.IsEnabled = true;
        }
    }

    void OpenSelected()
    {
        if (LstProjects.SelectedItem is not ProjectConfig selected) return;

        _appConfig.ActiveProjectId = selected.Id;
        if (!_appConfig.TabbedProjectIds.Contains(selected.Id))
            _appConfig.TabbedProjectIds.Add(selected.Id);
        _appConfig.ActiveTabProjectId = selected.Id;
        _appConfig.RecentProjectIds.Remove(selected.Id);
        _appConfig.RecentProjectIds.Insert(0, selected.Id);
        _projectService.SaveAppConfig(_appConfig);

        ResultProject = selected;
        DialogResult = true;
        Close();
    }

    void DeleteSelected()
    {
        if (LstProjects.SelectedItem is not ProjectConfig selected) return;

        if (MessageBox.Show($"Delete project '{selected.Name}'?\n\nThis removes the config only, not the workspace directories.",
                "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        _projectService.DeleteProject(selected.Id);
        _appConfig.RecentProjectIds.Remove(selected.Id);
        _appConfig.TabbedProjectIds.Remove(selected.Id);
        if (_appConfig.ActiveProjectId == selected.Id)
            _appConfig.ActiveProjectId = null;
        if (_appConfig.ActiveTabProjectId == selected.Id)
            _appConfig.ActiveTabProjectId = null;
        _projectService.SaveAppConfig(_appConfig);

        LoadExistingProjects();
    }
}
