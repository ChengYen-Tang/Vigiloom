namespace Vigiloom.Contracts.Services;

public sealed record RotateReportKeyCommand(byte[] Version, Guid ActorId);
