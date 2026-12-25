using System.Text;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// Which child may work where at this moment, in memory: the slot of the model copy on GPU 1, the children a main
/// agent waits for, the children that have not started yet and the files an editing child has claimed. The placement
/// itself is persisted with the run; after a gateway restart the runners register again.
/// <para>
/// Why no wait can form a cycle. A main run waits for a child only inside its tool call, holding the serial run queue but
/// no GPU lease, and leaves that wait when it is paused. A child waits for the slot, for its main agent or for the end
/// of a pause holding nothing: it leaves the slot before the last two. The owner of the slot needs only the
/// CodingSecondary lease, then the turn gate of GPU 1, then the short model gate, and its own client tools; never the
/// run queue, its main agent or a GPU 0 resource. A sequential child needs the Shared lease and the turn gate of
/// GPU 0, which its waiting main agent does not hold. Exclusive work takes GPU 0 before GPU 1 and waits there only
/// for running turns. A drawing that needs the Exclusive lease owns the slot too, so no turn on the copy waits behind it.
/// The spawn gate covers database work alone.
/// </para>
/// </summary>
internal sealed class SubagentCoordinator
{
    /// <summary>Children that may wait for the copy behind the one that works on it.</summary>
    internal const int MaximumWaiting = 4;

    private readonly object _gate = new();
    // The first entry owns the slot for its lifetime, so the snapshots of two children never alternate on the copy.
    private readonly List<string> _slot = [];
    private readonly Dictionary<string, int> _awaited = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _placed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _started = new(StringComparer.Ordinal);
    private readonly HashSet<string> _abandoned = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Parent, string Path), string> _writes = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Whether a further child would exceed the waiting line. A child that returns to it is never refused.</summary>
    internal bool IsQueueFull { get { lock (_gate) return _slot.Count > MaximumWaiting; } }

    /// <summary>Whether any child works on GPU 1 or waits for it.</summary>
    internal bool IsInUse { get { lock (_gate) return _slot.Count > 0; } }

    /// <summary>Joins the line for the copy, or keeps the place in it. Returns the number of children in front.</summary>
    internal int Enter(string runId)
    {
        lock (_gate)
        {
            var index = _slot.IndexOf(runId);
            if (index >= 0) return index;
            _slot.Add(runId);
            return _slot.Count - 1;
        }
    }

    /// <summary>Children in front of this one, or null when it is not in the line.</summary>
    internal int? Ahead(string runId) { lock (_gate) return _slot.IndexOf(runId) is >= 0 and var index ? index : null; }

    internal bool OwnsSlot(string runId) { lock (_gate) return _slot.Count > 0 && _slot[0] == runId; }

    internal Task WaitForSlotAsync(string runId, CancellationToken cancellationToken) =>
        WaitAsync(() => _slot.Count > 0 && _slot[0] == runId, cancellationToken);

    /// <summary>Gives up the place of a child: it is paused, its instance is gone or it ended.</summary>
    internal void Leave(string runId)
    {
        lock (_gate)
        {
            _ = _placed.Remove(runId);
            if (_slot.Remove(runId)) Signal();
        }
    }

    /// <summary>The main agent is blocked for this child until the result is disposed.</summary>
    internal IDisposable Await(string runId)
    {
        lock (_gate)
        {
            _awaited[runId] = _awaited.GetValueOrDefault(runId) + 1;
            Signal();
        }
        return new Awaiting(this, runId);
    }

    internal bool IsAwaited(string runId) { lock (_gate) return _awaited.ContainsKey(runId); }

    internal Task WaitUntilAwaitedAsync(string runId, CancellationToken cancellationToken) =>
        WaitAsync(() => _awaited.ContainsKey(runId), cancellationToken);

    /// <summary>Records that the session of a child is ready on its instance.</summary>
    internal void Place(string runId, bool parallel) { lock (_gate) _placed[runId] = parallel; }

    /// <summary>The instance the child worked on is gone; it keeps its place in the line and is placed again.</summary>
    internal void Unplace(string runId) { lock (_gate) _ = _placed.Remove(runId); }

    /// <summary>
    /// Whether the child may run a model turn right now: on the copy while it owns the slot, on the main instance only
    /// while its main agent waits for it.
    /// </summary>
    internal bool IsPlaced(string runId)
    {
        lock (_gate) return _placed.TryGetValue(runId, out var parallel)
            && (parallel ? _slot.Count > 0 && _slot[0] == runId : _awaited.ContainsKey(runId));
    }

    /// <summary>Whether the session of the child is in the slot of the copy.</summary>
    internal bool WorksOnCopy(string runId)
    {
        lock (_gate) return _placed.GetValueOrDefault(runId) && _slot.Count > 0 && _slot[0] == runId;
    }

    /// <summary>False when the child was given up before it started.</summary>
    internal bool TryStart(string runId)
    {
        lock (_gate)
        {
            if (_abandoned.Contains(runId)) return false;
            _ = _started.Add(runId);
            return true;
        }
    }

    /// <summary>Gives up a child that has not started; false when it already works.</summary>
    internal bool TryAbandon(string runId)
    {
        lock (_gate)
        {
            if (_started.Contains(runId)) return false;
            _ = _abandoned.Add(runId);
            return true;
        }
    }

    /// <summary>Releases everything an ended child held.</summary>
    internal void Forget(string runId)
    {
        lock (_gate)
        {
            Leave(runId);
            _ = _started.Remove(runId);
            _ = _abandoned.Remove(runId);
            foreach (var claimed in _writes.Where(entry => entry.Value == runId).Select(static entry => entry.Key).ToArray())
                _ = _writes.Remove(claimed);
        }
    }

    /// <summary>The other child of this main run that has claimed the file, or null.</summary>
    internal string? WriterOf(string parentRunId, string path, string runId)
    {
        lock (_gate) return _writes.TryGetValue((parentRunId, path), out var owner) && owner != runId ? owner : null;
    }

    /// <summary>The other child of this main run that has claimed a file at or below the path, or null.</summary>
    internal string? WriterWithin(string parentRunId, string path, string runId)
    {
        lock (_gate) return _writes.FirstOrDefault(entry => entry.Value != runId && entry.Key.Parent == parentRunId
            && (entry.Key.Path == path || entry.Key.Path.StartsWith(path + "/", StringComparison.Ordinal))).Value;
    }

    /// <summary>Claims a file for an editing child until it ends; otherwise returns the child that already has it.</summary>
    internal string? ClaimWrite(string parentRunId, string path, string runId)
    {
        lock (_gate)
        {
            if (_writes.TryGetValue((parentRunId, path), out var owner)) return owner == runId ? null : owner;
            _writes[(parentRunId, path)] = runId;
            return null;
        }
    }

    /// <summary>
    /// One spelling for every way to name a workspace file. The paths belong to the Windows client; the gateway may run
    /// in a Linux container, so this must not depend on the path rules of its own system.
    /// </summary>
    internal static string NormalizePath(string? workspace, string path)
    {
        var value = path.Trim().Replace('\\', '/');
        if (value.StartsWith("//?/", StringComparison.Ordinal)) value = value[4..];
        if (!IsRooted(value)) value = (workspace ?? "").Trim().Replace('\\', '/').TrimEnd('/') + "/" + value;
        var parts = new List<string>();
        foreach (var part in value.Split('/'))
        {
            // Windows ignores trailing dots and spaces of a name.
            var name = part is ".." ? part : part.TrimEnd(' ', '.');
            if (name.Length == 0) continue;
            if (name != "..") parts.Add(name);
            else if (parts.Count > 1) parts.RemoveAt(parts.Count - 1);
        }
        return string.Join('/', parts).Normalize(NormalizationForm.FormC).ToUpperInvariant();

        static bool IsRooted(string candidate) => candidate.StartsWith('/')
            || candidate.Length > 1 && candidate[1] == ':' && char.IsAsciiLetter(candidate[0]);
    }

    private void Signal()
    {
        var changed = _changed;
        _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.SetResult();
    }

    private async Task WaitAsync(Func<bool> reached, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (reached()) return;
                changed = _changed.Task;
            }
            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void EndAwait(string runId)
    {
        lock (_gate)
        {
            if (_awaited[runId] > 1) _awaited[runId]--;
            else _ = _awaited.Remove(runId);
        }
    }

    private sealed class Awaiting(SubagentCoordinator owner, string runId) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.EndAwait(runId);
        }
    }
}
