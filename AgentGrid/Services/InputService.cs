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

    // Thread.Sleep(1) does not sleep a millisecond: it returns on the next
    // scheduler tick, 15.6 ms by default and 1 ms only while some other process
    // happens to have raised the global timer resolution. One sleep per
    // character therefore cost a 400-character coordinator message about six
    // seconds, and made it intermittently fast for no visible reason.
    const int ChunkChars = 128;

    // The Enter must fall OUTSIDE the receiver's paste window. Claude Code's
    // input treats characters arriving in one burst as a paste, and a newline
    // inside a paste is inserted into the buffer instead of submitting the
    // line -- the message renders in full and just sits there. Per-character
    // sleeps used to hide this by making a burst impossible; chunking made it
    // reachable. Longer than any coalescing window, short enough to be unseen.
    const int SettleBeforeEnterMs = 150;
    const int SettleAfterEnterMs = 250;

    // Callers are fire-and-forget (`_ = SendText(...)`) and the coordinator
    // routes every message it finds in one poll tick, so two sends were
    // regularly in flight at once. Concurrent WM_CHAR posts interleave
    // character by character in the receiving terminal, and the settle before
    // Enter widens the window rather than closing it. One send at a time,
    // globally: a send costs a few hundred ms and nothing needs two.
    static readonly SemaphoreSlim SendGate = new(1, 1);

    public static async Task SendText(IntPtr terminalHwnd, IntPtr parentHwnd, string text)
    {
        await SendGate.WaitAsync();
        try
        {
            // A carriage return posted as WM_CHAR IS Enter to Windows Terminal, so
            // a multi-line body submits at its first line break and sends the rest
            // as separate prompts. A WPF TextBox hands back "\r\n" for every
            // newline, which makes that the normal case for anything a human
            // composes here. LF alone is not a submit: arriving inside the burst it
            // lands in the buffer as a line break, which is what was wanted.
            var body = text.Replace("\r\n", "\n").Replace('\r', '\n');

            await Task.Run(() =>
            {
                var target = FindInputTarget(terminalHwnd);

                for (int i = 0; i < body.Length; i++)
                {
                    PostMessage(target, WM_CHAR, (IntPtr)body[i], IntPtr.Zero);
                    if ((i + 1) % ChunkChars == 0)
                        Thread.Sleep(1);
                }

                Thread.Sleep(SettleBeforeEnterMs);

                // Exactly one Enter. WT's XAML input site treats WM_KEYDOWN, WM_CHAR,
                // and WM_KEYUP each as a separate Enter, so sending all three submits
                // the line three times -- invisible for prose (the extra Enters hit an
                // empty prompt) but it fires a slash command like /init three times.
                PostMessage(target, WM_CHAR, (IntPtr)'\r', IntPtr.Zero);

                // Held before the next send starts, for the same reason the
                // Enter waits: a burst arriving while the receiver is still
                // submitting the previous line is read as part of it.
                Thread.Sleep(SettleAfterEnterMs);
            });
        }
        finally
        {
            SendGate.Release();
        }
    }

    // Windows Terminal nests its input surface several windows deep; the
    // XAML island's class name is the only reliable tell, and the deepest
    // child is the fallback when it is absent.
    static IntPtr FindInputTarget(IntPtr parent)
    {
        var children = new List<IntPtr>();
        EnumChildWindows(parent, (hwnd, _) =>
        {
            children.Add(hwnd);
            return true;
        }, IntPtr.Zero);

        if (children.Count == 0)
            return parent;

        foreach (var child in children)
        {
            var cls = GetWindowClass(child);
            if (cls.Contains("TermControl", StringComparison.OrdinalIgnoreCase) ||
                cls.Contains("CASCADIA", StringComparison.OrdinalIgnoreCase))
                return child;
        }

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
