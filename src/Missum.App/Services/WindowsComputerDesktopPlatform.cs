using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Missum.App.Services;

/// <summary>
/// Win32 Computer-Use platform. Screenshots and input use physical virtual-desktop coordinates.
/// Observations carry a Set-of-Mark: numbered UI Automation targets drawn on the image plus a
/// compact element list, so the model can act on an element index instead of guessing pixels.
/// The desktop is controlled directly; the only refusal is input into Missum's own windows.
/// </summary>
internal sealed class WindowsComputerDesktopPlatform(DesktopScreenshotService screenshots) : IComputerDesktopPlatform
{
    private const int MaxImageBytes = 7 * 1024 * 1024;
    private const int MaxCapturePixels = 60_000_000;
    // Local vision models read a 1920 px image quickly and precisely; marks keep small controls addressable.
    private const int MaxImageSide = 1920;
    private static readonly TimeSpan AutomationBudget = TimeSpan.FromSeconds(4);
    private static readonly JsonSerializerOptions ElementJson = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public Task<ComputerFrame> CaptureAsync(CancellationToken cancellationToken) => CaptureAsync(false, cancellationToken);

    public Task<ComputerFrame> CaptureWindowAsync(CancellationToken cancellationToken) => CaptureAsync(true, cancellationToken);

    /// <summary>The process of the window a window capture would show now (the same choice as CaptureAsync).</summary>
    public int? SubjectProcessId()
    {
        var targets = screenshots.ListTargets();
        var foreground = CurrentForeground(targets);
        var subject = RememberedAgentWindow(targets)
            ?? (foreground is { } front && front.ProcessId != Environment.ProcessId ? front : NextWindowBelowMissum(targets));
        return subject?.ProcessId;
    }

    private async Task<ComputerFrame> CaptureAsync(bool focusedWindow, CancellationToken cancellationToken)
    {
        EnsureInteractiveDesktop();
        var targets = screenshots.ListTargets();
        var desktop = targets.SingleOrDefault(t => t.Kind == DesktopCaptureTargetKind.VirtualDesktop)
            ?? throw new InvalidOperationException("Der interaktive Desktop ist nicht verfügbar.");
        if ((long)desktop.Width * desktop.Height > MaxCapturePixels)
            throw new InvalidOperationException("Die Desktopfläche ist für eine Aufnahme zu groß.");
        var foreground = CurrentForeground(targets);
        // When Missum itself is in front (the user just sent the prompt), the subject is the
        // window right behind it; Missum is never the target of Computer-Use.
        // A window capture follows the window the agent last worked in, even when the user has clicked elsewhere
        // since; otherwise the window in front (or the one right behind Missum).
        var subject = (focusedWindow ? RememberedAgentWindow(targets) : null)
            ?? (foreground is { } front && front.ProcessId != Environment.ProcessId ? front : NextWindowBelowMissum(targets));
        if (focusedWindow && subject is not null && (foreground is null || foreground.Id != subject.Id))
        {
            // A window capture shows only the program it acts on, so that program has to be in front: otherwise
            // Missum or another window would cover the cropped region and keys would go elsewhere.
            BringToFront(ParseHandle(subject.Id));
            targets = screenshots.ListTargets();
            foreground = CurrentForeground(targets);
            if (foreground is { } refreshed && refreshed.ProcessId != Environment.ProcessId && refreshed.Id == subject.Id) subject = refreshed;
        }
        var pixels = DesktopScreenshotService.CaptureVideoFrame(desktop, desktop.Width, desktop.Height);
        cancellationToken.ThrowIfCancellationRequested();
        var region = focusedWindow && subject is not null
            ? VisibleWindowRegion(desktop.X, desktop.Y, desktop.Width, desktop.Height, subject)
            : new ComputerImageRegion(desktop.X, desktop.Y, desktop.Width, desktop.Height);
        var source = region.Width == desktop.Width && region.Height == desktop.Height
            ? pixels : Crop(pixels, desktop.Width, desktop.Height, region.X - desktop.X, region.Y - desktop.Y, region.Width, region.Height);

        // Set-of-Mark: actionable controls of the subject window, its popups (menus, Slate
        // dropdowns) and, on the full desktop, the taskbar.
        var windows = new List<(nint, ComputerUiSource)>();
        if (subject is not null)
        {
            foreach (var popup in PopupWindows(subject)) windows.Add((popup, ComputerUiSource.Popup));
            windows.Add((ParseHandle(subject.Id), ComputerUiSource.Window));
        }
        if (!focusedWindow && FindWindow("Shell_TrayWnd", null) is var taskbar and not 0) windows.Add((taskbar, ComputerUiSource.Taskbar));
        var candidates = await ComputerUiAutomation.CollectAsync(windows, AutomationBudget, cancellationToken).ConfigureAwait(false);

        var scale = Math.Min(1d, (double)MaxImageSide / Math.Max(region.Width, region.Height));
        byte[] png;
        IReadOnlyList<ComputerUiTarget> marks;
        int width, height;
        bool grid;
        do
        {
            width = Math.Max(1, (int)Math.Floor(region.Width * scale));
            height = Math.Max(1, (int)Math.Floor(region.Height * scale));
            var image = ComputerMarks.Resample(source, region.Width, region.Height, width, height);
            marks = ComputerUiAutomation.SelectTargets(candidates, region, width, height, IsMissumPoint);
            // Programs without accessible controls (Unreal viewport, games, canvas apps) get a coordinate grid.
            grid = subject is not null && marks.Count(mark => mark.Candidate.Source != ComputerUiSource.Taskbar) < 5;
            if (grid) ComputerMarks.DrawGrid(image, width, height);
            ComputerMarks.Draw(image, width, height, marks.Select(mark => new ComputerMark(mark.Index, mark.ImageX, mark.ImageY, mark.ImageWidth, mark.ImageHeight)));
            png = await DesktopScreenshotService.EncodePngAsync(image, width, height, cancellationToken).ConfigureAwait(false);
            scale *= 0.85;
            if (scale < 0.05 && png.Length > MaxImageBytes)
                throw new InvalidOperationException("Der Desktop kann nicht innerhalb des Bildlimits aufgenommen werden.");
        } while (png.Length > MaxImageBytes);

        var windowList = targets.Where(t => t.Kind == DesktopCaptureTargetKind.Window)
            .Select(ToWindow).Where(w => w is not null).Cast<ComputerWindow>()
            .Where(w => w.ProcessId != Environment.ProcessId)
            .Take(40).ToArray();
        var app = subject is null ? null : ComputerAppRecognizer.Recognize(subject.Process, subject.Title);
        var elements = JsonSerializer.SerializeToElement(marks.Select(mark => new
        {
            i = mark.Index,
            type = mark.Candidate.Type,
            name = mark.Candidate.Name,
            value = mark.Candidate.Value,
            @checked = mark.Candidate.State?.Checked,
            min = mark.Candidate.State?.Minimum, max = mark.Candidate.State?.Maximum,
            enabled = mark.Candidate.Enabled ? (bool?)null : false,
            area = mark.Candidate.Source switch { ComputerUiSource.Popup => "popup", ComputerUiSource.Taskbar => "taskbar", _ => (string?)null },
            x = mark.ImageX, y = mark.ImageY, w = mark.ImageWidth, h = mark.ImageHeight,
        }), ElementJson);
        var observation = new ComputerObservation(Guid.NewGuid().ToString("N"), png, "image/png", width, height,
            desktop.X, desktop.Y, desktop.Width, desktop.Height, subject?.Title ?? "", subject?.ProcessId ?? 0, windowList,
            focusedWindow ? region : null, Elements: elements, App: app, Grid: grid);
        return new ComputerFrame(observation, pixels, foreground, GetFocus(subject), null, DateTimeOffset.UtcNow,
            Targets: marks, Subject: subject);
    }

    /// <summary>
    /// Applies one action while the user keeps working: their physical mouse and keyboard are held back only for the
    /// moment of the action and the pointer returns to where they left it (a hover "move" stays where it points).
    /// </summary>
    public async Task ExecuteAsync(ComputerFrame frame, ComputerAction action, bool approved, CancellationToken cancellationToken)
    {
        var kind = action.Kind.ToLowerInvariant();
        if (kind is "wait" or "launch")
        {
            await ExecuteCoreAsync(frame, action, cancellationToken).ConfigureAwait(false);
            return;
        }
        using var hold = ComputerInputHold.Begin();
        // The hold blocks new presses only: a modifier or button the user still holds would turn the click into
        // ctrl+click or a drag. Their release passes the hold, so a short wait suffices (no block for the AI).
        await WaitForPhysicalReleaseAsync(cancellationToken).ConfigureAwait(false);
        var restore = GetCursorPos(out var cursor) && kind != "move";
        try { await ExecuteCoreAsync(frame, action, cancellationToken).ConfigureAwait(false); }
        finally { if (restore) RestoreCursor(cursor.X, cursor.Y); }
    }

    private static readonly int[] HeldInputKeys = [0x01, 0x02, 0x04, 0x10, 0x11, 0x12, 0x5B, 0x5C];

    private static async Task WaitForPhysicalReleaseAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 30 && HeldInputKeys.Any(static key => (GetAsyncKeyState(key) & 0x8000) != 0); attempt++)
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the pointer through the same input queue as the action: SetCursorPos would act at once,
    /// before a queued click or scroll is processed, which then lands at the user's position.
    /// </summary>
    private void RestoreCursor(int x, int y)
    {
        try
        {
            if (screenshots.ListTargets().SingleOrDefault(t => t.Kind == DesktopCaptureTargetKind.VirtualDesktop) is { } desktop)
            {
                Move(x, y, desktop);
                return;
            }
        }
        catch (Win32Exception) { }
        _ = SetCursorPos(x, y);
    }

    private async Task ExecuteCoreAsync(ComputerFrame frame, ComputerAction action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureInteractiveDesktop();
        var kind = action.Kind.ToLowerInvariant();
        if (kind == "wait") { await Task.Delay(TimeSpan.FromSeconds(action.WaitSeconds), cancellationToken).ConfigureAwait(false); return; }
        if (kind == "launch")
        {
            var launch = ComputerAppRecognizer.ResolveLaunch(action.Target!, action.Arguments);
            // Missum is rarely the foreground program while the agent works: without this right Windows opens the
            // started program behind the window in front, and the following steps act on the wrong window.
            _ = AllowSetForegroundWindow(-1);
            using var process = ComputerAppRecognizer.Start(launch);
            await Task.Delay(1200, cancellationToken).ConfigureAwait(false);
            try
            {
                if (process is { HasExited: false })
                {
                    process.Refresh();
                    if (process.MainWindowHandle != 0) BringToFront(process.MainWindowHandle);
                }
            }
            catch (InvalidOperationException) { } // The launcher may hand over to an already running instance and exit.
            return;
        }
        var windows = screenshots.ListTargets();
        var desktop = windows.SingleOrDefault(t => t.Kind == DesktopCaptureTargetKind.VirtualDesktop) ?? throw Changed();
        var view = frame.Public;
        if (kind is "focus" or "window")
        {
            var handle = action.WindowId is { Length: > 0 } id ? ParseHandle(id) : ParseHandle(frame.Subject?.Id ?? "");
            if (handle == 0 || !IsWindow(handle)) throw new InvalidOperationException("Dieses Fenster gibt es nicht mehr. Beobachte erneut.");
            EnsureNotMissum(handle);
            if (kind == "window" && action.WindowAction == "resize")
            {
                ResizeWindow(handle, action.Width!.Value, action.Height!.Value);
                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }
            else ApplyWindowAction(handle, kind == "focus" ? "focus" : action.WindowAction!);
            return;
        }

        var target = action.ElementIndex is { } index ? frame.Targets?.FirstOrDefault(item => item.Index == index) : null;
        if (action.ElementIndex is not null && target is null) throw new InvalidOperationException("Das Element gehört nicht zur aktuellen Beobachtung.");
        var (x, y) = target is not null ? (target.CenterX, target.CenterY) : (0, 0);
        if (target is null && action.X.HasValue && action.Y.HasValue)
        {
            var region = GetImageRegion(view);
            x = ToScreenCoordinate(action.X.Value, view.Width, region.X, region.Width);
            y = ToScreenCoordinate(action.Y.Value, view.Height, region.Y, region.Height);
        }
        var pointAction = kind is "move" or "click" or "double_click" or "right_click" or "middle_click" or "drag" or "scroll";
        // An element belongs to the observed window, a point too when the picture showed that window alone.
        var subject = target is { Candidate.Source: ComputerUiSource.Taskbar } || target is null && view.ImageRegion is null ? null : frame.Subject;
        var (movedX, movedY) = subject is null ? (0, 0) : MovedBy(subject, windows);
        (x, y) = (x + movedX, y + movedY);
        if (subject is not null && (pointAction || target is not null)) UncoverWindow(ParseHandle(subject.Id), x, y);
        if (pointAction && IsMissumPoint(x, y)) throw new UnauthorizedAccessException("Missum kann sich nicht selbst steuern.");
        // The window under the target gets the focus first: a click would otherwise only activate a background
        // window, and keys would go to whatever window happens to be in front.
        if (kind != "move" && (pointAction || target is not null)) FocusWindowAt(x, y);

        void PressLeft(int atX, int atY) { Move(atX, atY, desktop); Click(0x0002, 0x0004); }
        if (kind is "set_value" or "select")
        {
            BringToFront(ParseHandle(frame.Subject?.Id ?? ""));
            var control = target!.Candidate with { X = target.Candidate.X + movedX, Y = target.Candidate.Y + movedY };
            IReadOnlyList<nint> Popups() => frame.Subject is { } window ? PopupWindows(window) : [];
            if (kind == "select") await ComputerControls.SelectAsync(control, action.Text!, Popups, PressLeft, cancellationToken).ConfigureAwait(false);
            else if (!await ComputerControls.SetAsync(control, action.Text!, Popups, PressLeft, cancellationToken).ConfigureAwait(false))
            {
                if (action.Text!.Length > ComputerDesktopBroker.MaximumTypedCharacters)
                    throw new InvalidOperationException($"Dieses Feld nimmt Text nur über die Tastatur an, dafür sind {action.Text.Length} Zeichen zu viel "
                        + $"(höchstens {ComputerDesktopBroker.MaximumTypedCharacters} je Aktion). Es wurde nichts eingetragen.");
                PressLeft(x, y);
                PressKey("ctrl+a", cancellationToken);
                if (action.Text!.Length > 0) TypeText(action.Text, cancellationToken); else PressKey("delete", cancellationToken);
            }
            return;
        }

        if (kind is "type" or "keypress")
        {
            // The owner may work in another window meanwhile: keys go to the observed program, never to
            // whatever happens to be in front (its own dialogs and popups belong to the same process).
            if (target?.Candidate.Source != ComputerUiSource.Taskbar && TypingTarget(frame, RememberedAgentWindow(windows), RememberedAt()) is { } program
                && GetForegroundProcessId() != program.ProcessId)
            {
                BringToFront(ParseHandle(program.Id));
                if (GetForegroundProcessId() != program.ProcessId)
                    throw new InvalidOperationException("Das beobachtete Fenster ließ sich nicht in den Vordergrund holen. Bitte erneut beobachten.");
            }
            if (target is not null && !await ComputerUiAutomation.TryFocusAsync(target.Candidate.Element).ConfigureAwait(false)) PressLeft(x, y);
            if (GetForegroundProcessId() == Environment.ProcessId) throw new UnauthorizedAccessException("Missum kann sich nicht selbst steuern.");
            if (kind == "type") TypeText(action.Text!, cancellationToken); else PressKey(action.Key!, cancellationToken);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        // Held for the whole pointer action and always released, also when it is cancelled midway.
        var held = (ComputerDesktopBroker.PointerModifiers(action.Modifiers) ?? []).Select(static key => new ComputerKey(key, false)).ToArray();
        var down = new List<ComputerKey>();
        try
        {
        foreach (var key in held) { KeyDown(key); down.Add(key); }
        if (down.Count > 0) await Task.Delay(30, cancellationToken).ConfigureAwait(false);
        switch (kind)
        {
            case "move": Move(x, y, desktop); break;
            case "click": Move(x, y, desktop); Click(0x0002, 0x0004); break;
            case "double_click": Move(x, y, desktop); Click(0x0002, 0x0004); await Task.Delay(60, cancellationToken).ConfigureAwait(false); Click(0x0002, 0x0004); break;
            case "right_click": Move(x, y, desktop); Click(0x0008, 0x0010); break;
            case "middle_click": Move(x, y, desktop); Click(0x0020, 0x0040); break;
            case "drag":
                var dragRegion = GetImageRegion(view);
                var endX = ToScreenCoordinate(action.EndX!.Value, view.Width, dragRegion.X, dragRegion.Width) + movedX;
                var endY = ToScreenCoordinate(action.EndY!.Value, view.Height, dragRegion.Y, dragRegion.Height) + movedY;
                if (IsMissumPoint(endX, endY)) throw new UnauthorizedAccessException("Missum kann sich nicht selbst steuern.");
                var (press, release) = action.Button?.ToLowerInvariant() switch
                {
                    "right" => (0x0008u, 0x0010u), "middle" => (0x0020u, 0x0040u), _ => (0x0002u, 0x0004u),
                };
                Move(x, y, desktop); Mouse(press);
                try
                {
                    // A 3D viewport only starts navigating once it has seen the button go down.
                    await Task.Delay(40, cancellationToken).ConfigureAwait(false);
                    // Interpolated moves: sliders, viewports and drag-and-drop need intermediate positions.
                    for (var step = 1; step <= 24; step++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        Move(x + (int)((long)(endX - x) * step / 24), y + (int)((long)(endY - y) * step / 24), desktop);
                        await Task.Delay(12, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally { Mouse(release); }
                break;
            case "scroll":
                Move(x, y, desktop);
                if (action.ScrollY is { } vertical and not 0) Mouse(0x0800, unchecked((uint)ToMouseWheelDelta(vertical)));
                if (action.ScrollX is { } horizontal and not 0) Mouse(0x1000, unchecked((uint)horizontal));
                break;
            default: throw new ArgumentException("Nicht unterstützte Computeraktion.");
        }
        }
        finally
        {
            foreach (var key in down.AsEnumerable().Reverse()) KeyUp(key);
        }
    }

    public async Task<ComputerElement> InspectAsync(ComputerFrame frame, ComputerAction action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (action.ElementIndex is { } index && frame.Targets?.FirstOrDefault(item => item.Index == index) is { } target)
            return new ComputerElement($"{target.Candidate.Name}{(target.Candidate.Value is { } value ? " · Wert: " + value : "")}",
                0, frame.Subject?.ProcessId ?? 0, target.Candidate.Enabled, false, $"{target.Candidate.Type}#{index}");
        var region = GetImageRegion(frame.Public);
        var x = ToScreenCoordinate(action.X!.Value, frame.Public.Width, region.X, region.Width);
        var y = ToScreenCoordinate(action.Y!.Value, frame.Public.Height, region.Y, region.Height);
        return await Task.Run(() => ReadAutomationElement(new Point(x, y)), cancellationToken).ConfigureAwait(false);
    }

    public async Task<ComputerAfter?> DescribeAsync(ComputerFrame frame, CancellationToken cancellationToken)
    {
        // Give the UI a moment to react (menus, dialogs, launched programs) before describing it.
        await Task.Delay(450, cancellationToken).ConfigureAwait(false);
        var targets = screenshots.ListTargets();
        var windows = targets.Where(t => t.Kind == DesktopCaptureTargetKind.Window && t.ProcessId != Environment.ProcessId).ToArray();
        var before = frame.Public.Windows.Select(window => window.Id).ToHashSet(StringComparer.Ordinal);
        var now = windows.Select(window => window.Id).ToHashSet(StringComparer.Ordinal);
        var foreground = CurrentForeground(targets);
        var focus = await ComputerUiAutomation.DescribeFocusAsync().ConfigureAwait(false);
        return new ComputerAfter(foreground?.Title ?? "", foreground?.Process ?? "",
            // Without an observation before it nobody knows which windows are new.
            before.Count == 0 ? [] : windows.Where(window => !before.Contains(window.Id)).Select(window => window.DisplayName).Take(10).ToArray(),
            frame.Public.Windows.Where(window => !now.Contains(window.Id)).Select(window => window.Title).Take(10).ToArray(),
            focus);
    }

    private static ComputerElement ReadAutomationElement(Point point)
    {
        object? instance = null;
        IAutomationElement? element = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"), throwOnError: true)!;
            instance = Activator.CreateInstance(type) ?? throw new InvalidOperationException("UI Automation ist nicht verfügbar.");
            element = ((IAutomation)instance).ElementFromPoint(point) ?? throw new InvalidOperationException("Das UI-Element konnte nicht bestimmt werden.");
            var name = element.GetName() ?? "";
            if (name.Length > 500) name = name[..500];
            var runtimeId = element.GetRuntimeId();
            return new ComputerElement(name, element.GetControlType(), element.GetProcessId(), element.GetIsEnabled(), element.GetIsPassword(),
                runtimeId is { Length: > 0 } ? string.Join('.', runtimeId) : "");
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or TypeLoadException)
        {
            throw new InvalidOperationException("UI Automation konnte das Element nicht bestimmen.", ex);
        }
        finally
        {
            if (element is not null && Marshal.IsComObject(element)) Marshal.FinalReleaseComObject(element);
            if (instance is not null && Marshal.IsComObject(instance)) Marshal.FinalReleaseComObject(instance);
        }
    }

    internal static int ToScreenCoordinate(double value, int imageSize, int origin, int extent) =>
        checked(origin + Math.Clamp((int)Math.Floor(value * extent / imageSize), 0, extent - 1));

    // The tool uses screen coordinates (positive is down); Win32 wheel input
    // uses the opposite sign (positive is up).
    internal static int ToMouseWheelDelta(int scrollY) => checked(-scrollY);

    private static ComputerImageRegion GetImageRegion(ComputerObservation observation) => observation.ImageRegion
        ?? new(observation.DesktopX, observation.DesktopY, observation.DesktopWidth, observation.DesktopHeight);

    internal static ComputerImageRegion VisibleWindowRegion(int desktopX, int desktopY, int desktopWidth, int desktopHeight, ComputerWindow? window)
    {
        if (window is null || window.Width <= 0 || window.Height <= 0)
            throw new InvalidOperationException("Kein sichtbares Vordergrundfenster für die Fensteraufnahme verfügbar.");
        var left = Math.Max((long)desktopX, window.X);
        var top = Math.Max((long)desktopY, window.Y);
        var right = Math.Min((long)desktopX + desktopWidth, (long)window.X + window.Width);
        var bottom = Math.Min((long)desktopY + desktopHeight, (long)window.Y + window.Height);
        if (right <= left || bottom <= top)
            throw new InvalidOperationException("Das Vordergrundfenster liegt außerhalb des sichtbaren Desktops.");
        return new(checked((int)left), checked((int)top), checked((int)(right - left)), checked((int)(bottom - top)));
    }

    internal static byte[] Crop(byte[] source, int width, int height, int x, int y, int cropWidth, int cropHeight)
    {
        if (source.LongLength != (long)width * height * 4 || x < 0 || y < 0 || cropWidth <= 0 || cropHeight <= 0
            || (long)x + cropWidth > width || (long)y + cropHeight > height)
            throw new ArgumentException("Ungültiger Bildausschnitt.");
        var output = new byte[checked(cropWidth * cropHeight * 4)];
        for (var row = 0; row < cropHeight; row++)
            Buffer.BlockCopy(source, checked(((y + row) * width + x) * 4), output, checked(row * cropWidth * 4), checked(cropWidth * 4));
        return output;
    }

    internal static bool MatchesPatch(byte[] expected, byte[] actual, int width, int height, int x, int y)
    {
        if (expected.Length != actual.Length || expected.Length != (long)width * height * 4) return false;
        for (var row = Math.Max(0, y - 12); row < Math.Min(height, y + 13); row++)
        {
            var left = Math.Max(0, x - 12);
            var right = Math.Min(width, x + 13);
            var offset = checked((row * width + left) * 4);
            if (!expected.AsSpan(offset, (right - left) * 4).SequenceEqual(actual.AsSpan(offset, (right - left) * 4))) return false;
        }
        return true;
    }

    private static ComputerWindow? CurrentForeground(IReadOnlyList<DesktopCaptureTarget> targets)
    {
        var h = GetForegroundWindow();
        var target = targets.FirstOrDefault(t => t.Kind == DesktopCaptureTargetKind.Window && t.Handle == h);
        return target is null ? null : ToWindow(target);
    }

    /// <summary>The topmost listed window below Missum in z-order (what the user sees next to Missum).</summary>
    private static ComputerWindow? NextWindowBelowMissum(IReadOnlyList<DesktopCaptureTarget> targets)
    {
        var listed = targets.Where(t => t.Kind == DesktopCaptureTargetKind.Window && t.ProcessId != Environment.ProcessId)
            .ToDictionary(t => t.Handle);
        for (var handle = GetTopWindow(0); handle != 0; handle = GetWindow(handle, 2))
            if (listed.TryGetValue(handle, out var target)) return ToWindow(target);
        return null;
    }

    private static ComputerWindow? ToWindow(DesktopCaptureTarget target)
    {
        try
        {
            using var process = Process.GetProcessById(target.ProcessId);
            long started;
            try { started = process.StartTime.ToUniversalTime().Ticks; }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { started = 0; } // Elevated processes hide StartTime.
            return new(target.Id, target.DisplayName, target.ProcessId, started, target.X, target.Y, target.Width, target.Height, process.ProcessName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { return null; }
    }

    /// <summary>Visible top-level windows of the subject's process (menus, dropdowns, Slate popups).</summary>
    private static List<nint> PopupWindows(ComputerWindow subject)
    {
        var main = ParseHandle(subject.Id);
        var popups = new List<nint>();
        EnumWindows((handle, _) =>
        {
            if (handle != main && IsWindowVisible(handle) && !IsIconic(handle)
                && GetWindowThreadProcessId(handle, out var pid) != 0 && pid == (uint)subject.ProcessId
                && GetWindowRect(handle, out var rect) && rect.Right - rect.Left >= 8 && rect.Bottom - rect.Top >= 8)
                popups.Add(handle);
            return popups.Count < 6;
        }, 0);
        return popups;
    }

    private static bool IsMissumPoint(int x, int y)
    {
        var root = GetAncestor(WindowFromPoint(new Point(x, y)), 2);
        return root != 0 && GetWindowThreadProcessId(root, out var pid) != 0 && pid == (uint)Environment.ProcessId;
    }

    public async Task<ComputerTargetState?> DescribeTargetAsync(ComputerFrame frame, ComputerAction action, CancellationToken cancellationToken)
    {
        // A click at coordinates reached the smallest element around the point, the wheel what scrolls there.
        var target = action.ElementIndex is { } index ? frame.Targets?.FirstOrDefault(item => item.Index == index)
            : action is { X: { } x, Y: { } y } ? frame.Targets?.Where(item => x >= item.ImageX && x < item.ImageX + item.ImageWidth
                && y >= item.ImageY && y < item.ImageY + item.ImageHeight
                && (action.Kind != "scroll" || item.Candidate.Type is "List" or "Tree" or "Table" or "DataGrid" or "Document" or "Edit" or "Pane"))
                .MinBy(static item => item.ImageWidth * item.ImageHeight) : null;
        if (target is null) return null;
        if (action.Kind == "scroll")
            return new(target.Candidate.Name, null, target.Candidate.Type is "List" or "ListItem" or "Tree" or "TreeItem" or "Table" or "DataGrid" or "DataItem");
        string? held = null;
        if (action.Kind is "click" or "double_click" or "type" or "keypress" or "set_value" or "select")
            try
            {
                held = await ComputerControls.DescribeAsync(target.Candidate, action.Kind == "select" ? action.Text : null)
                    .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException) { } // a busy program: its control is named without its state
        return new(target.Candidate.Name, held);
    }

    /// <summary>How far a window has been moved since the observation; a window of another size is laid out anew.</summary>
    private static (int X, int Y) MovedBy(ComputerWindow subject, IReadOnlyList<DesktopCaptureTarget> windows) =>
        windows.FirstOrDefault(window => window.Kind == DesktopCaptureTargetKind.Window && window.Id == subject.Id) is { } now
            && now.Width == subject.Width && now.Height == subject.Height ? (now.X - subject.X, now.Y - subject.Y) : (0, 0);

    /// <summary>
    /// The owner works in parallel and may have put another window over the observed one: it comes to the front again, so
    /// that a click never lands in a window the model did not mean.
    /// </summary>
    private static void UncoverWindow(nint window, int x, int y)
    {
        if (window == 0 || IsPartOf(window, x, y)) return;
        BringToFront(window);
        if (!IsPartOf(window, x, y))
            throw new InvalidOperationException("An dieser Stelle liegt inzwischen ein anderes Fenster, oder das beobachtete hat sich verändert. Die Aktion wurde nicht ausgeführt; beobachte erneut.");
    }

    /// <summary>Whether a screen point shows the window itself, a dialog of it, or an open menu or list of its program.</summary>
    private static bool IsPartOf(nint window, int x, int y)
    {
        var root = GetAncestor(WindowFromPoint(new Point(x, y)), 2);
        if (root == 0) return false;
        if (root == window || GetAncestor(root, 3) == window) return true;
        // Menus and drop-down lists are windows without a title bar; a second main window of the program is another window.
        const int TitleBar = 0x00C00000;
        return GetWindowThreadProcessId(root, out var pid) != 0 && GetWindowThreadProcessId(window, out var own) != 0 && pid == own
            && (GetWindowLong(root, -16) & TitleBar) != TitleBar;
    }

    /// <summary>Brings the top-level window at a screen point to the front, unless it already belongs to the program in front.</summary>
    private static void FocusWindowAt(int x, int y)
    {
        var root = GetAncestor(WindowFromPoint(new Point(x, y)), 2);
        if (root == 0 || GetWindowThreadProcessId(root, out var pid) == 0) return;
        if (root == GetForegroundWindow()) { RememberAgentWindow(root); return; }
        // Menus, dropdowns and dialogs of the program in front stay as they are; Missum and the shell (taskbar,
        // desktop) are never brought forward.
        if (pid == (uint)Environment.ProcessId || pid == (uint)GetForegroundProcessId()) return;
        var className = new char[64];
        var length = GetClassName(root, className, className.Length);
        if (new string(className, 0, Math.Max(0, length)) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW") return;
        BringToFront(root);
    }

    private static void EnsureNotMissum(nint handle)
    {
        if (GetWindowThreadProcessId(handle, out var pid) != 0 && pid == (uint)Environment.ProcessId)
            throw new UnauthorizedAccessException("Missum kann sich nicht selbst steuern.");
    }

    private static int GetForegroundProcessId() =>
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid) != 0 ? (int)pid : 0;

    /// <summary>Sets the size of a window; it stays where it is unless it would leave the work area of its screen.</summary>
    private static void ResizeWindow(nint handle, int width, int height)
    {
        if (IsIconic(handle) || IsZoomed(handle)) ShowWindow(handle, 9);
        var work = WorkArea(handle);
        if (!GetWindowRect(handle, out var now) || work.Right <= work.Left) throw new InvalidOperationException("Das Fenster ist nicht mehr da. Beobachte erneut.");
        width = Math.Min(width, work.Right - work.Left);
        height = Math.Min(height, work.Bottom - work.Top);
        var x = Math.Clamp(now.Left, work.Left, work.Right - width);
        var y = Math.Clamp(now.Top, work.Top, work.Bottom - height);
        if (!SetWindowPos(handle, 0, x, y, width, height, 0x0004 | 0x0010))
            throw new InvalidOperationException("Windows hat die Größenänderung abgelehnt (etwa bei einem Programm mit Administratorrechten).");
        BringToFront(handle);
    }

    private static Rect WorkArea(nint handle)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfo(MonitorFromWindow(handle, 2), ref info) ? info.Work : default;
    }

    public string? DescribeWindow(ComputerFrame frame, ComputerAction action)
    {
        var handle = ParseHandle(action.WindowId is { Length: > 0 } id ? id : frame.Subject?.Id ?? "");
        if (handle == 0 || !GetWindowRect(handle, out var rect)) return null;
        if (IsIconic(handle)) return "Das Fenster ist minimiert.";
        var work = WorkArea(handle);
        return FormattableString.Invariant($"Das Fenster ist jetzt {rect.Right - rect.Left} × {rect.Bottom - rect.Top} Pixel groß{(IsZoomed(handle) ? " (maximiert)" : "")}; die Arbeitsfläche hat {work.Right - work.Left} × {work.Bottom - work.Top}.");
    }

    private static void ApplyWindowAction(nint handle, string windowAction)
    {
        switch (windowAction)
        {
            case "focus": BringToFront(handle); break;
            case "maximize": ShowWindow(handle, 3); BringToFront(handle); break;
            case "minimize": ShowWindow(handle, 6); break;
            case "restore": ShowWindow(handle, 9); BringToFront(handle); break;
            case "close": PostMessage(handle, 0x0010, 0, 0); break;
            default: throw new ArgumentException("Unbekannte Fensteraktion.");
        }
    }

    // The window the agent last launched, focused or acted in; observations of scope window stay with it.
    private static nint _agentWindow;
    private static long _agentWindowTicks;
    private static readonly TimeSpan AgentWindowLifetime = TimeSpan.FromMinutes(10);

    private static void RememberAgentWindow(nint handle)
    {
        if (handle == 0 || GetWindowThreadProcessId(handle, out var pid) == 0 || pid == (uint)Environment.ProcessId) return;
        Volatile.Write(ref _agentWindow, handle);
        Volatile.Write(ref _agentWindowTicks, Environment.TickCount64);
    }

    private static DateTimeOffset RememberedAt() =>
        DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref _agentWindowTicks));

    /// <summary>
    /// The window that gets typed text: the observed one. A picture of the whole desktop shows many; there it is the one the
    /// agent has worked in since, not the one that happened to be in front when the picture was taken.
    /// </summary>
    internal static ComputerWindow? TypingTarget(ComputerFrame frame, ComputerWindow? worked, DateTimeOffset workedAt) =>
        frame.Public.ImageRegion is null && worked is not null && workedAt >= frame.CapturedAt ? worked : frame.Subject;

    private static ComputerWindow? RememberedAgentWindow(IReadOnlyList<DesktopCaptureTarget> targets)
    {
        var handle = Volatile.Read(ref _agentWindow);
        if (handle == 0 || Environment.TickCount64 - Volatile.Read(ref _agentWindowTicks) > AgentWindowLifetime.TotalMilliseconds
            || !IsWindowVisible(handle)) return null;
        var target = targets.FirstOrDefault(t => t.Kind == DesktopCaptureTargetKind.Window && t.Handle == handle
            && t.ProcessId != Environment.ProcessId);
        return target is null ? null : ToWindow(target);
    }

    /// <summary>Brings a window to the front even when another process owns the foreground.</summary>
    private static void BringToFront(nint handle)
    {
        RememberAgentWindow(handle);
        if (handle == 0 || GetForegroundWindow() == handle) return;
        if (IsIconic(handle)) ShowWindow(handle, 9);
        // A synthetic Alt tap lets this process change the foreground window (Windows foreground lock).
        Send(new Input { Type = 1, Keyboard = new KeyboardInput { VirtualKey = 0x12 } });
        Send(new Input { Type = 1, Keyboard = new KeyboardInput { VirtualKey = 0x12, Flags = 0x0002 } });
        if (SetForegroundWindow(handle) == 0)
            BringWindowToTop(handle); // Fallback when Windows refuses the foreground switch.
        Thread.Sleep(120);
    }

    private static nint GetFocus(ComputerWindow? window)
    {
        if (window is null) return 0;
        var thread = GetWindowThreadProcessId(ParseHandle(window.Id), out _);
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return thread != 0 && GetGUIThreadInfo(thread, ref info) ? info.Focus : 0;
    }

    private static nint ParseHandle(string id) => id.StartsWith("window-", StringComparison.Ordinal)
        && long.TryParse(id[7..], System.Globalization.NumberStyles.HexNumber, null, out var value) ? (nint)value : 0;
    private static InvalidOperationException Changed() => new("Der Desktopzustand hat sich geändert. Bitte erneut beobachten.");

    private static void EnsureInteractiveDesktop()
    {
        var desktop = OpenInputDesktop(0, false, 0x0001);
        if (desktop == 0) throw new InvalidOperationException("Der interaktive Desktop ist gesperrt oder nicht verfügbar (Sperrbildschirm oder UAC).");
        try
        {
            var name = new char[256];
            if (!GetUserObjectInformation(desktop, 2, name, 512, out _) || !string.Equals(new string(name).TrimEnd('\0'), "Default", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Windows zeigt gerade einen geschützten Desktop (Sperrbildschirm oder UAC); dort nimmt Windows keine Eingaben anderer Programme an.");
        }
        finally { CloseDesktop(desktop); }
    }

    private static void Move(int x, int y, DesktopCaptureTarget desktop) => Mouse(0x0001 | 0x8000 | 0x4000,
        0, (int)Math.Clamp(Math.Round(((double)x - desktop.X + 0.5) * 65536 / desktop.Width), 0, 65535),
        (int)Math.Clamp(Math.Round(((double)y - desktop.Y + 0.5) * 65536 / desktop.Height), 0, 65535));

    private static void Click(uint down, uint up) { Mouse(down); Mouse(up); }

    private static void Mouse(uint flags, uint data = 0, int x = 0, int y = 0)
    {
        var input = new Input { Type = 0, Mouse = new MouseInput { Dx = x, Dy = y, Flags = flags, Data = data } };
        Send(input);
    }

    private static void TypeText(string text, CancellationToken cancellationToken)
    {
        foreach (var character in text)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (character == '\n') { PressKey("enter", cancellationToken); continue; }
            if (character == '\r') continue;
            if (character == '\t') { PressKey("tab", cancellationToken); continue; }
            var input = new Input { Type = 1, Keyboard = new KeyboardInput { Scan = character, Flags = 0x0004 } };
            Send(input); input.Keyboard.Flags |= 0x0002; Send(input);
        }
    }

    private static void PressKey(string combination, CancellationToken cancellationToken)
    {
        var keys = ComputerKeys.Parse(combination);
        var pressed = new List<ComputerKey>();
        try
        {
            foreach (var key in keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (key.Shift) { KeyDown(new ComputerKey(0x10, false)); pressed.Add(new ComputerKey(0x10, false)); }
                KeyDown(key);
                pressed.Add(key);
            }
        }
        finally
        {
            foreach (var key in pressed.AsEnumerable().Reverse()) KeyUp(key);
        }
    }

    private static void KeyDown(ComputerKey key) =>
        Send(new Input { Type = 1, Keyboard = new KeyboardInput { VirtualKey = key.VirtualKey, Flags = key.Extended ? 0x0001u : 0 } });

    private static void KeyUp(ComputerKey key) =>
        Send(new Input { Type = 1, Keyboard = new KeyboardInput { VirtualKey = key.VirtualKey, Flags = 0x0002u | (key.Extended ? 0x0001u : 0) } });

    private static void Send(Input input)
    {
        if (SendInput(1, in input, Marshal.SizeOf<Input>()) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows hat die Eingabe abgelehnt (z. B. Fenster mit Administratorrechten).");
    }

    // Minimal UIAutomation COM projections for point inspection. Unused slots preserve the vtable order.
    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAutomation
    {
        void CompareElements(); void CompareRuntimeIds(); void GetRootElement(); void ElementFromHandle();
        [return: MarshalAs(UnmanagedType.Interface)] IAutomationElement ElementFromPoint(Point point);
        [return: MarshalAs(UnmanagedType.Interface)] IAutomationElement GetFocusedElement();
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAutomationElement
    {
        void SetFocus();
        [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] GetRuntimeId();
        void FindFirst(); void FindAll(); void FindFirstBuildCache();
        void FindAllBuildCache(); void BuildUpdatedCache(); void GetCurrentPropertyValue(); void GetCurrentPropertyValueEx();
        void GetCachedPropertyValue(); void GetCachedPropertyValueEx(); void GetCurrentPatternAs(); void GetCachedPatternAs();
        void GetCurrentPattern(); void GetCachedPattern(); void GetCachedParent(); void GetCachedChildren();
        int GetProcessId(); int GetControlType();
        [return: MarshalAs(UnmanagedType.BStr)] string GetLocalizedControlType();
        [return: MarshalAs(UnmanagedType.BStr)] string GetName();
        [return: MarshalAs(UnmanagedType.BStr)] string GetAcceleratorKey();
        [return: MarshalAs(UnmanagedType.BStr)] string GetAccessKey();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetHasKeyboardFocus();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetIsKeyboardFocusable();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetIsEnabled();
        [return: MarshalAs(UnmanagedType.BStr)] string GetAutomationId();
        [return: MarshalAs(UnmanagedType.BStr)] string GetClassName();
        [return: MarshalAs(UnmanagedType.BStr)] string GetHelpText();
        int GetCulture();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetIsControlElement();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetIsContentElement();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetIsPassword();
    }

    private delegate bool EnumWindowsProc(nint handle, nint parameter);
    [StructLayout(LayoutKind.Sequential)] private readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int Dx, Dy; public uint Data, Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort VirtualKey, Scan; public uint Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Explicit, Size = 40)] private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public MouseInput Mouse;
        [FieldOffset(8)] public KeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {
        public uint Size, Flags; public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret; public int Left, Top, Right, Bottom;
    }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern int SetForegroundWindow(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BringWindowToTop(nint window);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")] private static extern int GetClassName(nint window, char[] className, int maximumCount);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern nint GetTopWindow(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string? className, string? windowName);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsZoomed(nint window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor; public Rect Work; public uint Flags; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, in Input input, int size);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(nint handle, int index, [Out] char[] info, int length, out int needed);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseDesktop(nint desktop);
}
