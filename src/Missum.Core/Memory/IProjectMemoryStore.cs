namespace Missum.Core.Memory;

public interface IProjectMemoryStore
{
    string DatabasePath { get; }

    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<bool> CheckIntegrityAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProjectMemoryEntry>> ListAsync(ProjectMemoryScope scope, string? search = null, CancellationToken cancellationToken = default);
    Task<ProjectMemoryEntry?> GetAsync(Guid id, CancellationToken cancellationToken = default);
    Task<ProjectMemoryEntry> CreateAsync(ProjectMemoryDraft draft, CancellationToken cancellationToken = default);
    Task<ProjectMemoryEntry?> CreateIfAutoCaptureEnabledAsync(ProjectMemoryDraft draft, CancellationToken cancellationToken = default);
    Task<ProjectMemoryEntry> UpdateAsync(Guid id, long expectedVersion, ProjectMemoryUpdate update, CancellationToken cancellationToken = default);
    Task<ProjectMemoryEntry> SetPinnedAsync(Guid id, long expectedVersion, bool isPinned, CancellationToken cancellationToken = default);
    Task<ProjectMemoryEntry> ConfirmAsync(Guid id, long expectedVersion, DateTimeOffset? confirmedAt = null, CancellationToken cancellationToken = default);
    Task DeleteAsync(Guid id, long expectedVersion, CancellationToken cancellationToken = default);
    Task<ProjectMemorySettings> GetSettingsAsync(ProjectMemoryScope scope, CancellationToken cancellationToken = default);
    Task<ProjectMemorySettings> SetAutoCaptureAsync(ProjectMemoryScope scope, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>
    /// The project keys under which something is remembered for a folder or a folder inside it (knowledge and what
    /// the user asked for). Found by the stored path, so it also works after the folder was moved or deleted.
    /// </summary>
    Task<IReadOnlyList<string>> ListProjectKeysUnderAsync(string folder, CancellationToken cancellationToken = default);

    /// <summary>
    /// Carries everything remembered for a folder and the folders inside it over to the place the folder was moved
    /// to (knowledge, its settings, what the user asked for). The new folder has to exist: its key follows from the
    /// repository found there. Returns the keys now in use.
    /// </summary>
    Task<IReadOnlyList<string>> MoveProjectKeysAsync(string oldFolder, string newFolder, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores one note the model recorded, unless the project already holds the same text or its
    /// automatic capture is off.
    /// </summary>
    Task<ProjectMemoryNoteResult> NoteAsync(ProjectMemoryDraft draft, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the living state entry of its source (one per session): a later state replaces the text of the earlier
    /// one, and only the newest <paramref name="keep"/> unpinned states of the project stay. Respects the off switch.
    /// </summary>
    Task<ProjectMemoryNoteResult> SetStateAsync(ProjectMemoryDraft draft, int keep = 12, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores what one finished run left behind, exactly once per run key and only while automatic
    /// capture is on for the project. An entry whose text the project already holds is skipped.
    /// Returns the entries that were added; null when the run was harvested before.
    /// </summary>
    Task<IReadOnlyList<ProjectMemoryEntry>?> HarvestAsync(
        ProjectMemoryScope scope,
        string runKey,
        IReadOnlyList<ProjectMemoryDraft> drafts,
        CancellationToken cancellationToken = default);
}
