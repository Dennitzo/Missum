namespace Missum.Ai.Contracts;

/// <param name="ContextLength">The owner's context limit for the model; 0 keeps the resident allocation.</param>
public sealed record ComputerRoutingRequest(string ModelId, string Prompt, int ContextLength = 0);

public sealed record ComputerRoutingResponse(bool UseComputer);
