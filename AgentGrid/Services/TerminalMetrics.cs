using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace AgentGrid.Services;

// How wide one character cell of terminal text is actually being rendered, in
// physical pixels. The compose box sizes itself off this so its text matches the
// terminal it sits under, including after a Ctrl+MouseWheel zoom.
//
// Windows Terminal will not simply tell us its font size, and two obvious
// routes are dead ends (measured 2026-08-17):
//
//   - TermControl's UIA FontSizeAttribute reads NotSupported. FontNameAttribute
//     works and returns "Cascadia Mono", so the element is there and answering;
//     the size specifically is not exposed.
//   - settings.json carries only the CONFIGURED size, and Ctrl+MouseWheel zoom
//     is never written back to it, so it is the size at launch and nothing more.
//
// What is readable is the bounding rectangle of a text range, and a range of
// exactly one character is exactly one cell: 9 x 19 px as measured. Its size
// moves with the zoom, so it is the signal.
//
// **The WIDTH is the measure to use, not the height.** Cell width is an advance
// width, which scales linearly with em size, so dividing it by the font's
// advance ratio recovers a font size that renders at the same glyph size. Cell
// HEIGHT is a line box: Windows Terminal builds it from DirectWrite ascent,
// descent and line gap, and that came out at 1.237x the em size where WPF's own
// FontFamily.LineSpacing for the same font is 1.162. Sizing off the height
// therefore overshoots by about a fifth and the box text ends up visibly bigger
// than the terminal it is matching.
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

    public static double? CellWidth(IntPtr terminalHwnd)
    {
        foreach (var hwnd in Candidates(terminalHwnd))
        {
            var width = CellWidthOf(hwnd);
            if (width != null) return width;
        }
        return null;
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

    static double? CellWidthOf(IntPtr hwnd)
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

            // Collapse to the start of the visible text and extend by exactly one
            // character. Counting columns across a whole row instead does not work:
            // Windows Terminal trims trailing blanks out of the text it reports, so
            // the longest line undercounts the width unless something happens to
            // reach the right edge.
            var cell = visible[0].Clone();
            cell.MoveEndpointByRange(TextPatternRangeEndpoint.End, cell, TextPatternRangeEndpoint.Start);
            if (cell.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, 1) != 1)
                return null;

            var rects = cell.GetBoundingRectangles();
            if (rects.Length != 1) return null;

            // A degenerate width means the terminal is mid-layout, and a wrong
            // number here resizes the box under the human's hands.
            return rects[0].Width > 1 ? rects[0].Width : null;
        }
        catch { return null; }
    }
}
