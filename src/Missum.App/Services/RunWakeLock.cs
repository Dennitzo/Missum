using System.Runtime.InteropServices;

namespace Missum.App.Services;

/// <summary>
/// Keeps the display and the system awake while an AI run streams. A display
/// power-down during a long GPU phase (context compaction, large prefill) has
/// crashed the NVIDIA driver; with an active run Windows neither turns off the
/// screen nor sleeps. The request ends with the last run, or when no update
/// arrived for <see cref="StaleAfter"/> (a run whose end was never seen).
/// </summary>
internal sealed class RunWakeLock : IDisposable
{
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(3);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, DateTimeOffset> _runs = [];
    private readonly Action<bool> _apply;
    private readonly Func<DateTimeOffset> _now;
    private bool _held;

    public RunWakeLock() : this(WindowsPowerRequest.Apply, () => DateTimeOffset.UtcNow) { }

    internal RunWakeLock(Action<bool> apply, Func<DateTimeOffset> now)
    {
        _apply = apply;
        _now = now;
    }

    internal bool IsHeld { get { lock (_gate) return _held; } }

    public void Observe(MissumAiAssistantUpdate update)
    {
        if (update.Message.Role != Missum.Core.Models.ChatRole.Assistant) return;
        lock (_gate)
        {
            var now = _now();
            if (update.Kind is MissumAiAssistantUpdateKind.Completed or MissumAiAssistantUpdateKind.Cancelled
                or MissumAiAssistantUpdateKind.Failed)
                _runs.Remove(update.Message.Id);
            else
                _runs[update.Message.Id] = now;
            foreach (var stale in _runs.Where(run => now - run.Value > StaleAfter).Select(run => run.Key).ToArray())
                _runs.Remove(stale);
            Set(_runs.Count > 0);
        }
    }

    private void Set(bool hold)
    {
        if (hold == _held) return;
        try { _apply(hold); _held = hold; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { /* keep-awake is best effort */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _runs.Clear();
            Set(false);
        }
    }
}

internal static partial class WindowsPowerRequest
{
    private const uint ContextVersion = 0, SimpleString = 0x1;
    private const int DisplayRequired = 0, SystemRequired = 1;
    private static readonly object Gate = new();
    private static nint _request, _reason;

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public nint SimpleReasonString;
        public nint Padding;
    }

    public static void Apply(bool hold)
    {
        lock (Gate)
        {
            if (_request == 0)
            {
                _reason = Marshal.StringToHGlobalUni("Missum: AI-Lauf aktiv");
                var context = new ReasonContext { Version = ContextVersion, Flags = SimpleString, SimpleReasonString = _reason };
                var handle = PowerCreateRequest(ref context);
                if (handle is 0 or -1) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                _request = handle;
            }
            if (hold)
            {
                PowerSetRequest(_request, DisplayRequired);
                PowerSetRequest(_request, SystemRequired);
            }
            else
            {
                PowerClearRequest(_request, DisplayRequired);
                PowerClearRequest(_request, SystemRequired);
            }
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint PowerCreateRequest(ref ReasonContext context);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerSetRequest(nint request, int type);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerClearRequest(nint request, int type);
}
