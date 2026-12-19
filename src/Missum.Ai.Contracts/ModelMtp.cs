namespace Missum.Ai.Contracts;

/// <summary>Switches the speculative head or draft of an installed model (MTP, DSpark, DFlash) on or off.</summary>
public sealed record ModelMtpRequest(string ModelId, bool Enabled);

/// <summary>Enabled is the state after the request; Reason names why it was not applied.</summary>
public sealed record ModelMtpResponse(string ModelId, bool Enabled, bool Applied, string? Reason = null);
