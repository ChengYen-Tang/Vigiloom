namespace Vigiloom.Contracts.Devices;

public enum DeviceResultStatus { Success, NotFound, Conflict, Invalid }
public sealed record DeviceResult(DeviceResultStatus Status, DeviceDetails? Device = null, IReadOnlyDictionary<string, string[]>? Errors = null);

