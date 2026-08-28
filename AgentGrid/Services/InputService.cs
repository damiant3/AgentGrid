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

    // MainWindow's focus polling reads this and defers a focus change while a
    // send is in flight: a window that gains or loses focus mid-delivery is the
    // reported trigger for a typed line stranding unsubmitted in the input
    // buffer (docs/Bugs-2026-08-28-DeliveryStranding.md).
    public static bool SendInFlight => SendGate.CurrentCount == 0;

    // Wired by MainWindow to the activity log (marshalled to the dispatcher
    // there -- SendText runs on a worker thread). Only strand events are
    // reported, so a line here means a delivery needed pumping.
    public static Action<string>? Log;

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

                VerifySubmitted(terminalHwnd, target, body);
            });
        }
        finally
        {
            SendGate.Release();
        }
    }

    // A typed line can survive its Enter and sit in the input buffer
    // unsubmitted -- observed 2026-08-28 across nine fleet messages whose
    // outbox/sent receipts all said delivered, while the recipients' buffers
    // held the text and their sessions never saw it. The prompt read-back is
    // the only submission proof there is, and re-pressing Enter is the same
    // pump the human was doing by hand. Re-press ONLY when the buffer holds a
    // prefix of what we just sent: anything else there is the human's typing,
    // and submitting that for them is the interleave failure the message hold
    // exists to prevent. An unreadable prompt ends the check -- same rule as
    // the pin, unreadable must not mean retry forever.
    const int SubmitRetries = 3;

    static void VerifySubmitted(IntPtr terminalHwnd, IntPtr target, string body)
    {
        var head = body.TrimStart();

        for (int attempt = 1; attempt <= SubmitRetries; attempt++)
        {
            var prompt = TerminalMetrics.PromptText(terminalHwnd);
            if (string.IsNullOrEmpty(prompt)) return;

            if (!head.StartsWith(prompt, StringComparison.Ordinal))
            {
                Log?.Invoke("prompt holds text that is not this delivery's; leaving it alone");
                return;
            }

            Log?.Invoke($"typed line did not submit; re-pressing Enter ({attempt}/{SubmitRetries})");
            PostMessage(target, WM_CHAR, (IntPtr)'\r', IntPtr.Zero);
            Thread.Sleep(SettleAfterEnterMs);
        }

        if (TerminalMetrics.PromptText(terminalHwnd) is string still &&
            still.Length > 0 && head.StartsWith(still, StringComparison.Ordinal))
            Log?.Invoke($"typed line STILL unsubmitted after {SubmitRetries} extra Enters -- needs a hand");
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
