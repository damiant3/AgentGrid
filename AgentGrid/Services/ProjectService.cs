using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentGrid.Models;

namespace AgentGrid.Services;

public class ProjectService
{
    static readonly string AppDataRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentGrid");

    // Every instance shares one config. Concurrent instances therefore race on
    // these files -- last writer wins for tab state, which is harmless. What is
    // NOT harmless is two instances granting build tokens; that is excluded by
    // the coordinator lock in BuildQueueService, not by splitting the config.
    static readonly string ProjectsDir = Path.Combine(AppDataRoot, "projects");
    static readonly string AppConfigPath = Path.Combine(AppDataRoot, "app-config.json");

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public ProjectService()
    {
        Directory.CreateDirectory(AppDataRoot);
        Directory.CreateDirectory(ProjectsDir);
    }

    public AppConfig LoadAppConfig()
    {
        if (!File.Exists(AppConfigPath)) return new AppConfig();
        try
        {
            var json = File.ReadAllText(AppConfigPath);
            return JsonSerializer.Deserialize<AppConfig>(json, JsonOpts) ?? new AppConfig();
        }
        catch { return new AppConfig(); }
    }

    public void SaveAppConfig(AppConfig config)
    {
        WriteAtomic(AppConfigPath, JsonSerializer.Serialize(config, JsonOpts));
    }

    public ProjectConfig? LoadProject(string id)
    {
        var path = Path.Combine(ProjectsDir, $"{id}.json");
        if (!File.Exists(path)) return null;
        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<ProjectConfig>(json, JsonOpts);
        }
        catch { return null; }
    }

    public void SaveProject(ProjectConfig config)
    {
        var path = Path.Combine(ProjectsDir, $"{config.Id}.json");
        WriteAtomic(path, JsonSerializer.Serialize(config, JsonOpts));
    }

    // Two instances share these files and every tab switch rewrites the app
    // config. A torn write would leave the other instance loading a truncated file
    // and silently falling back to a blank config, so replace, never overwrite.
    //
    // The temp name carries the pid, and a loss is swallowed after retries: every
    // instance used to write the same app-config.json.tmp, so two starting in the
    // same second crashed each other out of the MainWindow ctor with an unhandled
    // IOException -- 95 launch attempts died that way across 2026-08-27..28, and
    // the machine had to be hard-rebooted out of the pile-up. Last-writer-wins is
    // this config's contract already; a dropped save is a stale tab selection,
    // where a thrown one was the whole coordinator down.
    static void WriteAtomic(string path, string contents)
    {
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                File.WriteAllText(temp, contents);
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (IOException)
            {
                Thread.Sleep(25);
            }
        }
        try { File.Delete(temp); } catch { }
    }

    public List<ProjectConfig> ListProjects()
    {
        var results = new List<ProjectConfig>();
        foreach (var file in Directory.GetFiles(ProjectsDir, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                var config = JsonSerializer.Deserialize<ProjectConfig>(json, JsonOpts);
                if (config != null) results.Add(config);
            }
            catch { }
        }
        return results;
    }

    public void DeleteProject(string id)
    {
        var path = Path.Combine(ProjectsDir, $"{id}.json");
        if (File.Exists(path)) File.Delete(path);
    }

    public async Task CloneAndSetupWorkspaces(ProjectConfig config, Action<string> progress)
    {
        var baseDir = config.BaseDirectory;
        Directory.CreateDirectory(baseDir);

        var mainDir = Path.Combine(baseDir, $"{config.Name}-main");
        progress($"Cloning {config.SourceUrl} ...");
        await RunGit($"clone \"{config.SourceUrl}\" \"{mainDir}\"", baseDir, progress);

        var strategy = config.DefaultStrategy;
        if (strategy == WorkspaceStrategy.AutoDetect)
        {
            var sizeBytes = await GetRepoSizeBytes(mainDir);
            strategy = sizeBytes > 1_073_741_824 ? WorkspaceStrategy.Worktree : WorkspaceStrategy.FullClone;
            progress($"Repo size: {sizeBytes / 1_048_576} MB — using {strategy}");
        }

        var defaultBranch = await GetDefaultBranch(mainDir);
        progress($"Default branch: {defaultBranch}");

        for (int i = 0; i < config.Agents.Count; i++)
        {
            var agent = config.Agents[i];
            var agentStrategy = agent.StrategyOverride ?? strategy;
            var agentDir = Path.Combine(baseDir, $"{config.Name}-{agent.Name}");
            agent.WorkDir = agentDir;

            if (agentStrategy == WorkspaceStrategy.Worktree)
            {
                progress($"Creating worktree for {agent.Name} ...");
                var branchName = $"agent-{agent.Name}";
                await RunGit($"worktree add \"{agentDir}\" -b {branchName} {defaultBranch}", mainDir, progress);
            }
            else
            {
                progress($"Cloning workspace for {agent.Name} ...");
                await RunGit($"clone \"{mainDir}\" \"{agentDir}\"", baseDir, progress);
                await RunGit($"remote set-url origin \"{config.SourceUrl}\"", agentDir, progress);
            }
        }

        if (string.IsNullOrEmpty(config.SidecarRoot))
            config.SidecarRoot = Path.Combine(baseDir, ".agentgrid");

        progress("Done.");
    }

    public void SetupManualWorkspaces(ProjectConfig config)
    {
        foreach (var agent in config.Agents)
            Directory.CreateDirectory(agent.WorkDir);

        if (string.IsNullOrEmpty(config.SidecarRoot))
        {
            var firstDir = config.Agents[0].WorkDir;
            var parent = Path.GetDirectoryName(firstDir) ?? firstDir;
            config.SidecarRoot = Path.Combine(parent, ".agentgrid");
        }
    }

    static async Task<string> GetDefaultBranch(string repoDir)
    {
        try
        {
            var result = await RunGitCapture("symbolic-ref --short HEAD", repoDir);
            return string.IsNullOrWhiteSpace(result) ? "main" : result.Trim();
        }
        catch { return "main"; }
    }

    static async Task<long> GetRepoSizeBytes(string repoDir)
    {
        try
        {
            var output = await RunGitCapture("count-objects -v", repoDir);
            foreach (var line in output.Split('\n'))
            {
                if (line.StartsWith("size-pack:"))
                {
                    var kb = long.Parse(line.Split(':')[1].Trim());
                    return kb * 1024;
                }
            }
        }
        catch { }
        return 0;
    }

    static async Task RunGit(string args, string workDir, Action<string> progress)
    {
        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi) ?? throw new Exception("Failed to start git");
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0)
            throw new Exception($"git {args} failed:\n{stderr}");

        if (!string.IsNullOrWhiteSpace(stderr))
            progress(stderr.Trim());
    }

    static async Task<string> RunGitCapture(string args, string workDir)
    {
        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi) ?? throw new Exception("Failed to start git");
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return stdout;
    }
}
