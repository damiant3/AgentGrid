using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AgentGrid.Services;

// How full each agent's context window is, read from the horse's mouth.
//
// Claude Code keeps a live JSONL transcript per workspace under
// %USERPROFILE%\.claude\projects\<mangled-workdir>\<session>.jsonl, and every
// assistant record carries the usage of the request that produced it. The sum
// of its three input fields IS the context the agent was carrying on that turn,
// so there is nothing to estimate: no heuristic, no /context round trip, and no
// cooperation needed from the agent.
//
// The cost is a dependency on a file layout Claude Code does not document. If a
// future CLI release moves or renames it, every lookup here misses and the
// header simply shows nothing -- the failure is blank, never wrong.
static class ContextService
{
    // Enough to contain the last few records. A single record can be large (a
    // tool result runs to tens of KB), but the tail always holds the last
    // assistant turn, which is the only one we want.
    const int TailBytes = 256 * 1024;

    // Re-read only when the transcript has actually been written to. Without
    // this, five agents x 3 MB transcripts on a 1 s timer is 15 MB/s of pointless
    // IO on the UI thread.
    record Cached(string Path, DateTime Written, long Tokens);
    static readonly Dictionary<string, Cached> Cache = [];

    static readonly string ProjectsRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");

    // Percent of the model's context window in use, and when Claude Code last
    // wrote to the transcript. Both come off the same directory listing, so ask
    // once per agent per tick and use the answer for the header AND the fleet
    // rollup; two callers each doing their own listing meant two a second per
    // agent for one stat. Either half is null when there is no readable
    // transcript (never launched, or a layout we no longer recognize).
    public static (int? Percent, DateTime? LastActivityUtc) Observe(string workDir, string model)
    {
        var newest = NewestTranscript(workDir);
        if (newest == null) return (null, null);

        var tokens = TokensUsed(workDir, newest);
        var percent = tokens is long t ? (int)(100 * t / WindowFor(model)) : (int?)null;
        return (percent, newest.LastWriteTimeUtc);
    }

    // Every current Claude model has a 1M context window except Haiku, which has
    // 200K. NOT keyed off the "[1m]" suffix: `claude-fable-5` carries no suffix
    // and is 1M, and reading the suffix put red -- 532K tokens deep -- at 266%.
    static long WindowFor(string model) =>
        model.Contains("haiku", StringComparison.OrdinalIgnoreCase) ? 200_000 : 1_000_000;

    static FileInfo? NewestTranscript(string workDir)
    {
        var dir = TranscriptDir(workDir);
        if (dir == null || !Directory.Exists(dir)) return null;

        try
        {
            return new DirectoryInfo(dir).GetFiles("*.jsonl")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    static long? TokensUsed(string workDir, FileInfo newest)
    {
        if (Cache.TryGetValue(workDir, out var hit) &&
            hit.Path == newest.FullName && hit.Written == newest.LastWriteTimeUtc)
            return hit.Tokens;

        var tokens = ReadLastUsage(newest.FullName);
        if (tokens is not long t) return null;

        Cache[workDir] = new Cached(newest.FullName, newest.LastWriteTimeUtc, t);
        return t;
    }

    // D:\Projects\NewRepository-blu -> D--Projects-NewRepository-blu
    static string? TranscriptDir(string workDir)
    {
        if (string.IsNullOrWhiteSpace(workDir)) return null;
        var name = Path.TrimEndingDirectorySeparator(workDir.Trim())
            .Replace(':', '-').Replace('\\', '-').Replace('/', '-');
        return Path.Combine(ProjectsRoot, name);
    }

    static long? ReadLastUsage(string path)
    {
        try
        {
            // FileShare.ReadWrite: Claude Code holds this file open for writing,
            // and an exclusive open would fail on every live agent -- which is
            // every agent whose number we actually want.
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int span = (int)Math.Min(TailBytes, fs.Length);
            if (span == 0) return null;

            fs.Seek(-span, SeekOrigin.End);
            var buf = new byte[span];
            fs.ReadExactly(buf);

            var lines = Encoding.UTF8.GetString(buf).Split('\n');

            // Unless we happened to start at byte 0, the first line is the tail
            // of a record whose beginning we did not read.
            int first = span == fs.Length ? 0 : 1;

            for (int i = lines.Length - 1; i >= first; i--)
            {
                var tokens = UsageIn(lines[i]);
                if (tokens is long t) return t;
            }
        }
        catch { }

        return null;
    }

    // The three input fields together are what the request actually carried.
    // output_tokens is excluded: it is not context until the next turn folds it
    // in, and that turn reports it in cache_read.
    static long? UsageIn(string line)
    {
        if (line.Length == 0 || !line.Contains("\"usage\"")) return null;

        try
        {
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("message", out var message)) return null;
            if (!message.TryGetProperty("usage", out var usage)) return null;

            return Field(usage, "input_tokens")
                 + Field(usage, "cache_creation_input_tokens")
                 + Field(usage, "cache_read_input_tokens");
        }
        catch { return null; }
    }

    static long Field(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt64() : 0;
}
