using System.Runtime.InteropServices;
using System.Text;

namespace Zuul;

// Says the title of each window that takes the focus. Runs on the UI thread, whose message loop delivers it.
internal sealed class ForegroundWatcher : IDisposable
{
    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;

    // Held so the GC can't collect the callback while Windows still calls it.
    private readonly WinEventProc _proc;
    private readonly IntPtr _hook;

    private ForegroundWatcher(Action<string> changed)
    {
        _proc = (_, _, window, _, _, _, _) => changed(Title(window));
        _hook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, _proc, 0, 0, WinEventOutOfContext);
    }

    public static ForegroundWatcher? Start(Action<string> changed) =>
        OperatingSystem.IsWindows() ? new ForegroundWatcher(changed) : null;

    private static string Title(IntPtr window)
    {
        var title = new StringBuilder(512);
        GetWindowText(window, title, title.Capacity);
        return title.ToString();
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
    }

    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc callback, uint process, uint thread, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int maxCount);
}
