using System.Text.Json;

namespace Missum.Ai.Contracts;

public enum ToolRiskClass
{
    ReadOnly,
    LocalMutation,
    Process,
    CadMutation,
}

public sealed record ToolProposal(
    string ProposalId,
    string RunId,
    string Name,
    JsonElement Arguments,
    ToolRiskClass RiskClass,
    string Summary,
    DateTimeOffset ExpiresAt);

public sealed record ClientToolResult(
    string ProposalId,
    string Status,
    JsonElement Result,
    string? ErrorCode = null,
    string? Message = null);

/// <summary>Bounded, revisioned observation of an already running client command.</summary>
public sealed record ClientToolProgress(
    string ProposalId, long Revision, long ElapsedMilliseconds,
    string Stdout, string Stderr, bool Truncated,
    int? ProcessId = null, double? CpuMilliseconds = null, long? WorkingSetBytes = null,
    long? LastOutputElapsedMilliseconds = null, long? OutputCharacters = null);

public sealed record ClientToolProgressResponse(bool StopRequested, string? Reason = null);

/// <summary>Readable state of a running server tool step, for example "Schritt 3 von 8" of an image.</summary>
public sealed record ServerToolProgressEvent(string Tool, string CallId, string Detail);

/// <summary>The user ends one background process; the agent reads the reason.</summary>
public sealed record ProcessStopRequest(string Reason);

public sealed record ToolDescriptor(
    string Name,
    string Description,
    ToolRiskClass RiskClass,
    JsonElement InputSchema,
    int TimeoutSeconds,
    int MaximumOutputBytes);

/// <summary>
/// Wall-clock limits of local client processes (coding.command and the other detachable tools).
/// A process without an explicit limit ends after <see cref="DefaultSeconds"/>; no process may run
/// longer than <see cref="MaximumSeconds"/>, so a forgotten background process cannot run for hours.
/// </summary>
public static class ClientProcessLimits
{
    public const int DefaultSeconds = 3_600;
    public const int MaximumSeconds = 7_200;

    /// <summary>The enforced limit for a requested timeoutSeconds value (0 or negative: default).</summary>
    public static int EffectiveSeconds(long requestedSeconds) =>
        requestedSeconds <= 0 ? DefaultSeconds : (int)Math.Min(requestedSeconds, MaximumSeconds);
}

public static class ClientToolNames
{
    public const string CodingList = "coding.list";
    public const string CodingSearch = "coding.search";
    public const string CodingRead = "coding.read";
    public const string CodingWrite = "coding.write";
    public const string CodingEdit = "coding.edit";
    public const string CodingCommand = "coding.command";
    public const string CodingGitDiff = "coding.gitDiff";
    public const string CodingUndo = "coding.undo";
    public const string CodingSearchHistory = "coding.searchHistory";
    public const string CodingSearchKnowledge = "coding.searchKnowledge";
    public const string CodingRenderHtml = "coding.renderHtml";
    public const string CodingReadOutput = "coding.readOutput";
    public const string CodingSearchRunEvidence = "coding.searchRunEvidence";
    public const string MathSymbolic = "math.symbolic";
    public const string MathNumeric = "math.numeric";
    public const string MathSmt = "math.smt";
    public const string MathFormalProof = "math.formalProof";
    public const string ResearchCodeWrite = "research.code.write";
    public const string ResearchCodeExecute = "research.code.execute";
    public const string ResearchCodeTest = "research.code.test";
    public const string ResearchCodeBenchmark = "research.code.benchmark";
    public const string ResearchCodeRestore = "research.code.restore";
    public const string ResearchDeliverablesVerify = "research.deliverables.verify";
    public const string ResearchRead = "research.read";
    public const string ResearchUpdate = "research.update";
    public const string DocumentRead = "document.read";
    public const string DocumentCreate = "document.create";
    public const string DocumentsList = "documents.list";
    public const string DocumentsSearch = "documents.search";
    public const string DocumentsReadPages = "documents.readPages";
    /// <summary>Claude Science: builds Publikation.pdf from Publikation.md with the project's Missum renderer.</summary>
    public const string SciencePublicationBuild = "science.buildPublication";
}
