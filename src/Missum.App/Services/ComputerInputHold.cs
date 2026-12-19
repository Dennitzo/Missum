using System.Runtime.InteropServices;

namespace Missum.App.Services;

/// <summary>
/// Holds back the user's physical mouse and keyboard for the moment one Computer-Use action is applied, so the user can
/// keep working at the PC in parallel: their input cannot move the pointer between "move" and "click" or mix keys into
/// typed text. Low-level hooks swallow only physical (not injected) input and are installed only for the action itself.
/// Releasing keys and buttons always passes, so nothing stays pressed; after <see cref="MaximumHold"/> every input passes
/// again even if an action hangs. Ctrl+Alt+Del is never affected (Windows handles it before any hook).
/// </summary>
internal sealed class ComputerInputHold : IDisposable
{
    internal static readonly TimeSpan MaximumHold = TimeSpan.FromSeconds(15);
    private const int MouseHook = 14, KeyboardHook = 13;
    private const uint MouseInjected = 0x01, MouseLowerIntegrityInjected = 0x02;
    private const uint KeyInjected = 0x10, KeyLowerIntegrityInjected = 0x02, KeyUp = 0x80;
    private const int WmQuit = 0x0012;

    private readonly HookProcedure _mouse, _keyboard;
    private readonly Thread _thread;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly long _until;
    private uint _threadId;
    private int _disposed;

    private ComputerInputHold()
    {
        _until = Environment.TickCount64 + (long)MaximumHold.TotalMilliseconds;
        _mouse = OnMouse;
        _keyboard = OnKeyboard;
        _thread = new Thread(Pump) { IsBackground = true, Name = "Missum computer input hold" };
        _thread.Start();
    }

    /// <summary>Starts holding back physical input; never throws (without hooks the action simply runs unheld).</summary>
    internal static ComputerInputHold Begin()
    {
        var hold = new ComputerInputHold();
        try { hold._ready.Task.Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException) { }
        return hold;
    }

    private void Pump()
    {
        _threadId = GetCurrentThreadId();
        nint mouse = 0, keyboard = 0;
        try
        {
            _ = PeekMessage(out _, 0, 0, 0, 0);
            var module = GetModuleHandle(null);
            mouse = SetWindowsHookEx(MouseHook, _mouse, module, 0);
            keyboard = SetWindowsHookEx(KeyboardHook, _keyboard, module, 0);
            _ready.TrySetResult();
            while (Volatile.Read(ref _disposed) == 0 && GetMessage(out _, 0, 0, 0) > 0) { }
        }
        catch (Exception exception) { _ready.TrySetException(exception); }
        finally
        {
            if (mouse != 0) _ = UnhookWindowsHookEx(mouse);
            if (keyboard != 0) _ = UnhookWindowsHookEx(keyboard);
        }
    }

    private bool Holding => Volatile.Read(ref _disposed) == 0 && Environment.TickCount64 < _until;

    private nint OnMouse(int code, nint message, nint data)
    {
        if (code >= 0 && Holding)
        {
            var flags = (uint)Marshal.ReadInt32(data, 12);
            var physical = (flags & (MouseInjected | MouseLowerIntegrityInjected)) == 0;
            // Button releases pass: a button the user held when the hold began must not stay down.
            var release = message is 0x0202 or 0x0205 or 0x0208 or 0x020C;
            if (physical && !release) return 1;
        }
        return CallNextHookEx(0, code, message, data);
    }

    private nint OnKeyboard(int code, nint message, nint data)
    {
        if (code >= 0 && Holding)
        {
            var flags = (uint)Marshal.ReadInt32(data, 8);
            var physical = (flags & (KeyInjected | KeyLowerIntegrityInjected)) == 0;
            if (physical && (flags & KeyUp) == 0) return 1;
        }
        return CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_threadId != 0) _ = PostThreadMessage(_threadId, WmQuit, 0, 0);
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(2));
    }

    private delegate nint HookProcedure(int code, nint message, nint data);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private struct Message { public nint Window; public uint Id; public nuint WParam; public nint LParam; public uint Time; public Point Point; public uint Private; }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int id, HookProcedure procedure, nint module, uint thread);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, nint window, uint min, uint max);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PeekMessage(out Message message, nint window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostThreadMessage(uint threadId, uint message, nuint wParam, nint lParam);
}
