using System.Text;

namespace Missum.Core.Coding;

/// <summary>
/// Collects one process stream. Commands keep their complete text for the final receipt, while live
/// progress snapshots copy only a bounded tail and reuse it until new characters arrive. Internal helper
/// processes (Git) can still keep a bounded head and tail instead.
/// </summary>
internal sealed class CommandOutputBuffer
{
    private const string Marker = "\n...[Ausgabe gekürzt]...\n";
    private readonly object _gate = new();
    private readonly StringBuilder _text = new();
    private readonly StringBuilder? _head;
    private readonly int _headLimit;
    private readonly int _tailLimit;
    private readonly int _liveLimit;
    private bool _truncated;
    private long _totalCharacters;
    private long _liveVersion = -1;
    private (string Text, bool Truncated) _live = (string.Empty, false);

    private CommandOutputBuffer(int? headAndTailLimit, int liveLimit)
    {
        _liveLimit = liveLimit;
        if (headAndTailLimit is not { } limit) return;
        _head = new StringBuilder();
        _headLimit = (limit - Marker.Length) / 2;
        _tailLimit = limit - Marker.Length - _headLimit;
    }

    /// <summary>Keeps every character; <see cref="Live"/> returns at most <paramref name="liveTailCharacters"/>.</summary>
    public static CommandOutputBuffer Complete(int liveTailCharacters = BackgroundProcessTools.MaximumProgressStreamCharacters)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(liveTailCharacters, 1);
        return new(null, liveTailCharacters);
    }

    /// <summary>Keeps a bounded head and tail of at most <paramref name="limit"/> characters.</summary>
    public static CommandOutputBuffer HeadAndTail(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, Marker.Length + 2);
        return new(limit, limit);
    }

    public long TotalCharacters { get { lock (_gate) return _totalCharacters; } }

    /// <summary>Number of times the live tail was actually copied (unchanged snapshots are reused).</summary>
    internal int LiveCopies { get; private set; }

    public void Append(ReadOnlySpan<char> characters)
    {
        if (characters.IsEmpty) return;
        lock (_gate)
        {
            _totalCharacters += characters.Length;
            if (_head is null)
            {
                _text.Append(characters);
                return;
            }
            var headCount = Math.Min(characters.Length, Math.Max(0, _headLimit - _head.Length));
            _head.Append(characters[..headCount]);
            _text.Append(characters[headCount..]);
            if (_text.Length <= _tailLimit) return;
            _text.Remove(0, _text.Length - _tailLimit);
            _truncated = true;
        }
    }

    /// <summary>A bounded live snapshot. Copies at most the live tail, and only when new output arrived.</summary>
    public (string Text, bool Truncated) Live()
    {
        lock (_gate)
        {
            if (_liveVersion == _totalCharacters) return _live;
            if (_head is not null) _live = Bounded();
            else if (_text.Length <= _liveLimit) _live = (_text.ToString(), false);
            else
            {
                var start = _text.Length - _liveLimit;
                if (char.IsLowSurrogate(_text[start])) start++;
                _live = (_text.ToString(start, _text.Length - start), true);
            }
            _liveVersion = _totalCharacters;
            LiveCopies++;
            return _live;
        }
    }

    /// <summary>The final stream: complete text, or the bounded head and tail for helper processes.</summary>
    public (string Text, bool Truncated) Final()
    {
        lock (_gate) return _head is null ? (_text.ToString(), false) : Bounded();
    }

    private (string Text, bool Truncated) Bounded() =>
        (_head!.ToString() + (_truncated ? Marker : string.Empty) + _text, _truncated);
}
