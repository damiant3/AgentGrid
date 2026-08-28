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
// to merge down from main before it builds.
//
// The merge-down is unconditional, and the reason is NOT that Perforce refuses
// a copy-up from an unmerged stream -- the fleet retired that explanation. The
// token holds main still from the moment of the grant, so the merge-down is how
// the agent's source becomes the head the token is protecting; gating before it
// certifies source nobody will submit. (This replaced a check that compared
// main's head at request time against its head at grant time -- which measured
// drift while an agent WAITED in the queue, not the drift it accumulated while
// WORKING. With an empty queue those two moments are milliseconds apart, so the
// check could essentially never fire and agents were cleared to build against
// streams tens of changelists stale.)
//
// Threading: Poll() runs on the UI thread (DispatcherTimer). p4 calls are
// awaited off-thread but continuations return to the dispatcher context, so
// all queue/status mutations stay on the UI thread. _admitting/_granting
// guard against re-entry across ticks while an async check is in flight.
class BuildQueueService
{
    record PendingRequest(string Agent, int? Cl, string? Note);

    // The projects this service coordinates. Normally one -- but a fleet split
    // across two project configs that both submit to the same Perforce main is
    // ONE critical section, so those tabs share one service and one token. Codex
    // was split exactly that way (blu/fester/reek/val in one config, red in
    // another) and each config granted its own token: red could be told GO while
    // val held it, both racing //Codex/main. The domain, not the project, is the
    // unit of serialization.
    readonly List<ProjectConfig> _projects = [];

    // Identifies the critical section: the normalized P4MainPath, or the project
    // id when Perforce is not configured (no shared main, nothing to race over).
    readonly string _domain;

    readonly Queue<PendingRequest> _queue = new();
    readonly Dictionary<string, AgentStatus> _statuses = new();
    readonly HashSet<string> _admitting = [];
    string? _currentBuilder;
    DateTime? _tokenGrantedAt;
    bool _granting;

    // Cross-process coordinator lock. Exactly one AgentGrid instance may grant
    // build tokens for a given project: two coordinators over the same mailboxes
    // both grant, and whichever consumes build-complete first leaves the other
    // holding a phantom token. The lock is the OPEN HANDLE, not the file's
    // existence -- a crashed instance's handle dies with the process, so the next
    // instance acquires cleanly and a stale file on disk is harmless.
    FileStream? _lock;
    string? _lockOwner;

    public bool IsCoordinator => _lock != null;

    // Identity of the instance that holds the lock, when it isn't us.
    public string? CoordinatedBy => _lock == null ? _lockOwner : null;

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    // Set by MainWindow: types a message into the named agent's embedded
    // terminal (no-op if the terminal isn't running).
    public Action<string, string>? PostToAgent { get; set; }

    // Set by MainWindow, which owns the terminals: what we can see about an agent
    // without asking it. Null before it is wired, and for an agent with no slot.
    public Func<string, AgentObservation?>? ObserveAgent { get; set; }

    // The rollup, rebuilt every tick and published to disk so a manager agent can
    // read the whole domain in one file instead of walking every mailbox.
    public FleetStatus? Fleet { get; private set; }

    // Claim overlaps already announced, so a standing collision is reported once
    // rather than every second. Dropped when the overlap clears, which is what
    // makes a recurrence announce itself again.
    readonly HashSet<string> _announcedConflicts = [];

    public BuildQueueService(string domain, ProjectConfig project)
    {
        _domain = domain;
        _projects.Add(project);
    }

    public void AddProject(ProjectConfig project)
    {
        if (!_projects.Any(p => p.Id == project.Id))
            _projects.Add(project);
    }

    // Returns the number of projects still coordinated. MainWindow releases the
    // lock and drops the service only when the last one leaves -- releasing it
    // when one of two Codex tabs closes would abandon the other tab's fleet.
    public int RemoveProject(string projectId)
    {
        _projects.RemoveAll(p => p.Id == projectId);
        return _projects.Count;
    }

    // Every (project, agent) pair in the domain. Sidecar roots are per project:
    // they happen to be identical across the Codex configs today, but the mailbox
    // of an agent belongs to ITS project's root, not to whichever project was
    // added first.
    IEnumerable<(string Name, string Dir)> Mailboxes()
    {
        foreach (var project in _projects)
        {
            if (string.IsNullOrEmpty(project.SidecarRoot)) continue;
            foreach (var agent in project.Agents)
            {
                if (string.IsNullOrWhiteSpace(agent.Name)) continue;
                yield return (agent.Name, Path.Combine(project.SidecarRoot, agent.Name));
            }
        }
    }

    string? AgentDir(string agentName) =>
        Mailboxes().FirstOrDefault(m => m.Name == agentName).Dir;

    public void EnsureSidecarDirs()
    {
        foreach (var project in _projects)
        foreach (var agent in project.Agents)
        {
            if (string.IsNullOrEmpty(project.SidecarRoot)) continue;
            if (string.IsNullOrWhiteSpace(agent.Name)) continue;
            var dir = Path.Combine(project.SidecarRoot, agent.Name);
            try
            {
                Directory.CreateDirectory(dir);
                var inbox = Path.Combine(dir, "inbox");
                var outbox = Path.Combine(dir, "outbox");
                Directory.CreateDirectory(inbox);
                Directory.CreateDirectory(outbox);

                // Pointer file so agents can discover their mailbox without
                // hardcoded paths. Belongs in the workspace's .p4ignore.
                if (!string.IsNullOrEmpty(agent.WorkDir) && Directory.Exists(agent.WorkDir))
                    File.WriteAllText(Path.Combine(agent.WorkDir, ".agentgrid"),
                        JsonSerializer.Serialize(new
                        {
                            agent = agent.Name,
                            coordinationDir = dir,
                            inbox,
                            outbox,
                            fleetStatus = FleetStatusPath,
                        }, JsonOpts));
            }
            catch { }
        }
    }

    public void Poll()
    {
        if (LockPath == null) return;

        // Retried every tick: if the coordinating instance exits, we take over
        // without a restart.
        TryAcquireLock();

        // Only the agents of this domain's projects. Sidecar roots are shared
        // across project configs in practice, and polling every directory under
        // the root makes unrelated tabs act as rival coordinators over the same
        // mailboxes.
        foreach (var (name, dir) in Mailboxes())
        {
            if (!Directory.Exists(dir)) continue;

            // An observer still SHOWS the fleet (status.json is a broadcast), it
            // just never answers the protocol.
            ReadStatus(name, dir);
            if (IsCoordinator)
            {
                PollRelease(name, dir);
                PollOutbox(name, dir);
            }
        }

        if (IsCoordinator)
            AdmitOldestPending();

        Fleet = BuildFleetView();

        // An observer builds the view (it drives its own dashboard) but does not
        // publish it: two instances writing the same rollup would interleave, and
        // only the coordinator's copy knows the real token state.
        if (IsCoordinator)
        {
            AnnounceConflicts(Fleet);
            WriteFleetStatus(Fleet);
        }
    }

    // --- Fleet rollup ---

    FleetStatus BuildFleetView()
    {
        var rows = new List<FleetAgent>();
        var claims = new List<(string Agent, List<string> Claim)>();

        foreach (var project in _projects)
        foreach (var agent in project.Agents)
        {
            if (string.IsNullOrWhiteSpace(agent.Name)) continue;

            var status = _statuses.GetValueOrDefault(agent.Name);
            var seen = ObserveAgent?.Invoke(agent.Name);
            var claim = status?.Claim ?? [];

            // A claim only stakes ground while the agent says it is on it. An
            // Idle agent's last claim is a record of where it WAS, and treating
            // it as live would have the manager routing work around nobody.
            if (claim.Count > 0 && status is { State: not AgentState.Idle })
                claims.Add((agent.Name, claim));

            rows.Add(new FleetAgent(
                project.Name, agent.Name,
                status?.State ?? AgentState.Idle, status?.Task, claim, status?.Timestamp,
                seen?.TerminalRunning ?? false, seen?.ContextPercent, seen?.LastActivityUtc,
                seen?.AtRest, GetBuildState(agent.Name), []));
        }

        var conflicts = FindConflicts(claims);
        for (int i = 0; i < rows.Count; i++)
            if (conflicts.TryGetValue(rows[i].Agent, out var others))
                rows[i] = rows[i] with { ConflictsWith = others };

        return new FleetStatus(
            _domain, DateTime.Now, _currentBuilder, TokenHeldFor?.TotalMinutes,
            GetQueueOrder(), rows);
    }

    // Two claims overlap when either contains the other as a path fragment:
    // "codex/compiler/" and "codex/compiler/Lexer.codex" are the same ground, and
    // the agent standing on the narrower one is the one who does not know it.
    static Dictionary<string, IReadOnlyList<string>> FindConflicts(
        List<(string Agent, List<string> Claim)> claims)
    {
        var found = new Dictionary<string, List<string>>();

        for (int a = 0; a < claims.Count; a++)
        for (int b = a + 1; b < claims.Count; b++)
        {
            if (!Overlaps(claims[a].Claim, claims[b].Claim)) continue;

            found.TryAdd(claims[a].Agent, []);
            found.TryAdd(claims[b].Agent, []);
            found[claims[a].Agent].Add(claims[b].Agent);
            found[claims[b].Agent].Add(claims[a].Agent);
        }

        return found.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value);
    }

    static bool Overlaps(List<string> left, List<string> right)
    {
        foreach (var l in left)
        foreach (var r in right)
        {
            var x = Normalize(l);
            var y = Normalize(r);
            if (x.Length == 0 || y.Length == 0) continue;
            if (x.Contains(y, StringComparison.OrdinalIgnoreCase) ||
                y.Contains(x, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static string Normalize(string claim) => claim.Trim().Replace('\\', '/').Trim('/');

    void AnnounceConflicts(FleetStatus fleet)
    {
        var live = new HashSet<string>();

        foreach (var row in fleet.Agents)
        foreach (var other in row.ConflictsWith)
        {
            var key = string.CompareOrdinal(row.Agent, other) < 0
                ? $"{row.Agent}|{other}" : $"{other}|{row.Agent}";
            live.Add(key);
            if (!_announcedConflicts.Add(key)) continue;

            var mine = string.Join(", ", row.Claim);
            PostToAgent?.Invoke(row.Agent,
                $"[AgentGrid coordinator] CLAIM OVERLAP: {other} is working the same ground you claimed " +
                $"({mine}). Neither of you is wrong and neither of you is stopped -- but one of you is about " +
                "to redo the other's work or clobber it. Send a fleet message and settle who takes it.");
        }

        _announcedConflicts.RemoveWhere(k => !live.Contains(k));
    }

    // Named from the domain, beside the coordinator lock, for the same reason: the
    // unit is the Perforce main. A fleet split across several project configs is
    // ONE fleet, and a per-project rollup would show each half only itself.
    string? FleetStatusPath =>
        SidecarRoot is string root ? Path.Combine(root, $"{DomainFileName}.fleet.json") : null;

    void WriteFleetStatus(FleetStatus fleet)
    {
        if (FleetStatusPath is not string path) return;
        try
        {
            // Replaced, never overwritten in place: agents read this file on their
            // own schedule and a torn read is a manager acting on half a fleet.
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(fleet, JsonOpts));
            File.Move(temp, path, overwrite: true);
        }
        catch { }
    }

    void PollRelease(string name, string dir)
    {
        var grantFile = Path.Combine(dir, "build-grant");
        var completeFile = FindProtocolFile(dir, "build-complete");

        if (!File.Exists(completeFile) || _currentBuilder != name) return;

        TryDelete(completeFile);
        TryDelete(grantFile);
        SetBuilder(null);
        if (_queue.Count > 0 && _queue.Peek().Agent == name)
            _queue.Dequeue();
        _ = GrantNextAsync();
    }

    // Admit the OLDEST outstanding request, one at a time.
    //
    // Two reasons this is not just "loop over the agents and admit any request":
    //
    // 1. Order. Iterating the agent list admits in CONFIG order, so a coordinator
    //    restart -- which re-admits every request file still on disk -- would
    //    reshuffle a queue that agents have been waiting in. Ordering by the
    //    request file's write time rebuilds the real arrival order across a
    //    restart, which is the whole point of leaving those files on disk.
    //
    // 2. Races. Admission is async (it shells out to p4), so admitting several at
    //    once means the queue order is decided by whichever p4 check returns
    //    first. Waiting for _admitting to drain makes FIFO actually FIFO. It costs
    //    a poll tick per request, which nobody can perceive.
    void AdmitOldestPending()
    {
        if (_admitting.Count > 0) return;

        string? oldestAgent = null;
        string? oldestFile = null;
        var oldestTime = DateTime.MaxValue;

        foreach (var (name, dir) in Mailboxes())
        {
            if (_currentBuilder == name || _queue.Any(r => r.Agent == name)) continue;
            if (!Directory.Exists(dir)) continue;

            var requestFile = FindProtocolFile(dir, "build-request");
            if (!File.Exists(requestFile)) continue;

            var written = File.GetLastWriteTimeUtc(requestFile);
            if (written >= oldestTime) continue;

            oldestTime = written;
            oldestAgent = name;
            oldestFile = requestFile;
        }

        if (oldestAgent == null || oldestFile == null) return;

        _admitting.Add(oldestAgent);
        _ = AdmitRequestAsync(oldestAgent, oldestFile);
    }

    // Parsed field by field rather than deserialized whole. A strict deserialize
    // throws on any state string that is not an exact enum member -- an agent that
    // writes "Waiting" instead of "WaitingForBuild" had its ENTIRE status discarded,
    // task and all, and its dot silently went stale. An unrecognized state now just
    // leaves the state alone; it never costs us the rest of the record.
    void ReadStatus(string name, string dir)
    {
        var statusFile = Path.Combine(dir, "status.json");
        if (!File.Exists(statusFile)) return;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(statusFile));
            var root = doc.RootElement;

            var previous = _statuses.GetValueOrDefault(name);
            _statuses[name] = new AgentStatus
            {
                State = ParseState(ReadString(Find(root, "state"))) ?? previous?.State ?? AgentState.Idle,
                Task = ReadString(Find(root, "task")) ?? previous?.Task,
                Claim = ReadStrings(Find(root, "claim", "claims", "owns")) ?? previous?.Claim ?? [],
                Timestamp = File.GetLastWriteTime(statusFile),
            };
        }
        catch { }
    }

    // A claim is written as one string or a list of them, because agents write
    // both. Null (not empty) when the field is absent, so an agent that omits it
    // keeps the claim it last declared instead of silently releasing its ground.
    static List<string>? ReadStrings(JsonElement? el)
    {
        if (el is not JsonElement v) return null;

        if (v.ValueKind == JsonValueKind.String)
            return v.GetString() is string s && s.Trim().Length > 0 ? [s.Trim()] : [];

        if (v.ValueKind != JsonValueKind.Array) return null;

        var list = new List<string>();
        foreach (var item in v.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is string s && s.Trim().Length > 0)
                list.Add(s.Trim());
        return list;
    }

    static AgentState? ParseState(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)) return null;
        if (Enum.TryParse<AgentState>(state, ignoreCase: true, out var parsed)) return parsed;
        // The one near miss worth honouring: the UI calls it WaitingForBuild, and
        // agents reliably call it Waiting.
        if (state.Trim().Equals("waiting", StringComparison.OrdinalIgnoreCase))
            return AgentState.WaitingForBuild;
        return null;
    }

    // --- Fleet messages ---
    //
    // A note from one agent to another used to travel through the depot:
    // submit to the dev stream, copy up to main, recipient merges down. The
    // mailboxes are shared local disk that every agent already reaches, so the
    // message goes straight across instead.
    //
    // An agent writes only to its OWN outbox and the coordinator does the
    // routing, which is what keeps the protocol rule "never write to another
    // agent's directory" true for agents.

    void PollOutbox(string sender, string dir)
    {
        var outbox = Path.Combine(dir, "outbox");
        if (!Directory.Exists(outbox)) return;

        string[] files;
        try { files = Directory.GetFiles(outbox); }
        catch { return; }

        foreach (var file in files)
        {
            // Nothing makes an agent write this file atomically, and a message
            // read while it is still being written parses as malformed and is
            // answered as one. Letting it settle for a tick costs a second of
            // latency on a channel where a second is nothing.
            try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromSeconds(1)) continue; }
            catch { continue; }

            var (to, text) = ParseMessage(file);

            if (text == null || string.IsNullOrWhiteSpace(to))
            {
                Archive(outbox, "failed", file);
                PostToAgent?.Invoke(sender,
                    "[AgentGrid coordinator] UNDELIVERED: a file in your outbox is not a message I can read. " +
                    "It must be JSON: { \"to\": \"<agent name>\" or \"fleet\", \"text\": \"one line\" }.");
                continue;
            }

            // sent/ is the SENDER'S DELIVERY RECEIPT, which the protocol tells
            // agents to check instead of trusting that writing the file was
            // enough -- the failure it exists for is a sender who believes they
            // answered and did not. So only a message that actually reached a
            // mailbox may land there. This used to archive before the parse and
            // before delivery, which put a message with a typo'd recipient in
            // sent/ and made the one check agents are told to trust say yes to a
            // message nobody ever received. Undeliverable goes to failed/ rather
            // than staying put, or it is re-read and re-refused every tick.
            Archive(outbox, Deliver(sender, to!, text) ? "sent" : "failed", file);
        }
    }

    bool Deliver(string sender, string to, string text)
    {
        bool broadcast = to.Trim().Equals("fleet", StringComparison.OrdinalIgnoreCase)
                      || to.Trim().Equals("all", StringComparison.OrdinalIgnoreCase);

        // A broadcast does not echo back to its sender.
        var recipients = Mailboxes()
            .Where(m => broadcast
                ? !m.Name.Equals(sender, StringComparison.OrdinalIgnoreCase)
                : m.Name.Equals(to.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (recipients.Count == 0)
        {
            var known = string.Join(", ", Mailboxes().Select(m => m.Name));
            PostToAgent?.Invoke(sender,
                $"[AgentGrid coordinator] UNDELIVERED: no agent named '{to}' in this fleet. " +
                $"Known agents: {known}. Use one of those, or \"fleet\" for everyone.");
            return false;
        }

        var at = DateTime.Now;
        foreach (var (name, recipientDir) in recipients)
        {
            WriteInbox(recipientDir, sender, at, text);
            PostToAgent?.Invoke(name, $"[fleet message from {sender}] {text}");
        }

        return true;
    }

    // The inbox copy is the durable half of the delivery: a terminal that is
    // not running drops the typed notification, and unlike a build grant the
    // message is still there to be read at next launch. The recipient deletes
    // it once absorbed, the same consumption rule the workplan outbox uses.
    static void WriteInbox(string recipientDir, string sender, DateTime at, string text)
    {
        try
        {
            var inbox = Path.Combine(recipientDir, "inbox");
            Directory.CreateDirectory(inbox);
            File.WriteAllText(
                Path.Combine(inbox, $"{at:yyyyMMdd-HHmmss-fff}-from-{sender}.json"),
                JsonSerializer.Serialize(new { from = sender, at, text }, JsonOpts));
        }
        catch { }
    }

    static void Archive(string outbox, string folder, string file)
    {
        try
        {
            var dest = Path.Combine(outbox, folder);
            Directory.CreateDirectory(dest);
            File.Move(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        }
        catch { TryDelete(file); }
    }

    // Aliases for the same reason ParseRequest has them: agents write the field
    // they reach for, and an unread message is worse than a lenient parser.
    static (string? To, string? Text) ParseMessage(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            return (ReadString(Find(root, "to", "recipient", "for")),
                    ReadString(Find(root, "text", "message", "note", "body")));
        }
        catch { return (null, null); }
    }

    // --- Coordinator lock ---

    // One lock per DOMAIN, not per project -- that is what excludes a second
    // instance from granting a token for the same Perforce main. Named from the
    // domain so the file on disk says which main it guards
    // ("//Codex/main/..." -> "Codex-main.coordinator"); a Perforce-less project
    // keeps its old "<projectId>.coordinator" name, so existing locks carry over.
    string? SidecarRoot
    {
        get
        {
            var root = _projects.Select(p => p.SidecarRoot)
                .FirstOrDefault(r => !string.IsNullOrEmpty(r));
            return root != null && Directory.Exists(root) ? root : null;
        }
    }

    string DomainFileName =>
        string.Concat(_domain.Trim('/', '.')
            .Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-'))
            .Trim('-');

    string? LockPath =>
        SidecarRoot is string root ? Path.Combine(root, $"{DomainFileName}.coordinator") : null;

    void TryAcquireLock()
    {
        if (_lock != null) return;
        if (LockPath is not string lockPath) return;

        try
        {
            // FileShare.Read so an observer can read WHO holds it; the write
            // handle is what excludes a second coordinator.
            var stream = new FileStream(lockPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            var identity = JsonSerializer.Serialize(new
            {
                channel = AppInfo.Channel,
                version = AppInfo.Version,
                pid = Environment.ProcessId,
                since = DateTime.Now,
            }, JsonOpts);
            stream.Write(System.Text.Encoding.UTF8.GetBytes(identity));
            stream.Flush();

            _lock = stream;
            _lockOwner = null;
            AdoptOutstandingGrant();
        }
        catch (IOException)
        {
            // Held by another instance -- we are an observer this tick.
            _lockOwner = ReadLockOwner(lockPath);
        }
        catch (UnauthorizedAccessException)
        {
            _lockOwner = ReadLockOwner(lockPath);
        }
    }

    // A build-grant file on disk means an agent is holding the token RIGHT NOW --
    // it was granted by an instance that has since died, or by one whose lock we
    // just took over. Adopt it. Starting with an empty queue instead would hand
    // the token to the next requester while the holder is still building: the
    // exact double-grant the lock exists to prevent. Outstanding build-request
    // files need no such care -- ordinary polling re-admits them.
    void AdoptOutstandingGrant()
    {
        foreach (var (name, dir) in Mailboxes())
        {
            var grantFile = Path.Combine(dir, "build-grant");
            if (!File.Exists(grantFile)) continue;

            _currentBuilder = name;
            _tokenGrantedAt = ReadGrantTime(grantFile) ?? DateTime.Now;
            return;
        }
    }

    // The hold clock must survive the handover, or a token held for hours reads
    // as freshly granted and nobody goes looking.
    static DateTime? ReadGrantTime(string grantFile)
    {
        try
        {
            var grant = JsonSerializer.Deserialize<GrantFile>(File.ReadAllText(grantFile), JsonOpts);
            return grant?.GrantedAt;
        }
        catch { return null; }
    }

    record GrantFile(DateTime? GrantedAt);

    static string ReadLockOwner(string lockPath)
    {
        try
        {
            using var fs = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            var owner = JsonSerializer.Deserialize<LockOwner>(reader.ReadToEnd(), JsonOpts);
            return owner == null ? "another instance" : $"{owner.Channel} (pid {owner.Pid})";
        }
        catch { return "another instance"; }
    }

    record LockOwner(string? Channel, string? Version, int Pid);

    // Called when the tab closes or the app exits. A held token is left alone:
    // the agent still owns it, and the next coordinator to acquire the lock
    // rebuilds its view from the mailbox files.
    public void ReleaseLock()
    {
        if (_lock == null) return;
        try { _lock.Dispose(); } catch { }
        _lock = null;
        if (LockPath is string path) TryDelete(path);
    }

    async Task AdmitRequestAsync(string agent, string requestFile)
    {
        try
        {
            string text;
            try { text = await File.ReadAllTextAsync(requestFile); }
            catch { text = ""; }

            var (cl, note, malformed) = ParseRequest(text);

            // A body we cannot read a CL out of is REFUSED, never admitted. It used
            // to fall through to the legacy empty-request path, which queues with no
            // Perforce check at all -- so one typo in the JSON silently turned the
            // shelve gate off and the agent was cleared to build unverified work.
            // An empty file is still the legacy form; a malformed one is an error.
            if (malformed)
            {
                TryDelete(requestFile);
                PostToAgent?.Invoke(agent,
                    "[AgentGrid coordinator] DENIED: your build-request body is not the expected " +
                    "shape, so I cannot tell which CL to verify. The file must be named exactly " +
                    "`build-request` (no extension) and contain: " +
                    "{ \"cl\": <your shelved CL number>, \"note\": \"one line for the human\" }. " +
                    "Shelve the CL, write that, and I will pick it up within a second.");
                return;
            }

            var workDir = AgentWorkDir(agent);

            if (cl is int clNum && workDir != null)
            {
                var shelved = await ShelvedFiles(clNum, workDir);
                if (shelved == null)
                {
                    TryDelete(requestFile);
                    PostToAgent?.Invoke(agent,
                        $"[AgentGrid coordinator] DENIED: build request for CL {clNum} has no shelved files. " +
                        $"Run: p4 shelve -f -c {clNum}  then drop the request again.");
                    return;
                }

                if (!TouchesSeed(shelved))
                {
                    TryDelete(requestFile);
                    PostToAgent?.Invoke(agent,
                        $"[AgentGrid coordinator] NO TOKEN NEEDED for CL {clNum}: none of its shelved files can " +
                        $"invalidate a gate (this project counts {string.Join(", ", SeedPaths)}). Docs, apps, plugs " +
                        "and anything else that leaves the seed alone do not take the build token, on your dev " +
                        "stream OR copying up to main. Submit it now; you are not in the queue and nothing is " +
                        "waiting on you. If you believe this CL does affect the seed, tell Damian rather than " +
                        "re-requesting.");
                    return;
                }
            }

            _queue.Enqueue(new PendingRequest(agent, cl, note));

            if (_currentBuilder == null)
                await GrantNextAsync();
            else
                PostToAgent?.Invoke(agent,
                    $"[AgentGrid coordinator] QUEUED: {_currentBuilder} holds the build token; " +
                    $"you are #{_queue.Count} in line. Do not run gates, or submit them to main, until you get GO. " +
                    "I will notify you here.");
        }
        finally
        {
            _admitting.Remove(agent);
        }
    }

    // Agents are Claude sessions, and they write `build-request.json` about as often
    // as they write `build-request`. A protocol file the coordinator cannot see is
    // an agent that waits forever for a GO that will never come, which is exactly
    // how this was found. Take the canonical name, else a same-stem near miss.
    static string FindProtocolFile(string dir, string name)
    {
        var canonical = Path.Combine(dir, name);
        if (File.Exists(canonical)) return canonical;

        try
        {
            var nearMiss = Directory.GetFiles(dir, name + ".*").FirstOrDefault();
            if (nearMiss != null) return nearMiss;
        }
        catch { }

        return canonical;
    }

    // Accepts the spec spelling and the ones agents actually reach for. An empty
    // body is the legacy form (queued, no Perforce check). Anything non-empty that
    // yields no CL is malformed -- and malformed must never mean "unverified".
    static (int? Cl, string? Note, bool Malformed) ParseRequest(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, null, false);

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            var cl = ReadInt(Find(root, "cl", "changelist", "change"));
            var note = ReadString(Find(root, "note", "description", "desc"));

            return cl is null ? (null, null, true) : (cl, note, false);
        }
        catch
        {
            return (null, null, true);
        }
    }

    // Case-insensitive, and takes the first spelling that hits: agents write "cl",
    // "CL", and "changeList" with equal conviction.
    static JsonElement? Find(JsonElement root, params string[] names)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var prop in root.EnumerateObject())
            foreach (var name in names)
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                    return prop.Value;
        return null;
    }

    static int? ReadInt(JsonElement? el)
    {
        if (el is not JsonElement v) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        // The number arrives quoted as often as not.
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return null;
    }

    static string? ReadString(JsonElement? el) =>
        el is JsonElement v && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    async Task GrantNextAsync()
    {
        if (_granting || _currentBuilder != null || _queue.Count == 0) return;
        _granting = true;
        try
        {
            // The queue entry is a COPY of a file the agent still owns, and the
            // protocol says deleting that file is how a queued request is
            // cancelled. Without this re-check the entry outlives the file: a
            // request withdrawn at 02:58 was granted at 03:17, parking the token
            // on an agent with nothing to build while three lanes waited behind
            // it. Drop it and take the next -- which also covers an agent that
            // died while queued. (Do NOT "fix" this by deleting the file at
            // admission instead: the files are left on disk so a coordinator
            // restart rebuilds real arrival order from their write times.)
            string? dir;
            PendingRequest req;
            while (true)
            {
                if (_queue.Count == 0) return;
                req = _queue.Peek();
                dir = AgentDir(req.Agent);
                if (dir != null && File.Exists(FindProtocolFile(dir, "build-request"))) break;

                _queue.Dequeue();
                PostToAgent?.Invoke(req.Agent,
                    "[AgentGrid coordinator] WITHDRAWN: your build-request file is gone, so I have " +
                    "dropped you from the queue and passed the token on. If you still need it, shelve " +
                    "and drop a new build-request.");
            }

            SetBuilder(req.Agent);

            var workDir = AgentWorkDir(req.Agent);
            long head = await GetMainHeadCl(workDir);
            var message = BuildGrantMessage(req, head);

            try
            {
                var grant = new
                {
                    grantedAt = DateTime.Now,
                    mainHeadCl = head,
                    mergeDownRequired = true,
                    message,
                };
                File.WriteAllText(Path.Combine(dir, "build-grant"),
                    JsonSerializer.Serialize(grant, JsonOpts));
            }
            catch { }

            // OUTSIDE the grant write's try, because the request must go even when
            // that write fails: a surviving request with no grant file beside it is
            // re-admitted by the next coordinator to acquire the lock, which then
            // issues a second GO for a token already granted -- measured 2026-08-28,
            // two GOs for the same CL nineteen seconds apart. Via FindProtocolFile,
            // not the canonical name: a near-miss request file left on disk gets
            // re-admitted the instant the token is released, and the agent
            // re-requests forever.
            TryDelete(FindProtocolFile(dir, "build-request"));

            PostToAgent?.Invoke(req.Agent, message);
        }
        finally
        {
            _granting = false;
        }
    }

    static string BuildGrantMessage(PendingRequest req, long head)
    {
        var clPart = req.Cl is int c ? $" for CL {c}" : "";
        var headPart = head > 0 ? $" Main head is CL {head}." : "";
        return $"[AgentGrid coordinator] GO with MERGE{clPart}: you hold the build token.{headPart} " +
               "MERGE DOWN from main into your stream and resolve FIRST, then re-shelve, THEN run " +
               "gates and submit them to main. The merge-down is not optional and not conditional: the token " +
               "holds main still from the moment you were granted it, not from the moment you started working, " +
               "so the merge is how your source becomes the head the token is protecting. Gate after it, never " +
               "before. When you are done (or you abandon the attempt), create build-complete in your " +
               "coordination dir to release the token.";
    }

    string? AgentWorkDir(string agent)
    {
        var dir = _projects.SelectMany(p => p.Agents)
            .FirstOrDefault(a => a.Name == agent)?.WorkDir;
        return !string.IsNullOrEmpty(dir) && Directory.Exists(dir) ? dir : null;
    }

    // --- Perforce queries (p4 resolves port/user/client from the agent
    // workspace's .p4config; run everything with that working directory) ---

    // The shelved file list, or null when the CL has no shelved files. Returns
    // the raw output rather than a bool because the same call answers both
    // questions we have -- is it shelved, and does it touch the seed.
    static async Task<string?> ShelvedFiles(int cl, string workDir)
    {
        var (code, stdout) = await RunP4($"files @={cl}", workDir);
        return code == 0 && stdout.Contains("//") ? stdout : null;
    }

    bool TouchesSeed(string shelvedFiles)
    {
        var seedPaths = SeedPaths;
        if (seedPaths.Count == 0) return true;

        foreach (var line in shelvedFiles.Split('\n'))
        {
            if (WorkspaceRelative(line) is not string rel) continue;
            foreach (var seed in seedPaths)
            {
                var fragment = seed.Trim();
                if (fragment.Length > 0 &&
                    rel.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    // "//Codex/reek/codex/compiler/X.codex#12 - edit change 9 (unicode+C)"
    // -> "codex/compiler/X.codex".
    //
    // The depot and stream segments MUST come off before matching: every path
    // in the domain begins with them, so a fragment of "codex/" matched against
    // the full path hits "//Codex/" itself and every request classifies as
    // seed-affecting -- the check silently passes everything, which looks
    // exactly like it working.
    static string? WorkspaceRelative(string line)
    {
        var start = line.IndexOf("//", StringComparison.Ordinal);
        if (start < 0) return null;

        var end = line.IndexOf('#', start);
        var path = end < 0 ? line[start..] : line[start..end];

        var parts = path[2..].Split('/');
        return parts.Length <= 2 ? null : string.Join('/', parts.Skip(2));
    }

    // Every project in a domain submits to the same main, so any non-empty
    // declaration answers for all of them.
    List<string> SeedPaths =>
        _projects.Select(p => p.SeedPaths)
            .FirstOrDefault(s => s is { Count: > 0 }) ?? [];

    // "//Codex/main" and "//Codex/main/" both mean "//Codex/main/...". A bare
    // directory path matches no files in p4 (exit 0, empty stdout), which
    // silently disables the head-CL check.
    string MainPathSpec()
    {
        var p = MainPath.Trim();
        if (p.EndsWith("...")) return p;
        return p.EndsWith("/") ? p + "..." : p + "/...";
    }

    // Every project in a domain submits to the same main by definition, so any
    // non-empty one answers for all of them.
    string MainPath =>
        _projects.Select(p => p.P4MainPath)
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) ?? "";

    async Task<long> GetMainHeadCl(string? workDir)
    {
        if (string.IsNullOrWhiteSpace(MainPath) || workDir == null) return 0;
        var (code, stdout) = await RunP4($"changes -m 1 -s submitted {MainPathSpec()}", workDir);
        if (code != 0) return 0;
        return ParseChangeNumber(stdout);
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

    // How long the token has been held. The clock and the holder are set together
    // so they cannot disagree -- a hold with no start time would read as 00:00
    // forever, which is exactly the lie you would act on.
    public TimeSpan? TokenHeldFor =>
        _tokenGrantedAt is DateTime t ? DateTime.Now - t : null;

    void SetBuilder(string? agent)
    {
        _currentBuilder = agent;
        _tokenGrantedAt = agent == null ? null : DateTime.Now;
    }

    // Human-initiated cancel from the UI: dequeue a waiting request or
    // revoke a held token WITHOUT killing the agent's terminal, and tell
    // the agent why. KillAgent uses RemoveAgent directly (no message --
    // the terminal is going away).
    public void CancelAgent(string agentName)
    {
        if (!IsCoordinator) return;

        bool wasBuilder = _currentBuilder == agentName;
        bool wasQueued = _queue.Any(r => r.Agent == agentName);
        if (!wasBuilder && !wasQueued) return;

        RemoveAgent(agentName);

        PostToAgent?.Invoke(agentName, wasBuilder
            ? "[AgentGrid coordinator] REVOKED: the human released your build token. " +
              "Stop the gate dance NOW -- no build, no submit to main. Shelve your work, " +
              "and drop a new build-request when the CL is actually ready."
            : "[AgentGrid coordinator] CANCELLED: the human removed your queued build " +
              "request. Do not run gates, or submit them to main. Drop a new build-request when ready.");
    }

    // Killing a terminal releases whatever the agent held -- but only the
    // coordinating instance owns the mailbox. An observer killing a slot must
    // not delete protocol files out from under the instance that granted them.
    public void RemoveAgent(string agentName)
    {
        if (!IsCoordinator) return;

        if (_currentBuilder == agentName)
            SetBuilder(null);

        var remaining = _queue.Where(r => r.Agent != agentName).ToList();
        _queue.Clear();
        foreach (var r in remaining) _queue.Enqueue(r);

        var dir = AgentDir(agentName);
        if (dir != null && Directory.Exists(dir))
        {
            TryDelete(FindProtocolFile(dir, "build-request"));
            TryDelete(Path.Combine(dir, "build-grant"));
            TryDelete(FindProtocolFile(dir, "build-complete"));
        }

        if (_currentBuilder == null && _queue.Count > 0)
            _ = GrantNextAsync();
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
