using Vigiloom.Contracts.Devices;

namespace Vigiloom.Contracts.Resources;

public sealed record DeviceWriteRequest(DeviceInput Input, Guid ActorId, byte[]? ProtectedLogin = null);
public sealed record DeviceArchiveRequest(bool Archive, string? Version, Guid ActorId);
public sealed record DeviceDeleteRequest(string? Version, Guid ActorId);
public sealed record AddressMatchesRequest(string[] Addresses, Guid? ExcludeId);
