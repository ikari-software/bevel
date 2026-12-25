using System.Runtime.InteropServices;

namespace Bevel.Taskbar;

internal enum StartKey { Start, Taskbar }

/// <summary>Decides what a key press means for the shell. Pure, so the rules can be tested without a
/// keyboard hook.</summary>
internal sealed class StartKeyFilter
{
    internal const int Escape = 0x1B, T = 0x54, LeftWin = 0x5B, RightWin = 0x5C;

    [Flags]
    internal enum Mods { None = 0, Ctrl = 1, Shift = 2, Alt = 4, Win = 8 }

    /// <param name="Swallow">Keep the key from Windows and from the focused app.</param>
    /// <param name="Mask">Show Windows another key first, so that letting go of Win doesn't open its own Start menu.</param>
    internal readonly record struct Verdict(bool Swallow, bool Mask = false, StartKey? Action = null);

    private int _swallowed;
    private bool _winAlone;

    /// <param name="held">Modifiers held BEFORE this event.</param>
    /// <param name="ownsWinKey">Bevel replaces Explorer's taskbar. Beside a visible Windows taskbar, the
    /// Win key stays with the Start button that Windows shows.</param>
    internal Verdict OnKey(int key, bool down, Mods held, bool ownsWinKey)
    {
        if (key is LeftWin or RightWin)
        {
            if (down)
            {
                if ((held & Mods.Win) == 0) _winAlone = ownsWinKey && held == Mods.None;   // else auto-repeat
                return default;
            }
            bool alone = _winAlone;
            _winAlone = false;
            return alone ? new(true, true, StartKey.Start) : default;
        }

        if (!down)
        {
            if (key != _swallowed) return default;
            _swallowed = 0;
            return new(true);
        }

        _winAlone = false;   // Win+something is a shortcut, not a tap
        StartKey? action = key switch
        {
            Escape when held == Mods.Ctrl => StartKey.Start,   // Ctrl+Shift+Esc is Task Manager
            T when held == Mods.Win && ownsWinKey => StartKey.Taskbar,
            _ => null,
        };
        if (action is null) return default;
        bool repeat = _swallowed == key;
        _swallowed = key;
        return repeat ? new(true) : new(true, true, action);
    }
}

/// <summary>
/// Ctrl+Esc, Win and Win+T from any app. Windows reserves these, so RegisterHotKey refuses them and a
/// low-level keyboard hook is the only way. It looks at those keys alone and stores nothing. Windows
/// doesn't show it keys typed into a window that runs as administrator, unless Bevel does too.
/// </summary>
internal sealed class WindowsStartKeys : IDisposable
{
    private readonly StartKeyFilter _filter = new();
    private readonly Func<bool> _ownsWinKey;
    private readonly Action<StartKey> _pressed;
    private readonly HookProc _proc;   // rooted: the hook calls it for as long as it lives
    private uint _threadId;
    private volatile bool _disposed;

    /// <param name="pressed">Called on the hook's thread. It must return at once: every key press in the
    /// session waits for it.</param>
    public WindowsStartKeys(Func<bool> ownsWinKey, Action<StartKey> pressed)
    {
        _ownsWinKey = ownsWinKey;
        _pressed = pressed;
        _proc = OnKey;
        new Thread(Pump) { IsBackground = true, Name = "Bevel.StartKeys", Priority = ThreadPriority.AboveNormal }.Start();
    }

    private void Pump()
    {
        _threadId = GetCurrentThreadId();
        var hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (hook == IntPtr.Zero)
        {
            TaskbarLog.Debug($"STARTKEYS hook failed: {Marshal.GetLastWin32Error()}");
            return;
        }
        try { while (!_disposed && GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { } }
        finally { UnhookWindowsHookEx(hook); }
    }

    private IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        if (code == 0)
        {
            var e = Marshal.PtrToStructure<KeyEvent>(data);
            if (e.Extra != Marker)
            {
                var verdict = _filter.OnKey((int)e.Key, (e.Flags & LLKHF_UP) == 0, Held(), _ownsWinKey());
                if (verdict.Mask)
                    Send(e.Key is StartKeyFilter.LeftWin or StartKeyFilter.RightWin ? (ushort)e.Key : null);
                if (verdict.Action is { } action) _pressed(action);
                if (verdict.Swallow) return 1;
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, message, data);
    }

    private static StartKeyFilter.Mods Held()
    {
        static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;
        var held = StartKeyFilter.Mods.None;
        if (Down(0x11)) held |= StartKeyFilter.Mods.Ctrl;
        if (Down(0x10)) held |= StartKeyFilter.Mods.Shift;
        if (Down(0x12)) held |= StartKeyFilter.Mods.Alt;
        if (Down(StartKeyFilter.LeftWin) || Down(StartKeyFilter.RightWin)) held |= StartKeyFilter.Mods.Win;
        return held;
    }

    /// <summary>Presses an unassigned key, then lets go of <paramref name="release"/>, whose real release
    /// was swallowed so that it could come after.</summary>
    private static void Send(ushort? release)
    {
        const ushort unassigned = 0xE8;
        var keys = new List<INPUT> { Key(unassigned, false), Key(unassigned, true) };
        if (release is { } key) keys.Add(Key(key, true));
        SendInput((uint)keys.Count, keys.ToArray(), Marshal.SizeOf<INPUT>());

        static INPUT Key(ushort vk, bool up) => new()
        {
            Type = 1,
            Vk = vk,
            Flags = (up ? 2u : 0) | (vk is StartKeyFilter.LeftWin or StartKeyFilter.RightWin ? 1u : 0),   // extended key
            Extra = Marker,
        };
    }

    public void Dispose()
    {
        _disposed = true;
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }

    private static readonly UIntPtr Marker = new(0x42455645);   // our own input, not to be filtered again
    private const int WH_KEYBOARD_LL = 13;
    private const uint LLKHF_UP = 0x80, WM_QUIT = 0x0012;

    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyEvent { public uint Key, Scan, Flags, Time; public UIntPtr Extra; }

    // The keyboard arm of INPUT's union on 64-bit Windows, padded to the size of its largest arm.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal struct INPUT
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Vk;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint Flags;
        [FieldOffset(16)] public uint Time;
        [FieldOffset(24)] public UIntPtr Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time; public int X, Y; }

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
}
