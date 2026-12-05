namespace Missum.Ai.Contracts;

/// <summary>
/// Dynamic client tool of ChatGPT runs: a read-only search over the user's earlier Missum chats
/// across all modes and projects. The app offers it only while the cross-session memory setting is on.
/// </summary>
public static class SessionMemoryToolContract
{
    /// <summary>Lowercase dotted segments, as the gateway requires for dynamic client tool names.</summary>
    public const string Name = "memory.sessions.search";
}

/// <summary>
/// Dynamic client tool of every mode with a memory scope: the model creates, corrects, deletes or
/// lists lasting insights (pitfall, rejected approach, decision, verified result). Project modes
/// work on the project's knowledge, ChatGPT on its own cross-project room. The app stores locally.
/// </summary>
public static class MemoryNoteToolContract
{
    public const string Name = "memory.notes";
}
