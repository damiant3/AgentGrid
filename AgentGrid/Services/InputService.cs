using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace AgentGrid.Services;

static class InputService
{
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hWnd, char[] lpClassName, int nMaxCount);

    delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

    const uint WM_CHAR = 0x0102;
    const uint WM_KEYDOWN = 0x0100;
    const uint WM_KEYUP = 0x0101;
    const int VK_RETURN = 0x0D;

    public static async Task SendText(IntPtr terminalHwnd, IntPtr parentHwnd, string text)
    {
        await Task.Run(() =>
        {
            // Find the deepest child window — WT's actual input surface
            var target = FindInputTarget(terminalHwnd);

            foreach (char c in text)
            {
                PostMessage(target, WM_CHAR, (IntPtr)c, IntPtr.Zero);
                Thread.Sleep(1);
            }

            Thread.Sleep(10);

            // Enter key
            PostMessage(target, WM_KEYDOWN, (IntPtr)VK_RETURN, IntPtr.Zero);
            PostMessage(target, WM_CHAR, (IntPtr)'\r', IntPtr.Zero);
            PostMessage(target, WM_KEYUP, (IntPtr)VK_RETURN, IntPtr.Zero);
        });
    }

    static IntPtr FindInputTarget(IntPtr parent)
    {
        // Walk the child window tree to find the deepest child.
        // WT has nested child windows; the input target is usually
        // the innermost one. Try all children and pick the best match.
        var children = new List<IntPtr>();
        EnumChildWindows(parent, (hwnd, _) =>
        {
            children.Add(hwnd);
            return true;
        }, IntPtr.Zero);

        if (children.Count == 0)
            return parent;

        // Prefer the last (deepest) child, or one with a known WT class name
        foreach (var child in children)
        {
            var cls = GetWindowClass(child);
            if (cls.Contains("TermControl", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("CASCADIA", StringComparison.OrdinalIgnoreCase))
                return child;
        }

        // Otherwise try the last child (usually deepest in z-order)
        return children[^1];
    }

    static string GetWindowClass(IntPtr hwnd)
    {
        var buf = new char[256];
        int len = GetClassName(hwnd, buf, buf.Length);
        return len > 0 ? new string(buf, 0, len) : "";
    }

    public static void FocusTerminal(IntPtr terminalHwnd, IntPtr parentHwnd)
    {
        uint myThread = GetCurrentThreadId();
        uint termThread = GetWindowThreadProcessId(terminalHwnd, out _);

        bool attached = false;
        if (myThread != termThread)
            attached = AttachThreadInput(myThread, termThread, true);

        try
        {
            SetFocus(terminalHwnd);
        }
        finally
        {
            if (attached)
                AttachThreadInput(myThread, termThread, false);
        }
    }
}
