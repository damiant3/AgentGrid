using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace AgentGrid.Services;

// Whether the human has text sitting unsent in an agent's Claude Code prompt.
// A coordinator message typed into a terminal mid-sentence interleaves with what
// is already in the buffer and neither half is recoverable, so this is the signal
// that says hold it.
//
// Windows Terminal will not tell us anything about its state directly, but the
// text it is RENDERING is readable through UIA's TextPattern, and Claude Code's
// input box is unmistakable in it (measured against the live fleet 2026-08-21):
//
//     ─────────────────────────────────────────
//     ❯ go ahead with the prose sweep
//     ─────────────────────────────────────────
//       ⏵⏵ bypass permissions on (shift+tab to cycle)
//
// Empty, the same line is a bare "❯". Anything after the marker is the human
// mid-sentence. An agent working a tool call renders no box at all, which reads
// as not pinned -- and must, because a message held forever is worse than one
// typed a beat early.
//
// UIA does NOT descend from the hosting window into the XAML island: asking the
// CASCADIA_HOSTING_WINDOW_CLASS handle for a TextPattern in its subtree finds
// nothing. The island is a separate UIA fragment rooted at a child HWND, so the
// child windows have to be walked and probed individually.
//
// The first query into a terminal costs ~45 ms and later ones a few ms, so this
// must never be called on the UI thread.
static class TerminalMetrics
{
    [DllImport("user32.dll")]
    static extern bool EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr lParam);

    delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

    // Claude Code's prompt marker. The plain ">" is honoured too, because it is
    // what the box degrades to in a terminal that cannot render the glyph.
    static readonly char[] PromptMarkers = ['❯', '>'];

    // Null when the terminal's text cannot be read at all. Callers deliver on
    // null: an unreadable prompt is not evidence of a human typing into it.
    public static bool? PendingInput(IntPtr terminalHwnd)
    {
        var text = PromptText(terminalHwnd);
        return text == null ? null : text.Length > 0;
    }

    // What the live prompt is holding: null when unreadable, "" for a bare
    // marker. The text is what lets a sender tell ITS stranded line from the
    // human's typing, which the bool above cannot.
    public static string? PromptText(IntPtr terminalHwnd)
    {
        foreach (var hwnd in Candidates(terminalHwnd))
        {
            var lines = VisibleLines(hwnd);
            if (lines == null) continue;
            return PromptLineText(lines);
        }
        return null;
    }

    // Scanned from the BOTTOM. Long input wraps across several lines and only the
    // first of them carries the marker, so the last marker line in the buffer is
    // the live prompt; anything above it is scrollback the human already sent.
    //
    // Bounded, and that bound is load-bearing: an agent working a tool call
    // renders no input box, and an unbounded scan would walk up into scrollback
    // and read a quoted "> " out of some tool's output as a pinned prompt. The
    // box sits within the last few lines of the buffer (its lower rule and the
    // shortcut hint follow it) or it is not on screen at all.
    const int PromptSearchLines = 8;

    static string PromptLineText(List<string> lines)
    {
        int examined = 0;
        for (int i = lines.Count - 1; i >= 0 && examined < PromptSearchLines; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            examined++;
            if (Array.IndexOf(PromptMarkers, line[0]) < 0) continue;
            return line[1..].Trim();
        }
        return "";
    }

    static List<string>? VisibleLines(IntPtr hwnd)
    {
        try
        {
            var element = AutomationElement.FromHandle(hwnd);
            if (element == null) return null;

            var term = element.FindFirst(TreeScope.Subtree,
                new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl"));
            if (term == null) return null;

            if (term.GetCurrentPattern(TextPattern.Pattern) is not TextPattern text) return null;

            var visible = text.GetVisibleRanges();
            if (visible.Length == 0) return null;

            var lines = new List<string>();
            foreach (var range in visible)
                lines.AddRange(range.GetText(-1).Replace("\r\n", "\n").Split('\n'));
            return lines;
        }
        catch { return null; }
    }

    static List<IntPtr> Candidates(IntPtr terminalHwnd)
    {
        var all = new List<IntPtr> { terminalHwnd };
        try
        {
            EnumChildWindows(terminalHwnd, (hwnd, _) =>
            {
                all.Add(hwnd);
                return true;
            }, IntPtr.Zero);
        }
        catch { }
        return all;
    }
}
