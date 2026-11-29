namespace Vigiloom.Contracts.Resources;

public sealed record DeviceAgentState(Guid DeviceId, long Generation, bool Eligible);
