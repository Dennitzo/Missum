using System.Globalization;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;

namespace Missum.App.Services;

/// <summary>What a control holds: its value, whether it is ticked, and the range of a slider.</summary>
internal sealed record ComputerControlState(string? Value = null, bool? Checked = null, double? Minimum = null, double? Maximum = null);

/// <summary>
/// Reads, sets and selects values in the controls of a program window. Classic Windows controls (Win32, WinForms) are
/// addressed with their own messages or a real click: through their accessibility layer only the display changes, the
/// program never learns of it, and a slider counts in percent. All other controls go through UI Automation. Calls run on
/// thread-pool threads, so another process never blocks the interface of Missum.
/// </summary>
internal static class ComputerControls
{
    private static readonly ControlType[] OptionTypes =
        [ControlType.ListItem, ControlType.DataItem, ControlType.TreeItem, ControlType.TabItem, ControlType.RadioButton, ControlType.MenuItem];

    /// <summary>The control types that hold a state worth reading with every observation.</summary>
    internal static bool HoldsState(string type) => type is "Edit" or "ComboBox" or "Spinner" or "Slider" or "CheckBox" or "RadioButton";

    /// <summary>What the control holds now; an unreadable control gives an empty state.</summary>
    internal static ComputerControlState Read(AutomationElement element, string type)
    {
        try
        {
            switch (type)
            {
                case "CheckBox":
                    return new(Checked: element.Patterns.Toggle.PatternOrDefault?.ToggleState.ValueOrDefault switch
                    { ToggleState.On => true, ToggleState.Off => false, _ => null });
                case "RadioButton":
                    return new(Checked: element.Patterns.SelectionItem.PatternOrDefault?.IsSelected.ValueOrDefault);
                case "Slider" when NativeSlider.Of(element) is { } bar:
                    return new(Number(bar.Position), null, bar.Minimum, bar.Maximum);
                case "Slider" or "Spinner" when element.Patterns.RangeValue.PatternOrDefault is { } range:
                    return new(Number(range.Value.ValueOrDefault), null, range.Minimum.ValueOrDefault, range.Maximum.ValueOrDefault);
            }
            var value = FieldText(element.Patterns.Value.PatternOrDefault?.Value.ValueOrDefault);
            // A drop-down list without a text field names its choice only as its selection.
            if (value.Length == 0 && type == "ComboBox")
                value = ComputerUiAutomation.Clean(element.Patterns.Selection.PatternOrDefault?.Selection.ValueOrDefault?.FirstOrDefault()?.Properties.Name.ValueOrDefault);
            return new(value.Length == 0 ? null : value);
        }
        catch (Exception exception) when (ComputerUiAutomation.IsUiaFailure(exception)) { return new(); }
    }

    /// <summary>The text of a field as it stands there, with its line breaks; of a long one the beginning and its length.</summary>
    internal static string FieldText(string? text)
    {
        // Windows hands out no more than Read characters of a classic field, however long its text is.
        const int Shown = 200, Read = 4096;
        var whole = (text ?? "").Length < Read;
        text = (text ?? "").ReplaceLineEndings("\n").Trim();
        return text.Length <= Shown ? text : text[..Shown].TrimEnd() + "… (" + (whole ? "" : "mindestens ") + text.Length + " Zeichen)";
    }

    /// <summary>One sentence on what the control holds after a step, so a step without effect does not look like a success.</summary>
    /// <param name="option">What the step selected in the control, if it selected something.</param>
    internal static Task<string?> DescribeAsync(ComputerUiCandidate control, string? option = null) => Task.Run(() =>
    {
        if (control.Element is not AutomationElement element) return null;
        try
        {
            if (element.Properties.IsPassword.ValueOrDefault) return null;
            if (option is not null && control.Type != "ComboBox")
            {
                var entries = Named(Options(GroupOf(control, element)));
                if (MatchOption([.. entries.Select(static entry => entry.Name)], option) is var chosen && chosen < 0) return null;
                return entries[chosen].Element.Patterns.SelectionItem.PatternOrDefault?.IsSelected.ValueOrDefault switch
                {
                    true => "„" + entries[chosen].Name + "“ ist jetzt ausgewählt.",
                    false => "„" + entries[chosen].Name + "“ ist nicht ausgewählt.",
                    _ => null,
                };
            }
            var state = Read(element, control.Type);
            string Called(string otherwise) => control.Name.Length > 0 ? "„" + control.Name + "“" : otherwise;
            return control.Type switch
            {
                "CheckBox" or "RadioButton" => state.Checked is { } on ? Called("Das Kästchen") + (on ? " ist jetzt an." : " ist jetzt aus.") : null,
                "Slider" when state.Value is not null => Called("Der Regler") + " steht jetzt auf " + state.Value + Range(state) + ".",
                "ComboBox" when state.Value is not null => Called("Die Auswahl") + " steht jetzt auf „" + state.Value + "“.",
                "Edit" or "Spinner" => Called("Das Feld") + (state.Value is null ? " ist jetzt leer." : " enthält jetzt „" + state.Value + "“."),
                "ListItem" or "TabItem" or "TreeItem" or "DataItem"
                    when element.Patterns.SelectionItem.PatternOrDefault?.IsSelected.ValueOrDefault == true => Called("Der Eintrag") + " ist jetzt ausgewählt.",
                _ => null,
            };
        }
        catch (Exception exception) when (ComputerUiAutomation.IsUiaFailure(exception)) { return null; }
    });

    /// <summary>Gives a control a value; false when the text has to be typed into it like by hand.</summary>
    /// <param name="popups">The menus and drop-down lists the program shows now.</param>
    /// <param name="click">A real click at a screen point.</param>
    internal static Task<bool> SetAsync(ComputerUiCandidate control, string text, Func<IReadOnlyList<nint>> popups, Action<int, int> click,
        CancellationToken token) => Task.Run(async () =>
    {
        if (control.Element is not AutomationElement element) return false;
        switch (control.Type)
        {
            case "CheckBox":
                var wanted = OnOrOff(text) ?? throw new ArgumentException($"Das Kontrollkästchen „{control.Name}“ stellst du mit text true oder false.");
                // Three states need up to two clicks; a control that does not tell its state gets one.
                for (var attempt = 0; attempt < 3 && Read(element, control.Type).Checked is var now && now != wanted; attempt++)
                {
                    click(control.X + control.Width / 2, control.Y + control.Height / 2);
                    await Task.Delay(120, token).ConfigureAwait(false);
                    if (now is null && Read(element, control.Type).Checked is null) break;
                }
                return true;
            case "Slider":
                SetSlider(control, element, text);
                return true;
            case "ComboBox" when NativeList.Of(element) is { } list:
                var index = Array.FindIndex(list.Options(), option => option.Trim().Equals(text.Trim(), StringComparison.OrdinalIgnoreCase));
                if (index < 0 && !list.EntriesOnly) return false;
                if (index >= 0) list.Select(index);
                else await SelectAsync(control, text, popups, click, token).ConfigureAwait(false);
                return true;
            case "ComboBox":
                if (IsClassic(element)) return false;
                if (!SetText(element, text)) await SelectAsync(control, text, popups, click, token).ConfigureAwait(false);
                return true;
            default:
                return SetText(element, text);
        }
    }, token);

    /// <summary>Selects an option of a drop-down list, a list, a tree, a row of tabs or a group of radio buttons by its name.</summary>
    internal static Task SelectAsync(ComputerUiCandidate control, string option, Func<IReadOnlyList<nint>> popups, Action<int, int> click,
        CancellationToken token) => Task.Run(async () =>
    {
        if (control.Element is not AutomationElement element) throw new InvalidOperationException("Das Element ist nicht mehr da. Beobachte erneut.");
        if (NativeList.Of(element) is { } list && list.Options() is { Length: > 0 } entries)
        {
            var match = MatchOption(entries, option);
            list.Select(match >= 0 ? match : throw NoOption(control, option, entries));
            return;
        }
        element = GroupOf(control, element);
        var expand = Try(() => element.Patterns.ExpandCollapse.PatternOrDefault);
        var opened = control.Type is "ComboBox" or "SplitButton" or "MenuItem" or "Button";
        if (opened && Try(() => expand?.ExpandCollapseState.ValueOrDefault) != ExpandCollapseState.Expanded
            && !(expand is not null && Do(expand.Expand)))
            click(control.X + control.Width / 2, control.Y + control.Height / 2);
        AutomationElement? item = null;
        string[] names = [];
        // An opening list needs a moment until its entries are there.
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (attempt > 0) await Task.Delay(100, token).ConfigureAwait(false);
            var options = Named(Options(element).Concat(opened ? popups().SelectMany(static handle => Options(ComputerUiAutomation.FromHandle(handle))) : []));
            names = [.. options.Select(static found => found.Name).Distinct(StringComparer.Ordinal)];
            var match = MatchOption(names, option);
            if (match >= 0) item = options.First(found => found.Name == names[match]).Element;
            if (item is not null || !opened || names.Length > 0 && attempt >= 2) break;
        }
        // Long lists create an entry only when it is shown; the list itself knows them all.
        item ??= Try(() => element.Patterns.ItemContainer.PatternOrDefault?.FindItemByProperty(null!, element.Automation.PropertyLibrary.Element.Name, option.Trim()));
        if (item is null)
        {
            if (opened && expand is not null) Do(expand.Collapse);
            throw NoOption(control, option, names, opened && expand is null, Try(() => element.Patterns.ItemContainer.IsSupported));
        }
        Do(() => item.Patterns.VirtualizedItem.PatternOrDefault?.Realize());
        if (Center(item) is null) Do(() => item.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView());
        var selection = Try(() => item.Patterns.SelectionItem.PatternOrDefault);
        if (selection is not null && !IsClassic(item)) selection.Select();
        else
        {
            if (Center(item) is null && selection is not null) Do(selection.Select);
            var (x, y) = Center(item) ?? throw new InvalidOperationException($"„{option}“ ist gerade nicht sichtbar. Scrolle in der Liste dorthin und klicke den Eintrag an.");
            click(x, y);
        }
        if (opened && Try(() => expand?.ExpandCollapseState.ValueOrDefault) == ExpandCollapseState.Expanded) Do(expand!.Collapse);
    }, token);

    /// <summary>
    /// The option a name means: the same text, then without regard to upper and lower case, then a part of exactly one
    /// option; -1 when none or several could be meant.
    /// </summary>
    internal static int MatchOption(IReadOnlyList<string> options, string wanted)
    {
        wanted = wanted.Trim();
        if (wanted.Length == 0) return -1;
        foreach (var comparison in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase })
            for (var index = 0; index < options.Count; index++)
                if (options[index].Trim().Equals(wanted, comparison)) return index;
        var parts = Enumerable.Range(0, options.Count).Where(index => options[index].Contains(wanted, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return parts.Length == 1 ? parts[0] : -1;
    }

    /// <summary>A number as it is written in a slider's text: "4", "4,5", "4.5" or "40 %".</summary>
    internal static double? ParseNumber(string text) =>
        double.TryParse(text.Trim().TrimEnd('%').Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number) ? number : null;

    internal static bool? OnOrOff(string text) => text.Trim().ToLowerInvariant() switch
    {
        "true" or "1" or "an" or "ein" or "on" or "ja" or "yes" => true,
        "false" or "0" or "aus" or "off" or "nein" or "no" => false,
        _ => null,
    };

    internal static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Range(ComputerControlState state) =>
        state is { Minimum: { } low, Maximum: { } high } ? $" ({Number(low)} bis {Number(high)})" : "";

    private static void SetSlider(ComputerUiCandidate control, AutomationElement element, string text)
    {
        var state = Read(element, control.Type);
        var value = ParseNumber(text) ?? throw new ArgumentException($"Der Regler „{control.Name}“ braucht in text eine Zahl{Range(state)}.");
        if (value < state.Minimum || value > state.Maximum)
            throw new ArgumentException($"Der Regler „{control.Name}“ nimmt Werte von {Number(state.Minimum!.Value)} bis {Number(state.Maximum!.Value)}.");
        if (NativeSlider.Of(element) is { } bar)
        {
            bar.Set((int)Math.Round(value));
            return;
        }
        if (Do(() => element.Patterns.RangeValue.Pattern.SetValue(value))) return;
        // The text of a slider may count in another unit than asked for; only the same number is a success.
        if (Do(() => element.Patterns.Value.Pattern.SetValue(text)) && Read(element, control.Type).Value is { } now
            && ParseNumber(now) is { } reached && Math.Abs(reached - value) < 0.0001) return;
        throw new InvalidOperationException($"Der Regler „{control.Name}“ nimmt den Wert nicht an. Klicke ihn an und stelle ihn mit keypress left oder right ein.");
    }

    private static bool SetText(AutomationElement element, string text)
    {
        // An element from an older observation may have been drawn anew since: UI Automation then throws its own
        // exceptions, and the text is typed after a click.
        try
        {
            var pattern = element.Patterns.Value.PatternOrDefault;
            if (pattern is null || pattern.IsReadOnly.ValueOrDefault) return false;
            Do(element.Focus);
            var before = pattern.Value.ValueOrDefault;
            pattern.SetValue(text);
            NotifyEdit(element);
            var after = pattern.Value.ValueOrDefault;
            // A control that ignored the value keeps its old text.
            return after != before || Line(after) == Line(text);
        }
        catch (Exception exception) when (ComputerUiAutomation.IsUiaFailure(exception)) { return false; }

        static string Line(string? value) => (value ?? "").ReplaceLineEndings("\n").Trim();
    }

    /// <summary>A classic field with several lines does not tell its program about a text set from outside.</summary>
    private static void NotifyEdit(AutomationElement element)
    {
        var handle = Try(() => element.Properties.NativeWindowHandle.ValueOrDefault);
        if (handle != 0 && ClassOf(handle).Contains("EDIT", StringComparison.OrdinalIgnoreCase) && (GetWindowLong(handle, StyleIndex) & 0x0004) != 0)
            Notify(handle, 0x0300);
    }

    /// <summary>Win32 and WinForms controls: what is set through their accessibility layer stays unknown to the program.</summary>
    private static bool IsClassic(AutomationElement element) => Try(() => element.Properties.FrameworkId.ValueOrDefault) is null or "" or "Win32" or "WinForm";

    private static AutomationElement[] Options(AutomationElement? root) => root is null ? [] : Try(() => root.FindAllDescendants(factory =>
        new OrCondition([.. OptionTypes.Select(type => (ConditionBase)factory.ByControlType(type))]))) ?? [];

    private static (AutomationElement Element, string Name)[] Named(IEnumerable<AutomationElement> elements) =>
        [.. elements.Select(static element => (element, Try(() => element.Properties.Name.ValueOrDefault) ?? "")).Where(static named => named.Item2.Length > 0)];

    /// <summary>An option itself (a list entry, a tab, a radio button) stands for the group it belongs to.</summary>
    private static AutomationElement GroupOf(ComputerUiCandidate control, AutomationElement element) =>
        control.Type is "ListItem" or "DataItem" or "TreeItem" or "TabItem" or "RadioButton" ? Try(() => element.Parent) ?? element : element;

    private static (int X, int Y)? Center(AutomationElement element) => Try<(int, int)?>(() =>
    {
        var area = element.Properties.BoundingRectangle.ValueOrDefault;
        return element.Properties.IsOffscreen.ValueOrDefault || area.Width < 2 || area.Height < 2 ? null : (area.X + area.Width / 2, area.Y + area.Height / 2);
    });

    /// <param name="open">The control was opened with a click and is still open.</param>
    /// <param name="more">The control creates further entries only when they are shown.</param>
    private static InvalidOperationException NoOption(ComputerUiCandidate control, string option, string[] names, bool open = false, bool more = false)
    {
        var name = "„" + control.Name + "“";
        if (names.Length == 0)
            return new(name + (open ? " ist jetzt offen, nennt seine Einträge aber nicht. Beobachte erneut und klicke den Eintrag an."
                : " ist keine Auswahlliste. Bediene es mit click."));
        var several = names.Count(entry => entry.Contains(option.Trim(), StringComparison.OrdinalIgnoreCase)) > 1;
        return new($"{name} {(several ? $"hat mehrere Einträge mit „{option}“; nenne den ganzen Namen" : $"hat keinen Eintrag „{option}“")}. "
            + $"Es gibt{(more ? " unter anderem" : "")}: {string.Join(", ", names.Take(15).Select(ComputerUiAutomation.Clean))}{(names.Length > 15 ? " …" : "")}.");
    }

    private static T? Try<T>(Func<T?> read)
    {
        try { return read(); }
        catch (Exception exception) when (ComputerUiAutomation.IsUiaFailure(exception)) { return default; }
    }

    private static bool Do(Action action)
    {
        try { action(); return true; }
        catch (Exception exception) when (ComputerUiAutomation.IsUiaFailure(exception)) { return false; }
    }

    /// <summary>A drop-down list or list box of Windows itself, read and set with its own messages.</summary>
    private sealed record NativeList(nint Handle, bool Combo, int Style)
    {
        /// <summary>A drop-down list without a text field takes nothing but its entries.</summary>
        public bool EntriesOnly => Combo && (Style & 0x3) == 0x3;

        public static NativeList? Of(AutomationElement element)
        {
            var handle = Try(() => element.Properties.NativeWindowHandle.ValueOrDefault);
            if (handle == 0) return null;
            var name = ClassOf(handle);
            var combo = name.Contains("COMBOBOX", StringComparison.OrdinalIgnoreCase);
            if (!combo && !name.Contains("LISTBOX", StringComparison.OrdinalIgnoreCase)) return null;
            var style = GetWindowLong(handle, StyleIndex);
            // A list that draws its entries itself may hold no texts to read.
            return (style & 0x30) != 0 && (style & (combo ? 0x200 : 0x40)) == 0 ? null : new(handle, combo, style);
        }

        public string[] Options()
        {
            var count = (int)Send(Handle, Combo ? 0x0146u : 0x018Bu, 0, 0);
            if (count is <= 0 or > 20_000) return [];
            var options = new string[count];
            for (var index = 0; index < count; index++)
            {
                var length = (int)Send(Handle, Combo ? 0x0149u : 0x018Au, index, 0);
                var text = new char[Math.Clamp(length, 0, 32_000) + 64];
                if (length > 0) _ = SendMessageTimeout(Handle, Combo ? 0x0148u : 0x0189u, index, text, 0x0002, 2000, out _);
                options[index] = new string(text, 0, Array.IndexOf(text, '\0') is >= 0 and var end ? end : text.Length);
            }
            return options;
        }

        public void Select(int index)
        {
            if (Combo)
            {
                Send(Handle, 0x014E, index, 0);
                Notify(Handle, 9);
            }
            else if ((Style & 0x0808) == 0) Send(Handle, 0x0186, index, 0);
            else
            {
                // Like a plain click: in a list that extends a selection only this entry stays selected.
                if ((Style & 0x0008) == 0) Send(Handle, 0x0185, 0, -1);
                Send(Handle, 0x0185, 1, index);
                Send(Handle, 0x019E, index, 0);
            }
            Notify(Handle, 1);
        }
    }

    /// <summary>A slider of Windows itself, read and set in its own steps.</summary>
    private sealed record NativeSlider(nint Handle, bool Vertical, bool Inverted, int Minimum, int Maximum)
    {
        public static NativeSlider? Of(AutomationElement element)
        {
            var handle = Try(() => element.Properties.NativeWindowHandle.ValueOrDefault);
            if (handle == 0) return null;
            var name = ClassOf(handle);
            if (!name.Contains("trackbar", StringComparison.OrdinalIgnoreCase)) return null;
            var vertical = (GetWindowLong(handle, StyleIndex) & 0x0002) != 0;
            var (minimum, maximum) = ((int)Send(handle, 0x0401, 0, 0), (int)Send(handle, 0x0402, 0, 0));
            // An upright slider of WinForms counts from the bottom, the control below it from the top.
            return maximum > minimum ? new(handle, vertical, vertical && name.StartsWith("WindowsForms", StringComparison.Ordinal), minimum, maximum) : null;
        }

        public int Position => Turned((int)Send(Handle, 0x0400, 0, 0));

        public void Set(int position)
        {
            position = Turned(position);
            Send(Handle, 0x0405, 1, position);
            var (parent, message) = (GetAncestor(Handle, 1), Vertical ? 0x0115u : 0x0114u);
            Send(parent, message, 4 | (position & 0xFFFF) << 16, Handle);
            Send(parent, message, 8, Handle);
        }

        private int Turned(int position) => Inverted ? Minimum + Maximum - position : position;
    }

    private const int StyleIndex = -16;

    private static string ClassOf(nint handle)
    {
        var name = new char[128];
        return new string(name, 0, Math.Max(0, GetClassName(handle, name, name.Length)));
    }

    /// <summary>Tells the parent window what a control did, as Windows does after the user's own input.</summary>
    private static void Notify(nint handle, int code) =>
        Send(GetAncestor(handle, 1), 0x0111, (nint)(code << 16 | GetDlgCtrlID(handle) & 0xFFFF), handle);

    /// <summary>Waits at most two seconds: a program that opens a dialog in reply must not hold up the step.</summary>
    private static nint Send(nint handle, uint message, nint wide, nint @long) =>
        SendMessageTimeout(handle, message, wide, @long, 0x0002, 2000, out var result) == 0 ? 0 : result;

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wide, nint @long, uint flags, uint milliseconds, out nint result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wide, [Out] char[] text, uint flags, uint milliseconds, out nint result);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, char[] name, int length);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(nint window);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
}
