using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AgentGrid.Models;

namespace AgentGrid.Services;

// Coordinates the fleet's build/submit critical section. Agents drop request
// files into their sidecar dir (see docs/Agents/CoordinationProtocol.md); we
// verify their CL is shelved, serialize access with a FIFO token, and tell
// each agent -- via a grant file AND a message typed into its terminal --
// whether main advanced under it so it merges down before building.
//
// Threading: Poll() runs on the UI thread (DispatcherTimer). p4 calls are
// awaited off-thread but continuations return to the dispatcher context, so
// all queue/status mutations stay on the UI thread. _admitting/_granting
// guard against re-entry across ticks while an async check is in flight.
class BuildQueueService
{
    record PendingRequest(string Agent, int? Cl, string? Note, long BaselineCl);

    readonly ProjectConfig _project;
    readonly string _sidecarRoot;
    readonly Queue<PendingRequest> _queue = new();
    readonly Dictionary<string, AgentStatus> _statuses = new();
    readonly HashSet<string> _admitting = [];
    string? _currentBuilder;
    bool _granting;

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    // Set by MainWindow: types a message into the named agent's embedded
    // terminal (no-op if the terminal isn't running).
    public Action<string, string>? PostToAgent { get; set; }

    public BuildQueueService(ProjectConfig project)
    {
        _project = project;
        _sidecarRoot = project.SidecarRoot;
    }

    public void EnsureSidecarDirs()
    {
        if (string.IsNullOrEmpty(_sidecarRoot)) return;
        foreach (var agent in _project.Agents)
        {
            if (string.IsNullOrWhiteSpace(agent.Name)) continue;
            var dir = Path.Combine(_sidecarRoot, agent.Name);
            try
            {
                Directory.CreateDirectory(dir);
                // Pointer file so agents can discover their mailbox without
                // hardcoded paths. Belongs in the workspace's .p4ignore.
                if (!string.IsNullOrEmpty(agent.WorkDir) && Directory.Exists(agent.WorkDir))
                    File.WriteAllText(Path.Combine(agent.WorkDir, ".agentgrid"),
                        JsonSerializer.Serialize(new { agent = agent.Name, coordinationDir = dir }, JsonOpts));
            }
            catch { }
        }
    }

    public void Poll()
    {
        if (string.IsNullOrEmpty(_sidecarRoot) || !Directory.Exists(_sidecarRoot))
            return;

        // Only this project's agents. Sidecar roots are shared across project
        // configs in practice, and polling every directory under the root makes
        // two open tabs act as rival coordinators over the same mailboxes:
        // both grant, and whichever consumes build-complete first leaves the
        // other holding a phantom token.
        foreach (var agent in _project.Agents)
        {
            if (string.IsNullOrWhiteSpace(agent.Name)) continue;
            var dir = Path.Combine(_sidecarRoot, agent.Name);
            if (Directory.Exists(dir))
                PollAgent(agent.Name, dir);
        }
    }

    void PollAgent(string name, string dir)
    {
        var requestFile = Path.Combine(dir, "build-request");
        var grantFile = Path.Combine(dir, "build-grant");
        var completeFile = Path.Combine(dir, "build-complete");
        var statusFile = Path.Combine(dir, "status.json");

        // Build-complete: agent finished; release the token
        if (File.Exists(completeFile) && _currentBuilder == name)
        {
            TryDelete(completeFile);
            TryDelete(grantFile);
            _currentBuilder = null;
            if (_queue.Count > 0 && _queue.Peek().Agent == name)
                _queue.Dequeue();
            _ = GrantNextAsync();
        }

        // Build-request: agent wants the token
        if (File.Exists(requestFile) && !_admitting.Contains(name)
            && _queue.All(r => r.Agent != name) && _currentBuilder != name)
        {
            _admitting.Add(name);
            _ = AdmitRequestAsync(name, requestFile);
        }

        // Read status.json
        if (File.Exists(statusFile))
        {
            try
            {
                var json = File.ReadAllText(statusFile);
                var status = JsonSerializer.Deserialize<AgentStatus>(json, JsonOpts);
                if (status != null)
                    _statuses[name] = status;
            }
            catch { }
        }
    }

    async Task AdmitRequestAsync(string agent, string requestFile)
    {
        try
        {
            int? cl = null;
            string? note = null;
            try
            {
                var text = await File.ReadAllTextAsync(requestFile);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var req = JsonSerializer.Deserialize<BuildRequest>(text, JsonOpts);
                    cl = req?.Cl;
                    note = req?.Note;
                }
            }
            catch { } // malformed body -> treat as legacy empty request

            var workDir = AgentWorkDir(agent);

            if (cl is int clNum && workDir != null)
            {
                bool shelved = await HasShelvedFiles(clNum, workDir);
                if (!shelved)
                {
                    TryDelete(requestFile);
                    PostToAgent?.Invoke(agent,
                        $"[AgentGrid coordinator] DENIED: build request for CL {clNum} has no shelved files. " +
                        $"Run: p4 shelve -f -c {clNum}  then drop the request again.");
                    return;
                }
            }

            long baseline = await GetMainHeadCl(workDir);
            _queue.Enqueue(new PendingRequest(agent, cl, note, baseline));

            if (_currentBuilder == null)
                await GrantNextAsync();
            else
                PostToAgent?.Invoke(agent,
                    $"[AgentGrid coordinator] QUEUED: {_currentBuilder} holds the build token; " +
                    $"you are #{_queue.Count} in line. Do not run gates or submit until you get GO. " +
                    "I will notify you here.");
        }
        finally
        {
            _admitting.Remove(agent);
        }
    }

    async Task GrantNextAsync()
    {
        if (_granting || _currentBuilder != null || _queue.Count == 0) return;
        _granting = true;
        try
        {
            var req = _queue.Peek();
            _currentBuilder = req.Agent;

            var workDir = AgentWorkDir(req.Agent);
            long head = await GetMainHeadCl(workDir);
            List<string> newer = [];
            if (head > 0 && req.BaselineCl > 0 && head > req.BaselineCl)
                newer = await GetChangesSince(req.BaselineCl, workDir);

            var message = BuildGrantMessage(req, head, newer);

            var dir = Path.Combine(_sidecarRoot, req.Agent);
            try
            {
                var grant = new
                {
                    grantedAt = DateTime.Now,
                    mainHeadCl = head,
                    mergeDownRequired = newer.Count > 0,
                    newerChanges = newer,
                    message,
                };
                File.WriteAllText(Path.Combine(dir, "build-grant"),
                    JsonSerializer.Serialize(grant, JsonOpts));
                TryDelete(Path.Combine(dir, "build-request"));
            }
            catch { }

            PostToAgent?.Invoke(req.Agent, message);
        }
        finally
        {
            _granting = false;
        }
    }

    static string BuildGrantMessage(PendingRequest req, long head, List<string> newer)
    {
        var clPart = req.Cl is int c ? $" for CL {c}" : "";
        if (newer.Count > 0)
        {
            const int maxListed = 3;
            var listed = string.Join("; ", newer.Take(maxListed));
            if (newer.Count > maxListed)
                listed += $"; and {newer.Count - maxListed} more";
            return $"[AgentGrid coordinator] GO with MERGE{clPart}: you hold the build token, " +
                   $"but main advanced to CL {head} since your request: {listed}. " +
                   "Merge down from main into your stream, resolve, and re-shelve BEFORE running gates. " +
                   "Then build, submit, and create build-complete in your coordination dir to release the token.";
        }
        var headPart = head > 0 ? $" Main head is CL {head}, unchanged since your request." : "";
        return $"[AgentGrid coordinator] GO{clPart}: you hold the build token.{headPart} " +
               "Run gates and submit now, then create build-complete in your coordination dir to release the token.";
    }

    string? AgentWorkDir(string agent)
    {
        var dir = _project.Agents.FirstOrDefault(a => a.Name == agent)?.WorkDir;
        return !string.IsNullOrEmpty(dir) && Directory.Exists(dir) ? dir : null;
    }

    // --- Perforce queries (p4 resolves port/user/client from the agent
    // workspace's .p4config; run everything with that working directory) ---

    static async Task<bool> HasShelvedFiles(int cl, string workDir)
    {
        var (code, stdout) = await RunP4($"files @={cl}", workDir);
        return code == 0 && stdout.Contains("//");
    }

    // "//Codex/main" and "//Codex/main/" both mean "//Codex/main/...". A bare
    // directory path matches no files in p4 (exit 0, empty stdout), which
    // silently disables the head-CL check.
    string MainPathSpec()
    {
        var p = _project.P4MainPath.Trim();
        if (p.EndsWith("...")) return p;
        return p.EndsWith("/") ? p + "..." : p + "/...";
    }

    async Task<long> GetMainHeadCl(string? workDir)
    {
        if (string.IsNullOrWhiteSpace(_project.P4MainPath) || workDir == null) return 0;
        var (code, stdout) = await RunP4($"changes -m 1 -s submitted {MainPathSpec()}", workDir);
        if (code != 0) return 0;
        return ParseChangeNumber(stdout);
    }

    async Task<List<string>> GetChangesSince(long baseline, string? workDir)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(_project.P4MainPath) || workDir == null) return result;
        var (code, stdout) = await RunP4($"changes -m 20 -s submitted {MainPathSpec()}", workDir);
        if (code != 0) return result;
        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.Trim();
            if (ParseChangeNumber(trimmed) > baseline)
                result.Add(trimmed);
        }
        result.Reverse(); // oldest first
        return result;
    }

    // "Change 4721 on 2026/07/13 by damian@client 'desc'" -> 4721
    static long ParseChangeNumber(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[0] == "Change" && long.TryParse(parts[1], out var n) ? n : 0;
    }

    static async Task<(int Code, string Stdout)> RunP4(string args, string workDir)
    {
        try
        {
            var psi = new ProcessStartInfo("p4", args)
            {
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (-1, "");
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            _ = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            return (proc.ExitCode, stdout);
        }
        catch
        {
            return (-1, "");
        }
    }

    // --- UI-facing state ---

    public AgentState GetBuildState(string agentName)
    {
        if (_currentBuilder == agentName)
            return AgentState.Building;
        if (_queue.Any(r => r.Agent == agentName))
            return AgentState.WaitingForBuild;
        return AgentState.Idle;
    }

    public AgentStatus? GetAgentStatus(string agentName)
    {
        return _statuses.GetValueOrDefault(agentName);
    }

    public IReadOnlyList<string> GetQueueOrder()
    {
        return _queue.Select(r => r.Agent).ToArray();
    }

    public string? CurrentBuilder => _currentBuilder;

    // Human-initiated cancel from the UI: dequeue a waiting request or
    // revoke a held token WITHOUT killing the agent's terminal, and tell
    // the agent why. KillAgent uses RemoveAgent directly (no message --
    // the terminal is going away).
    public void CancelAgent(string agentName)
    {
        bool wasBuilder = _currentBuilder == agentName;
        bool wasQueued = _queue.Any(r => r.Agent == agentName);
        if (!wasBuilder && !wasQueued) return;

        RemoveAgent(agentName);

        PostToAgent?.Invoke(agentName, wasBuilder
            ? "[AgentGrid coordinator] REVOKED: the human released your build token. " +
              "Stop the gate dance NOW -- no build, no submit. Shelve your work, " +
              "and drop a new build-request when the CL is actually ready."
            : "[AgentGrid coordinator] CANCELLED: the human removed your queued build " +
              "request. Do not run gates or submit. Drop a new build-request when ready.");
    }

    public void RemoveAgent(string agentName)
    {
        if (_currentBuilder == agentName)
            _currentBuilder = null;

        var remaining = _queue.Where(r => r.Agent != agentName).ToList();
        _queue.Clear();
        foreach (var r in remaining) _queue.Enqueue(r);

        var dir = Path.Combine(_sidecarRoot, agentName);
        if (Directory.Exists(dir))
        {
            TryDelete(Path.Combine(dir, "build-request"));
            TryDelete(Path.Combine(dir, "build-grant"));
            TryDelete(Path.Combine(dir, "build-complete"));
        }

        if (_currentBuilder == null && _queue.Count > 0)
            _ = GrantNextAsync();
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
