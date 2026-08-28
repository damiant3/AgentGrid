using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using AgentGrid.Models;
using AgentGrid.Services;

namespace AgentGrid;

public partial class App : Application
{
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);
    const int SW_RESTORE = 9;

    // Held for the life of the process; the OS releases it however the process
    // dies, so a crash never wedges the next launch.
    static Mutex? _instanceGate;

    // One instance per INSTALL, not per machine. Dev beside stable is supported
    // (different directories, and the coordinator lock decides who grants); a
    // second copy of the SAME install is never wanted, and "launch, see nothing,
    // launch again" is how the config-write race got twenty instances killing
    // each other on 2026-08-28. The loser surfaces the winner's window and exits.
    static bool ClaimInstance()
    {
        var key = "AgentGrid-" + string.Concat(
            AppContext.BaseDirectory.ToLowerInvariant().Where(char.IsLetterOrDigit));

        _instanceGate = new Mutex(initiallyOwned: true, key, out var acquired);
        if (acquired) return true;

        // Not created by us, but possibly abandoned by a dead holder: a mutex
        // outlives its owner briefly, and claiming it here is what lets a launch
        // right after a crash proceed instead of refusing against a ghost.
        try { if (_instanceGate.WaitOne(0)) return true; }
        catch (AbandonedMutexException) { return true; }

        SurfaceRunningInstance();
        return false;
    }

    static void SurfaceRunningInstance()
    {
        try
        {
            var myPath = Environment.ProcessPath;
            foreach (var p in Process.GetProcessesByName("AgentGrid"))
            {
                try
                {
                    if (p.Id == Environment.ProcessId) continue;
                    if (!string.Equals(p.MainModule?.FileName, myPath,
                            StringComparison.OrdinalIgnoreCase)) continue;
                    if (p.MainWindowHandle == IntPtr.Zero) continue;

                    ShowWindow(p.MainWindowHandle, SW_RESTORE);
                    SetForegroundWindow(p.MainWindowHandle);
                    return;
                }
                catch { }
            }
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppInfo.Init(e.Args);

        if (!ClaimInstance())
        {
            Shutdown();
            return;
        }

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
