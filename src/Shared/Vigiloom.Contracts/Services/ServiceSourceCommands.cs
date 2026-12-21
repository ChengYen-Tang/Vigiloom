namespace Vigiloom.Contracts.Services;

public sealed record CreateServiceSourceCommand(string Name, Guid ActorId);
public sealed record RevokeServiceSourceCommand(Guid ActorId);
public sealed record RotateServiceSourceCommand(byte[] Version, Guid ActorId);
