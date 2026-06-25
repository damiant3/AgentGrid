using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AgentGrid.Models;

namespace AgentGrid.Services;

class BuildQueueService
{
    readonly string _sidecarRoot;
    readonly Queue<string> _buildQueue = new();
    readonly Dictionary<string, AgentStatus> _statuses = new();
    string? _currentBuilder;

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public BuildQueueService(string sidecarRoot)
    {
        _sidecarRoot = sidecarRoot;
    }

    public void EnsureSidecarDirs(IEnumerable<string> agentNames)
    {
        foreach (var name in agentNames)
            Directory.CreateDirectory(Path.Combine(_sidecarRoot, name));
    }

    public void Poll()
    {
        if (string.IsNullOrEmpty(_sidecarRoot) || !Directory.Exists(_sidecarRoot))
            return;

        foreach (var dir in Directory.GetDirectories(_sidecarRoot))
        {
            var agentName = Path.GetFileName(dir);
            PollAgent(agentName, dir);
        }
    }

    void PollAgent(string name, string dir)
    {
        var requestFile = Path.Combine(dir, "build-request");
        var grantFile = Path.Combine(dir, "build-grant");
        var completeFile = Path.Combine(dir, "build-complete");
        var statusFile = Path.Combine(dir, "status.json");

        // Build-complete: agent finished building
        if (File.Exists(completeFile) && _currentBuilder == name)
        {
            TryDelete(completeFile);
            TryDelete(grantFile);
            _currentBuilder = null;
            _buildQueue.TryDequeue(out _);
            GrantNextInQueue();
        }

        // Build-request: agent wants to build
        if (File.Exists(requestFile) && !_buildQueue.Contains(name) && _currentBuilder != name)
        {
            _buildQueue.Enqueue(name);

            if (_currentBuilder == null)
                GrantNextInQueue();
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

    void GrantNextInQueue()
    {
        if (_buildQueue.Count == 0) return;
        var next = _buildQueue.Peek();
        _currentBuilder = next;

        var grantFile = Path.Combine(_sidecarRoot, next, "build-grant");
        var requestFile = Path.Combine(_sidecarRoot, next, "build-request");
        try
        {
            File.Create(grantFile).Dispose();
            TryDelete(requestFile);
        }
        catch { }
    }

    public AgentState GetBuildState(string agentName)
    {
        if (_currentBuilder == agentName)
            return AgentState.Building;
        if (_buildQueue.Contains(agentName))
            return AgentState.WaitingForBuild;
        return AgentState.Idle;
    }

    public AgentStatus? GetAgentStatus(string agentName)
    {
        return _statuses.GetValueOrDefault(agentName);
    }

    public IReadOnlyList<string> GetQueueOrder()
    {
        return _buildQueue.ToArray();
    }

    public string? CurrentBuilder => _currentBuilder;

    public void RemoveAgent(string agentName)
    {
        if (_currentBuilder == agentName)
            _currentBuilder = null;

        var newQueue = new Queue<string>(_buildQueue.Where(n => n != agentName));
        _buildQueue.Clear();
        foreach (var n in newQueue) _buildQueue.Enqueue(n);

        var dir = Path.Combine(_sidecarRoot, agentName);
        if (Directory.Exists(dir))
        {
            TryDelete(Path.Combine(dir, "build-request"));
            TryDelete(Path.Combine(dir, "build-grant"));
            TryDelete(Path.Combine(dir, "build-complete"));
        }

        if (_currentBuilder == null && _buildQueue.Count > 0)
            GrantNextInQueue();
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
