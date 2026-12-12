namespace Missum.App.Controls;

/// <summary>
/// Measured section heights, kept per owner (a message id) and section key beyond the lifetime of the views and of the
/// open conversation. A section that was seen once keeps its real height when it is realized again, when the reader
/// returns to the session and after a history page: estimates are only needed for sections never laid out before.
/// A height measured at another wrapping width still beats a formula and is used until the section is measured again.
/// </summary>
internal static class NativeBlockHeights
{
    private const int Capacity = 60_000;
    private readonly record struct Entry(string Key, double Width, double Height);
    private static readonly Dictionary<string, LinkedListNode<Entry>> Entries = new(StringComparer.Ordinal);
    private static readonly LinkedList<Entry> Order = new();

    private static string Key(string scope, string key) => scope + "\n" + key;

    /// <summary>The stored height; <paramref name="exact"/> tells whether it was measured at this width.</summary>
    internal static bool TryGet(string scope, string key, double width, out double height, out bool exact)
    {
        height = 0; exact = false;
        if (!Entries.TryGetValue(Key(scope, key), out var node)) return false;
        Order.Remove(node);
        Order.AddFirst(node);
        height = node.Value.Height;
        exact = Math.Abs(node.Value.Width - width) <= .5;
        return true;
    }

    internal static void Put(string scope, string key, double width, double height)
    {
        if (!double.IsFinite(height) || height < 0 || !double.IsFinite(width) || width <= 0) return;
        var full = Key(scope, key);
        if (Entries.TryGetValue(full, out var node))
        {
            node.Value = new Entry(full, width, height);
            Order.Remove(node);
            Order.AddFirst(node);
            return;
        }
        node = Order.AddFirst(new Entry(full, width, height));
        Entries[full] = node;
        while (Entries.Count > Capacity && Order.Last is { } oldest)
        {
            Order.RemoveLast();
            Entries.Remove(oldest.Value.Key);
        }
    }

    /// <summary>Moves a measurement to a renamed section (a live slot whose key changed while it kept its view).</summary>
    internal static void Rename(string scope, string from, string to)
    {
        if (!Entries.Remove(Key(scope, from), out var node)) return;
        Order.Remove(node);
        Put(scope, to, node.Value.Width, node.Value.Height);
    }

    internal static int Count => Entries.Count;
}
