using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace FastShot;

/// <summary>Sees Print Screen before other programs do. RegisterHotKey alone misses it when another program owns the key or
/// when the one in front (a game, a remote desktop, a virtual machine) takes the keyboard for itself. A press that is used here
/// goes no further, so the registered shortcut does not fire as well; that one still covers programs that run as administrator,
/// whose keys Windows hides from hooks.
///
/// The hook has a thread of its own: Windows waits for it on every key press, and FastShot's UI thread can be busy.</summary>
public sealed class PrintScreenHook
{
    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    delegate void WinEventProc(IntPtr hook, uint @event, IntPtr hwnd, int objectId, int childId, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public uint VirtualKey, ScanCode, Flags, Time; public UIntPtr Extra; }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, WinEventProc proc, uint process, uint thread, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? name);

    const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
    const uint EVENT_SYSTEM_FOREGROUND = 3;

    readonly Dispatcher target;
    // Windows calls these for as long as the hooks exist; the fields keep them alive.
    readonly HookProc keyProc;
    WinEventProc? foregroundProc;
    volatile Dictionary<KeyCombo, Action> bindings = [];
    Dispatcher? thread;
    IntPtr hook;
    bool held, used;
    long lastPress;

    public PrintScreenHook(Dispatcher target)
    {
        this.target = target;
        keyProc = OnKey;
    }

    /// <summary>Print Screen, alone or with modifiers: the only key worth watching this way.</summary>
    public static bool Covers(KeyCombo combo) => combo.VirtualKey == KeyCombo.VK_SNAPSHOT;

    /// <summary>Watches for these shortcuts instead of the previous ones; none removes the hook. False when Windows refused it.</summary>
    public bool Watch(Dictionary<KeyCombo, Action> combos)
    {
        bindings = combos;
        if (thread is null)
        {
            if (combos.Count == 0) return true;
            Start();
        }
        return thread!.Invoke(() =>
        {
            if (bindings.Count == 0) Remove();
            else if (hook == IntPtr.Zero) Install();
            return bindings.Count == 0 || hook != IntPtr.Zero;
        });
    }

    void Start()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        new Thread(() =>
        {
            // The newest hook is asked first. A program that comes to the front may add its own then or a moment later, and
            // Windows silently drops hooks that once answered late, so FastShot's is renewed both times.
            var again = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            again.Tick += (_, _) => { again.Stop(); Install(); };
            foregroundProc = (_, _, _, _, _, _, _) => { Install(); again.Stop(); again.Start(); };
            SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, foregroundProc, 0, 0, 0);
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "FastShot Print Screen", Priority = ThreadPriority.AboveNormal }.Start();
        thread = ready.Task.GetAwaiter().GetResult();
    }

    void Install()
    {
        if (bindings.Count == 0) return;
        var added = SetWindowsHookEx(WH_KEYBOARD_LL, keyProc, GetModuleHandle(null), 0);
        if (added == IntPtr.Zero) return;
        Remove();
        hook = added;
    }

    void Remove()
    {
        if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
    }

    IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code == 0 && Marshal.ReadInt32(lParam) == KeyCombo.VK_SNAPSHOT)
        {
            var down = wParam.ToInt32() is WM_KEYDOWN or WM_SYSKEYDOWN;
            if (Press(down, Modifiers(), Environment.TickCount64) is { } action) target.BeginInvoke(action);
            if (used) { if (!down) used = false; return new IntPtr(1); }
        }
        return CallNextHookEx(hook, code, wParam, lParam);
    }

    /// <summary>The action for this key event. Repeats of a held key do nothing, and the release goes the same way as the press.</summary>
    internal Action? Press(bool down, uint modifiers, long time)
    {
        if (!down) { held = false; return null; }
        // Repeats follow each other closely; after a gap the release was lost (another program kept it).
        var repeat = held && time - lastPress < 1000;
        held = true;
        lastPress = time;
        if (repeat) return null;
        used = bindings.TryGetValue(new KeyCombo(KeyCombo.VK_SNAPSHOT, modifiers), out var action);
        return action;
    }

    static uint Modifiers()
    {
        static bool Down(int key) => (Native.GetAsyncKeyState(key) & 0x8000) != 0;
        return (Down(0x11) ? Native.MOD_CONTROL : 0) | (Down(0x10) ? Native.MOD_SHIFT : 0) | (Down(0x12) ? Native.MOD_ALT : 0)
               | (Down(0x5B) || Down(0x5C) ? Native.MOD_WIN : 0);
    }
}
