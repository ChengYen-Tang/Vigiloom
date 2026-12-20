namespace Vigiloom.Contracts.Resources;

public sealed record ResourceNameQuery(Guid[] DeviceIds, Guid[] ServiceIds)
{
    public const int MonitoringBatchSize = 250;
}

public sealed record ResourceNames(Dictionary<Guid, string> Devices, Dictionary<Guid, string> Services)
{
    public string? Find(Guid id, string kind) => kind switch
    {
        "device" => Devices.GetValueOrDefault(id),
        "service" => Services.GetValueOrDefault(id),
        _ => null
    };
}
