using System.Linq;
using System.Windows;
using AgentGrid.Models;
using AgentGrid.Services;

namespace AgentGrid;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppInfo.Init(e.Args);

        var projectService = new ProjectService();
        var appConfig = projectService.LoadAppConfig();

        // Migration: seed TabbedProjectIds from old ActiveProjectId
        if (appConfig.TabbedProjectIds.Count == 0 && appConfig.ActiveProjectId != null)
        {
            var project = projectService.LoadProject(appConfig.ActiveProjectId);
            if (project != null)
            {
                appConfig.TabbedProjectIds.Add(project.Id);
                appConfig.ActiveTabProjectId = project.Id;
                projectService.SaveAppConfig(appConfig);
            }
        }

        // If no tabbed projects, show setup
        if (appConfig.TabbedProjectIds.Count == 0 ||
            !appConfig.TabbedProjectIds.Any(id => projectService.LoadProject(id) != null))
        {
            var setup = new ProjectSetupWindow(projectService, appConfig);
            if (setup.ShowDialog() != true || setup.ResultProject == null)
            {
                Shutdown();
                return;
            }

            appConfig = projectService.LoadAppConfig();
            if (!appConfig.TabbedProjectIds.Contains(setup.ResultProject.Id))
            {
                appConfig.TabbedProjectIds.Add(setup.ResultProject.Id);
                appConfig.ActiveTabProjectId = setup.ResultProject.Id;
                projectService.SaveAppConfig(appConfig);
            }
        }

        var main = new MainWindow(appConfig, projectService);
        main.Show();
    }
}
